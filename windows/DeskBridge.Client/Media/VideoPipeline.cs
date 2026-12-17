using DeskBridge.Core;
using Vortice.MediaFoundation;

namespace DeskBridge.Client.Media;

/// <summary>統計HUD用のスナップショット。差分からfps/ビットレートを出す。</summary>
internal sealed record VideoStats(
    long ReceivedFrames,
    long ReceivedBytes,
    long PresentedFrames,
    long DroppedFrames,
    long DropOverwritten,
    long DropIdrWait,
    long DropStale,
    long DropDecodeFail,
    long IdrWaitEntries,
    double JitterMilliseconds,
    double DecodeMillisecondsEma,
    int Width,
    int Height,
    DateTimeOffset? LastFrameAt);

/// <summary>
/// 受信フレーム → 容量3 FIFO → MFデコード → D3D11描画 の専用スレッド。
/// 容量1最新のみではデコードが一瞬遅れるだけで参照チェーンが切れ、
/// IDR待ち（滞在約550ms）が繰り返したため小さいキューで吸収する
/// （DESIGN §13決定ログ 2026-12-17）。溜め込みは期限切れ判定で抑える。
/// </summary>
internal sealed class VideoPipeline : IDisposable
{
    // これより古いPフレームは捨ててIDRから追いつく（期限管理の初期値。M4で調整）
    private const double StaleFrameMilliseconds = 150;
    private const int DefaultWidth = 2560;
    private const int DefaultHeight = 1600;

    private readonly BoundedFrameQueue<VideoFrame> _slot =
        new(capacity: 3, isKeyFrame: f => f.IsKeyFrame);
    private readonly D3D11VideoRenderer _renderer;
    private readonly MfH264Decoder _decoder;
    private readonly Action<string> _log;
    private readonly Action _requestKeyframe;

    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private volatile bool _resetRequested;
    private bool _waitingForKeyFrame = true;
    private bool _loggedNonDxgi;

    private long _receivedFrames;
    private long _receivedBytes;
    private long _presentedFrames;
    private long _droppedFrames; // 期限切れ + IDR待ちで捨てた分（上書き分はスロット側で数える）
    private long _dropIdrWait;
    private long _dropStale;
    private long _dropDecodeFail;
    private long _idrWaitEntries;
    private long _idrWaitSinceTicks; // IDR待ち突入時刻（解除時に滞在時間を出す）
    private double _decodeMsEma;
    private long _lastFrameAtTicks; // DateTimeOffset.UtcNow.Ticks、0=未受信
    // 適応ビットレート制御（M4）の入力になる到着ジッタ推定
    private readonly JitterEstimator _jitter = new();
    private readonly object _jitterLock = new();
    // frame_num欠番によるフレーム欠落の即時検知（統計1秒待ちにしない）
    private readonly H264FrameLossDetector _lossDetector = new();
    private readonly object _lossLock = new();

    public VideoPipeline(D3D11VideoRenderer renderer, Action<string> log, Action requestKeyframe)
    {
        _renderer = renderer;
        _log = log;
        _requestKeyframe = requestKeyframe;
        _decoder = new MfH264Decoder(renderer.Device, log);
    }

    public void Start()
    {
        _thread = new Thread(RunLoop) { IsBackground = true, Name = "DeskBridge.Decode" };
        _thread.Start();
    }

    /// <summary>WebRTC受信コールバックから呼ぶ。ブロックしない。</summary>
    public void OnFrameReceived(VideoFrame frame)
    {
        Interlocked.Increment(ref _receivedFrames);
        Interlocked.Add(ref _receivedBytes, frame.Data.Length);
        Interlocked.Exchange(ref _lastFrameAtTicks, DateTimeOffset.UtcNow.Ticks);
        lock (_jitterLock)
        {
            _jitter.Observe(
                frame.RtpTimestamp, frame.ArrivalTimestamp,
                System.Diagnostics.Stopwatch.Frequency);
        }
        bool loss;
        lock (_lossLock)
            loss = _lossDetector.Observe(frame.Data);
        if (loss && !frame.IsKeyFrame)
        {
            // 欠けたフレームを参照するこのフレームは表示せず、
            // 統計（約1秒間隔）を待たず即IDRを要求する。
            // 過剰要求はPeerSession側の間引きで抑える
            frame.ReferenceBroken = true;
            _requestKeyframe();
        }
        _slot.Put(frame);
    }

    /// <summary>切断・再接続時に呼ぶ。黒画面に戻し、次のIDRから再開する。</summary>
    public void RequestReset()
    {
        _slot.Clear();
        lock (_jitterLock) _jitter.Reset();
        lock (_lossLock) _lossDetector.Reset();
        _resetRequested = true;
    }

    private double JitterMilliseconds
    {
        get { lock (_jitterLock) return _jitter.JitterMilliseconds; }
    }

    public VideoStats GetStats()
    {
        long lastTicks = Interlocked.Read(ref _lastFrameAtTicks);
        return new VideoStats(
            ReceivedFrames: Interlocked.Read(ref _receivedFrames),
            ReceivedBytes: Interlocked.Read(ref _receivedBytes),
            PresentedFrames: Interlocked.Read(ref _presentedFrames),
            DroppedFrames: Interlocked.Read(ref _droppedFrames) + _slot.DroppedCount,
            DropOverwritten: _slot.DroppedCount,
            DropIdrWait: Interlocked.Read(ref _dropIdrWait),
            DropStale: Interlocked.Read(ref _dropStale),
            DropDecodeFail: Interlocked.Read(ref _dropDecodeFail),
            IdrWaitEntries: Interlocked.Read(ref _idrWaitEntries),
            JitterMilliseconds: JitterMilliseconds,
            DecodeMillisecondsEma: Volatile.Read(ref _decodeMsEma),
            Width: _decoder.Width,
            Height: _decoder.Height,
            LastFrameAt: lastTicks == 0 ? null : new DateTimeOffset(lastTicks, TimeSpan.Zero));
    }

    // IDR待ちログの集約（突入/解除のたびにUIログへ出すと、ログ描画が
    // 入力処理と同じUIスレッドを圧迫して体感を悪化させる）
    private long _idrLogWindowStartTicks;
    private long _idrEntriesSinceLog;
    private double _idrMaxStayMsSinceLog;

    /// IDR待ちへ入る（遷移時のみ数える。理由別dropは呼び出し側）。
    private void EnterIdrWait(string reason)
    {
        if (_waitingForKeyFrame) return;
        _waitingForKeyFrame = true;
        _idrWaitSinceTicks = DateTimeOffset.UtcNow.Ticks;
        Interlocked.Increment(ref _idrWaitEntries);
        _idrEntriesSinceLog++;
        _lastIdrReason = reason;
    }

    private string _lastIdrReason = "";

    private void ExitIdrWait()
    {
        if (!_waitingForKeyFrame) return;
        _waitingForKeyFrame = false;
        if (_idrWaitSinceTicks <= 0) return;
        double ms = (DateTimeOffset.UtcNow.Ticks - _idrWaitSinceTicks) / 10_000.0;
        _idrMaxStayMsSinceLog = Math.Max(_idrMaxStayMsSinceLog, ms);
        long nowTicks = DateTimeOffset.UtcNow.Ticks;
        // 滞在1秒超は即時、それ以外は5秒に1回だけ集約して出す
        if (ms < 1000
            && nowTicks - _idrLogWindowStartTicks < TimeSpan.FromSeconds(5).Ticks)
            return;
        _idrLogWindowStartTicks = nowTicks;
        _log($"IDR待ち解除（滞在 {ms:F0}ms、直近5秒の突入 {_idrEntriesSinceLog}回"
             + $"・最大滞在 {_idrMaxStayMsSinceLog:F0}ms・理由 {_lastIdrReason}）");
        _idrEntriesSinceLog = 0;
        _idrMaxStayMsSinceLog = 0;
    }

    private void RunLoop()
    {
        try
        {
            _renderer.PresentBlack();
        }
        catch (Exception ex)
        {
            _log($"描画初期化エラー: {ex.Message}");
        }

        while (!_cts.IsCancellationRequested)
        {
            if (_resetRequested)
            {
                _resetRequested = false;
                EnterIdrWait("リセット");
                _decoder.Flush();
                try { _renderer.PresentBlack(); } catch { /* 終了中は無視 */ }
            }

            VideoFrame? frame = _slot.Take(
                TimeSpan.FromMilliseconds(100), _cts.Token, out bool referenceBroken);
            if (frame is null)
                continue;

            try
            {
                ProcessFrame(frame, referenceBroken);
            }
            catch (Exception ex)
            {
                _log($"映像処理エラー: {ex.Message}（IDR待ちに入ります）");
                EnterIdrWait("処理エラー");
                _decoder.Flush();
                _requestKeyframe();
            }
        }
    }

    private void ProcessFrame(VideoFrame frame, bool referenceBroken)
    {
        if ((referenceBroken || frame.ReferenceBroken) && !frame.IsKeyFrame)
        {
            // 未デコードフレームを上書きで捨てた、またはframe_num欠番で
            // 参照が切れている。崩れた像を表示せずIDR待ちに入る
            EnterIdrWait(frame.ReferenceBroken ? "フレーム欠落" : "参照破綻");
            _decoder.Flush();
            _requestKeyframe();
        }

        if (_waitingForKeyFrame && !frame.IsKeyFrame)
        {
            Interlocked.Increment(ref _droppedFrames);
            Interlocked.Increment(ref _dropIdrWait);
            _requestKeyframe();
            return;
        }

        if (!frame.IsKeyFrame && frame.AgeMilliseconds > StaleFrameMilliseconds)
        {
            // 遅れた映像を出すより最新に追いつく（DESIGN §3.3）
            Interlocked.Increment(ref _droppedFrames);
            Interlocked.Increment(ref _dropStale);
            EnterIdrWait("期限切れ");
            _decoder.Flush();
            _requestKeyframe();
            return;
        }

        // SPSから実解像度を取り、デコーダを合わせる（表示モード切替にも追従）。
        // 解像度変更での作り直しはIDRのときだけ（Pフレームで参照を失わないため）
        if ((frame.IsKeyFrame || !_decoder.IsInitialized)
            && H264Sps.TryGetResolution(frame.Data, out int width, out int height))
        {
            if (!_decoder.IsInitialized || _decoder.Width != width || _decoder.Height != height)
                _log($"映像解像度: {width}x{height}");
            _decoder.EnsureInitialized(width, height);
        }
        else if (!_decoder.IsInitialized)
        {
            _decoder.EnsureInitialized(DefaultWidth, DefaultHeight);
        }

        if (!_decoder.TryDecode(frame, out IMFSample? output, out double decodeMs))
        {
            Interlocked.Increment(ref _dropDecodeFail);
            EnterIdrWait("デコード失敗");
            _requestKeyframe();
            return;
        }

        ExitIdrWait();
        double ema = Volatile.Read(ref _decodeMsEma);
        Volatile.Write(ref _decodeMsEma, ema == 0 ? decodeMs : ema * 0.9 + decodeMs * 0.1);

        if (output is null)
            return; // デコーダ溜め込み分（低遅延設定では通常1フレーム以内に出る）

        using (output)
        {
            if (_renderer.PresentSample(output, _decoder.Width, _decoder.Height))
            {
                Interlocked.Increment(ref _presentedFrames);
            }
            else if (!_loggedNonDxgi)
            {
                _loggedNonDxgi = true;
                _log("警告: デコーダ出力がDXGIサーフェスでないため表示できません");
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thread?.Join(TimeSpan.FromSeconds(2));
        _decoder.Dispose();
        _cts.Dispose();
    }
}
