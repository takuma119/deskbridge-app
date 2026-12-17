using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using DeskBridge.Client.Media;
using DeskBridge.Core;

namespace DeskBridge.Client.Net;

internal enum SessionState
{
    Connecting,
    Connected,
    Disconnected,
    Failed,
}

/// <summary>
/// 1回の接続セッション: TCPシグナリング → libdatachannel PeerConnection →
/// 映像フレーム受信 + 入力送信（M2）。
/// DataChannel は Mac=offerer が control / input-move（非信頼・順序なし）/
/// input-event（信頼）を作成し、Windows は受信したチャネルへ送信する。
/// heartbeat（0x0005）は control へ1秒間隔で送る（Mac側ウォッチドッグ用、DESIGN §4.3）。
///
/// 役割は Mac=offerer / Windows=answerer（スパイクD実証構成を優先。
/// DESIGN §13決定ログ 2026-12-17）。詳細は windows/README.md。
/// </summary>
internal sealed class PeerSession : IAsyncDisposable
{
    private const int VideoPayloadType = 96;
    private const int AudioPayloadType = 111;
    private static readonly TimeSpan GatheringTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan KeyframeRequestInterval = TimeSpan.FromMilliseconds(100);

    private readonly string _host;
    private readonly int _port;
    private readonly Action<VideoFrame> _onFrame;
    private readonly Action<byte[], uint>? _onAudioPacket;
    private readonly Action<string> _log;
    private readonly Action<SessionState, string> _onStateChanged;
    /// <summary>PIN入力ダイアログ（引数は相手名、キャンセルで null）。M3ペアリング用。</summary>
    private readonly Func<string, Task<string?>>? _pinProvider;
    // M3 認証状態（接続ごとに確定する）
    private DeviceIdentity? _identity;
    private PairedPeer? _peer;
    private string _winNonce = "";
    private string _macNonce = "";
    private string _macDeviceId = "";
    private bool _justPaired;

    private SignalingChannel? _signaling;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private int _pc = -1;
    private int _trackId = -1;
    private int _audioTrackId = -1;
    // チャネルIDはネイティブコールバックで書かれ、UI/タイマースレッドから読まれる
    private volatile int _controlChannelId = -1;
    private volatile int _inputMoveChannelId = -1;
    private volatile int _inputEventChannelId = -1;
    private volatile int _clipboardChannelId = -1;
    private volatile int _fileChannelId = -1;
    private System.Threading.Timer? _heartbeatTimer;
    private long _lastHeartbeatReceivedTicks; // DateTimeOffset.UtcNow.Ticks、0=未受信
    private bool _sdpSent;
    private bool _remoteDescriptionSet;
    private bool _disposing;
    private DateTimeOffset _lastKeyframeRequest = DateTimeOffset.MinValue;
    private readonly object _keyframeRequestLock = new();
    // windows側UIで選んだ配信画素数。control開通時と変更時にMacへ送る
    private (int Width, int Height) _desiredResolution = (2560, 1600);
    private DateTimeOffset _lastKeyframeLog = DateTimeOffset.MinValue;

    private readonly List<(string Candidate, string? Mid)> _pendingRemoteCandidates = new();
    private readonly List<SignalingMessage> _pendingLocalCandidates = new();
    private readonly TaskCompletionSource _gatheringComplete =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<IntPtr> _nativeStrings = new();

    // ネイティブコールバック用デリゲートはGCされないようセッションが保持する
    private readonly LibDataChannel.StateChangeCallback _stateCallback;
    private readonly LibDataChannel.IceStateChangeCallback _iceCallback;
    private readonly LibDataChannel.GatheringStateCallback _gatheringCallback;
    private readonly LibDataChannel.LocalCandidateCallback _localCandidateCallback;
    private readonly LibDataChannel.DataChannelCallback _dataChannelCallback;
    private readonly LibDataChannel.TrackCallback _trackCallback;
    private readonly LibDataChannel.OpenCallback _openCallback;
    private readonly LibDataChannel.MessageCallback _messageCallback;
    private readonly LibDataChannel.FrameCallback _frameCallback;

    // libdatachannel内部ログ → UIログ
    private delegate void NativeLogCallback(int level, IntPtr message);
    private static readonly NativeLogCallback NativeLog = (level, message) =>
        LogSink?.Invoke($"[libdatachannel] {LibDataChannel.PtrToAnsiString(message)}");
    private static Action<string>? LogSink;
    private static bool _loggerInitialized;

    /// <summary>clipboard/file チャネルのバイナリ受信（段階A）。</summary>
    public Action<byte[]>? OnClipboardMessage { get; set; }
    /// <summary>clipboard/file チャネル開通通知。</summary>
    public Action? OnClipboardChannelOpen { get; set; }
    /// <summary>
    /// nmacの統計（適応ビットレート目標を含む）。引数は
    /// (目標Mbps, 目標fps, モード"quality"/"legacy")。
    /// 未対応の旧版からは来ない（モードは空文字）。
    /// </summary>
    public Action<double, int, string>? OnAdaptiveTarget { get; set; }

    public PeerSession(
        string host,
        int port,
        Action<VideoFrame> onFrame,
        Action<string> log,
        Action<SessionState, string> onStateChanged,
        Action<byte[], uint>? onAudioPacket = null,
        Func<string, Task<string?>>? pinProvider = null)
    {
        _host = host;
        _port = port;
        _onFrame = onFrame;
        _onAudioPacket = onAudioPacket;
        _log = log;
        _onStateChanged = onStateChanged;
        _pinProvider = pinProvider;

        _stateCallback = OnPeerConnectionState;
        _iceCallback = (_, state, _) => _log($"ICE状態: {state}");
        _gatheringCallback = (_, state, _) =>
        {
            if (state == LibDataChannel.GatheringComplete)
                _gatheringComplete.TrySetResult();
        };
        _localCandidateCallback = OnLocalCandidate;
        _dataChannelCallback = OnDataChannel;
        _trackCallback = OnTrack;
        _openCallback = (id, _) =>
        {
            _log($"トラック/チャネル open: {DescribeId(id)} (id={id})");
            if (id == _trackId)
                RequestKeyframe(force: true);
            if (id == _controlChannelId)
            {
                SendHeartbeat(); // ウォッチドッグが早く効くよう開通直後にも送る
                SendDesiredResolution(); // 保存済みの画素数選択を反映する
            }
            if (id == _clipboardChannelId || id == _fileChannelId)
                OnClipboardChannelOpen?.Invoke();
        };
        _messageCallback = OnChannelMessage;
        _frameCallback = OnFrame;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        _onStateChanged(SessionState.Connecting, $"{_host}:{_port} へ接続中…");
        InitializeLogger();

        // M3: 長期アイデンティティ（無ければ生成、DPAPI保存）
        _identity = IdentityStore.LoadOrCreate();
        _winNonce = SecurityProtocol.NewNonce();
        _log($"自端末ID: {_identity.DeviceId[..8]}… ペアリング済み: "
            + $"{_identity.Peers.Count}台");

        _signaling = await SignalingChannel.ConnectAsync(
            _host, _port, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        _log($"シグナリング接続: {_host}:{_port}");

        await _signaling.SendAsync(new SignalingMessage(
            Type: "hello", Role: "answerer", Name: Environment.MachineName,
            DeviceId: _identity.DeviceId,
            PublicKey: _identity.PublicKeyBase64,
            Nonce: _winNonce,
            Signature: SecurityProtocol.Sign(_identity.SigningKey,
                SecurityProtocol.CanonicalHello(
                    _identity.DeviceId, _winNonce, _identity.PublicKeyBase64))),
            cancellationToken).ConfigureAwait(false);

        // 認証（ペアリング済みなら署名検証、未ペアリングならPIN）→ offer受信
        SignalingMessage offer = await HandshakeAsync(cancellationToken)
            .ConfigureAwait(false);
        ThrowIfDisposing();
        _log("役割: Windows=answerer（相手がoffer）");

        CreatePeerConnection();
        ApplyRemoteDescription(offer.Sdp!, "offer");
        Check(LibDataChannel.rtcSetLocalDescription(_pc, "answer"), "rtcSetLocalDescription(answer)");
        await WaitGatheringAsync(cancellationToken).ConfigureAwait(false);
        await SendLocalDescriptionAsync("answer", cancellationToken).ConfigureAwait(false);

        ThrowIfDisposing();
        StartHeartbeat();
        _receiveCts = new CancellationTokenSource();
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token));
    }

    /// <summary>
    /// IDRを要求する（100ms間引き。DESIGN §3.2の送信側間引きと対。
    /// 500msではIDR待ち滞在が約550msになり映像が固まって見えた。
    /// frame_num欠番の即時検知で要求頻度が上がるため、過剰なIDRで
    /// 回線を圧迫しない範囲で100msまで短縮する）。
    /// RTCP PLIはスパイクD/M1実機でMac側に到達が観測されなかったため、
    /// control DataChannelのrequest-keyframeを併送する（mac/READMEの契約）。
    /// 受信コールバックとデコードスレッドの両方から呼ばれる。
    /// </summary>
    public void RequestKeyframe(bool force = false)
    {
        if (_trackId < 0 || _disposing) return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_keyframeRequestLock)
        {
            if (!force && now - _lastKeyframeRequest < KeyframeRequestInterval) return;
            _lastKeyframeRequest = now;
        }
        int result = LibDataChannel.rtcRequestKeyframe(_trackId);
        int controlResult = -1;
        if (_controlChannelId >= 0)
        {
            byte[] payload = System.Text.Encoding.UTF8.GetBytes("{\"type\":\"request-keyframe\"}");
            controlResult = LibDataChannel.rtcSendMessage(_controlChannelId, payload, payload.Length);
        }
        if (now - _lastKeyframeLog > TimeSpan.FromSeconds(5))
        {
            _lastKeyframeLog = now;
            _log($"IDR要求 (PLI result={result}, control result={controlResult})");
        }
    }

    /// <summary>
    /// 配信画素数（1920x1200 / 2560x1600）をMacへ要求する。
    /// UIの大きさ（論理サイズ）は変えず、キャプチャ/エンコーダ
    /// 解像度だけが追従する。control未開通なら開通時に送る。
    /// </summary>
    public void SetDesiredResolution(int width, int height)
    {
        _desiredResolution = (width, height);
        SendDesiredResolution();
    }

    private void SendDesiredResolution()
    {
        if (_controlChannelId < 0 || _disposing) return;
        if (!LibDataChannel.rtcIsOpen(_controlChannelId)) return;
        string json = "{\"type\":\"set-resolution\",\"width\":"
            + _desiredResolution.Width + ",\"height\":"
            + _desiredResolution.Height + "}";
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
        int result = LibDataChannel.rtcSendMessage(
            _controlChannelId, payload, payload.Length);
        _log($"画素数要求: {_desiredResolution.Width}x{_desiredResolution.Height} (result={result})");
    }

    /// <summary>
    /// 受信統計をcontrolチャネルへ送る（適応ビットレート制御の入力、M4）。
    /// control未開通なら何もしない。
    /// </summary>
    public void SendReceiverStats(ReceiverStatsReport report)
    {
        if (_controlChannelId < 0 || _disposing) return;
        if (!LibDataChannel.rtcIsOpen(_controlChannelId)) return;
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(report.ToJson());
        LibDataChannel.rtcSendMessage(_controlChannelId, payload, payload.Length);
    }

    // ---- 入力送信（M2） ----

    /// <summary>input-event チャネルが開いて入力を送れる状態か。</summary>
    public bool IsInputReady =>
        _inputEventChannelId >= 0 && !_disposing
        && LibDataChannel.rtcIsOpen(_inputEventChannelId);

    /// <summary>Macから最後に heartbeat を受けた時刻（未受信なら null）。</summary>
    public DateTimeOffset? LastHeartbeatReceivedAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastHeartbeatReceivedTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>マウス移動を input-move（非信頼・順序なし）へ送る。失敗時は false。</summary>
    public bool SendInputMove(byte[] payload) => SendOnChannel(_inputMoveChannelId, payload);

    /// <summary>キー/ボタン/ホイール/release-all を input-event（信頼）へ送る。失敗時は false。</summary>
    public bool SendInputEvent(byte[] payload) => SendOnChannel(_inputEventChannelId, payload);

    /// <summary>
    /// 全キー/全ボタン解放を要求する（押しっぱなし防止、DESIGN §4.3）。
    /// フォーカス喪失・切断・終了時に呼ぶ。チャネル未開通なら何もしない
    /// （その場合はMac側ウォッチドッグが heartbeat 途絶で解放する）。
    /// </summary>
    public bool SendReleaseAll() => SendInputEvent(InputMessages.SerializeReleaseAll());

    // ---- クリップボード/ファイル転送（段階A） ----

    public bool IsClipboardReady =>
        _clipboardChannelId >= 0 && !_disposing
        && LibDataChannel.rtcIsOpen(_clipboardChannelId);
    public bool IsFileReady =>
        _fileChannelId >= 0 && !_disposing
        && LibDataChannel.rtcIsOpen(_fileChannelId);

    /// <summary>
    /// clipboard/file チャネルへ送る。bufferedAmount が上限を超えている間は
    /// 待ってから送る（映像を圧迫しないバックプレッシャ）。
    /// </summary>
    public async Task<bool> SendClipboardAsync(
        byte[] payload, bool fileChannel, CancellationToken ct = default)
    {
        int channelId = fileChannel ? _fileChannelId : _clipboardChannelId;
        if (channelId < 0 || _disposing || !LibDataChannel.rtcIsOpen(channelId))
            return false;
        const int maxBuffered = 1024 * 1024;
        while (LibDataChannel.rtcGetBufferedAmount(channelId) > maxBuffered)
        {
            if (_disposing || ct.IsCancellationRequested)
                return false;
            await Task.Delay(5, ct).ConfigureAwait(false);
        }
        return LibDataChannel.rtcSendMessage(channelId, payload, payload.Length) >= 0;
    }

    private bool SendOnChannel(int channelId, byte[] payload)
    {
        if (channelId < 0 || _disposing)
            return false;
        return LibDataChannel.rtcSendMessage(channelId, payload, payload.Length) >= 0;
    }

    private void StartHeartbeat()
    {
        // control が開くまでは SendHeartbeat が no-op になるだけなので先に回してよい
        _heartbeatTimer ??= new System.Threading.Timer(
            _ => SendHeartbeat(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void SendHeartbeat()
    {
        int channelId = _controlChannelId;
        if (channelId < 0 || _disposing)
            return;
        byte[] payload = InputMessages.SerializeHeartbeat();
        LibDataChannel.rtcSendMessage(channelId, payload, payload.Length);
    }

    private string DescribeId(int id)
    {
        if (id == _trackId) return "video";
        if (id == _audioTrackId) return "audio";
        if (id == _controlChannelId) return "control";
        if (id == _inputMoveChannelId) return "input-move";
        if (id == _inputEventChannelId) return "input-event";
        if (id == _clipboardChannelId) return "clipboard";
        if (id == _fileChannelId) return "file";
        return "unknown";
    }

    private void OnChannelMessage(int id, IntPtr message, int size, IntPtr ptr)
    {
        // libdatachannel はバイナリの size を負で渡す場合がある（実長は -size）
        int length = Math.Abs(size);
        if ((id == _clipboardChannelId || id == _fileChannelId)
            && length > 0 && message != IntPtr.Zero)
        {
            var data = new byte[length];
            Marshal.Copy(message, data, 0, length);
            OnClipboardMessage?.Invoke(data);
            return;
        }
        if (size > 0 && message != IntPtr.Zero)
        {
            var bytes = new byte[size];
            Marshal.Copy(message, bytes, 0, size);
            if (InputMessages.TryParse(bytes, out InputMessage? parsed))
            {
                if (parsed is HeartbeatMessage)
                {
                    Interlocked.Exchange(
                        ref _lastHeartbeatReceivedTicks, DateTimeOffset.UtcNow.Ticks);
                    return; // 1秒間隔で来るのでログしない
                }
                _log($"DataChannel受信: {DescribeId(id)} type={parsed!.Type}");
                return;
            }
        }
        // JSON（video-config / stats 等）。statsの適応目標だけ拾い、
        // それ以外はログも出さない（5秒間隔で来るため）
        if (size > 0 && message != IntPtr.Zero)
        {
            var bytes = new byte[size];
            Marshal.Copy(message, bytes, 0, size);
            string text = System.Text.Encoding.UTF8.GetString(bytes);
            if (text.Contains("\"type\":\"stats\"")
                || text.Contains("\"type\": \"stats\""))
            {
                if (TryReadJsonNumber(text, "targetBitrateMbps", out double mbps)
                    && TryReadJsonNumber(text, "targetFps", out double fps))
                {
                    string mode = text.Contains("\"legacy\"")
                        ? "legacy" : "quality";
                    OnAdaptiveTarget?.Invoke(mbps, (int)fps, mode);
                }
                return;
            }
        }
        _log($"DataChannel受信: {DescribeId(id)} ({size}バイト)");
    }

    /// <summary>平坦なJSONから数値フィールドを1つ読む（依存を増やさない）。</summary>
    private static bool TryReadJsonNumber(string json, string key, out double value)
    {
        value = 0;
        int keyIndex = json.IndexOf(
            "\"" + key + "\"", StringComparison.Ordinal);
        if (keyIndex < 0) return false;
        int colon = json.IndexOf(':', keyIndex + key.Length + 2);
        if (colon < 0) return false;
        int start = colon + 1;
        while (start < json.Length && json[start] == ' ') start++;
        int end = start;
        while (end < json.Length
               && (char.IsDigit(json[end]) || json[end] is '.' or '-'))
            end++;
        return end > start && double.TryParse(
            json.AsSpan(start, end - start),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    // ---- シグナリング ----

    /// <summary>
    /// M3 認証ハンドシェイク。hello 応答（署名検証）または
    /// pairing-required（PIN入力→証明送信→paired）を受け、
    /// 署名・フィンガープリント検証済みの offer を返す。
    /// 認証失敗は DeskBridgeSecurityException（自動再接続しない）。
    /// </summary>
    private async Task<SignalingMessage> HandshakeAsync(
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource
            .CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        bool authenticated = false;
        int pinAttempts = 0;
        try
        {
            while (true)
            {
                SignalingMessage? message = await _signaling!
                    .ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                if (message is null)
                    throw new IOException("シグナリングが切断されました");
                switch (message.Type)
                {
                    case "hello":
                    case "pairing-required":
                    {
                        VerifyMacHello(message);
                        _log($"相手: {message.Name ?? "(名前なし)"} "
                            + $"ID={_macDeviceId[..8]}… "
                            + (message.Type == "hello"
                                ? "ペアリング済み（署名検証OK）"
                                : "未ペアリング"));
                        if (message.Type == "hello")
                        {
                            authenticated = true;
                        }
                        else
                        {
                            // PIN入力中はタイムアウトを延ばす（Mac側も90秒待つ）
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(100));
                            await SendPinProofAsync(message.Name ?? "Mac")
                                .ConfigureAwait(false);
                            pinAttempts++;
                        }
                        break;
                    }
                    case "pairing-failed":
                        if (pinAttempts >= 3)
                            throw new DeskBridgeSecurityException(
                                "PINが3回一致しませんでした");
                        _log("PINが一致しません。再入力してください");
                        await SendPinProofAsync(message.Name ?? "Mac")
                            .ConfigureAwait(false);
                        pinAttempts++;
                        break;
                    case "paired":
                    {
                        string canonical = SecurityProtocol.CanonicalPaired(
                            _macDeviceId, _identity!.DeviceId,
                            _winNonce, _macNonce);
                        if (!SecurityProtocol.Verify(
                                _peer!.PublicKey, canonical, message.Signature))
                            throw new DeskBridgeSecurityException(
                                "ペアリング完了通知の署名検証に失敗しました");
                        // フィンガープリントは offer 受信時に固定する
                        _identity.UpsertPeer(_peer);
                        _justPaired = true;
                        authenticated = true;
                        _log("ペアリング完了。次回からPINなしで接続できます");
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                        break;
                    }
                    case "offer" when message.Sdp is not null:
                        if (!authenticated)
                            throw new DeskBridgeSecurityException(
                                "認証前に offer を受信しました");
                        VerifyRemoteDescription(message, "offer");
                        return message;
                    case "candidate" when message.Candidate is not null:
                        VerifyRemoteCandidate(message);
                        _pendingRemoteCandidates.Add(
                            (message.Candidate, message.Mid));
                        break;
                    case "error":
                        // 未ペアリング拒否等は再接続しても直らない
                        throw new DeskBridgeSecurityException(
                            $"相手が接続を拒否: {message.Message}");
                    case "bye":
                        throw new IOException("相手が接続を終了しました");
                    default:
                        _log($"未知のシグナリングメッセージを無視: {message.Type}");
                        break;
                }
            }
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("認証ハンドシェイクがタイムアウトしました");
        }
    }

    /// <summary>Mac の hello / pairing-required の署名と固定情報を検証する。</summary>
    private void VerifyMacHello(SignalingMessage message)
    {
        if (message.DeviceId is null || message.PublicKey is null
            || message.Nonce is null)
            throw new DeskBridgeSecurityException(
                "相手が認証情報を送ってきません（旧版エージェント？）");
        if (SecurityProtocol.DeriveDeviceId(message.PublicKey)
            != message.DeviceId)
            throw new DeskBridgeSecurityException(
                "相手の deviceId が公開鍵と一致しません");
        string canonical = SecurityProtocol.CanonicalHelloReply(
            message.Type, message.DeviceId, _winNonce, message.Nonce,
            message.PublicKey);
        if (!SecurityProtocol.Verify(
                message.PublicKey, canonical, message.Signature))
            throw new DeskBridgeSecurityException(
                "相手の hello 署名検証に失敗しました");
        _macDeviceId = message.DeviceId;
        _macNonce = message.Nonce;
        PairedPeer? known = _identity!.FindPeer(message.DeviceId);
        if (message.Type == "hello")
        {
            // ペアリング済みのはずなのに未知ID/鍵違いなら拒否（なりすまし対策）
            if (known is null || known.PublicKey != message.PublicKey)
                throw new DeskBridgeSecurityException(
                    "ペアリング済みでない相手が認証済みを名乗りました");
            _peer = known;
        }
        else
        {
            _peer = new PairedPeer(
                message.DeviceId, message.Name ?? "",
                message.PublicKey, known?.DtlsFingerprint);
        }
    }

    private async Task SendPinProofAsync(string peerName)
    {
        if (_pinProvider is null)
            throw new DeskBridgeSecurityException(
                "ペアリングが必要です（PIN入力手段がありません）");
        string? pin = await _pinProvider(peerName).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(pin))
            throw new DeskBridgeSecurityException("ペアリングをキャンセルしました");
        pin = pin.Trim();
        string proof = SecurityProtocol.ComputePinProof(
            pin, _winNonce, _macNonce,
            _identity!.PublicKeyBase64, _peer!.PublicKey);
        await _signaling!.SendAsync(new SignalingMessage(
            Type: "pair", PinProof: proof)).ConfigureAwait(false);
        _log("PIN証明を送信しました");
    }

    /// <summary>offer/answer の署名と DTLS フィンガープリント固定を検証する。</summary>
    private void VerifyRemoteDescription(SignalingMessage message, string type)
    {
        string canonical = SecurityProtocol.CanonicalDescription(
            type, _macDeviceId, _winNonce, _macNonce, message.Sdp!);
        if (!SecurityProtocol.Verify(
                _peer!.PublicKey, canonical, message.Signature))
            throw new DeskBridgeSecurityException(
                $"{type} の署名検証に失敗しました");
        string? fingerprint = SecurityProtocol.ExtractFingerprint(message.Sdp!);
        if (fingerprint is null)
            throw new DeskBridgeSecurityException(
                $"{type} に DTLS フィンガープリントがありません");
        if (_peer.DtlsFingerprint is null)
        {
            // ペアリング直後の初回のみ固定する（PIN証明＋署名で束縛済み）
            if (!_justPaired)
                throw new DeskBridgeSecurityException(
                    "フィンガープリント未固定の相手です。再ペアリングしてください");
            _peer = _peer with { DtlsFingerprint = fingerprint };
            _identity!.UpsertPeer(_peer);
            _log($"DTLSフィンガープリントを固定: {fingerprint[..16]}…");
        }
        else if (_peer.DtlsFingerprint != fingerprint)
        {
            throw new DeskBridgeSecurityException(
                "DTLSフィンガープリントが固定値と一致しません（中間者の疑い）");
        }
    }

    private void VerifyRemoteCandidate(SignalingMessage message)
    {
        if (_peer is null)
            throw new DeskBridgeSecurityException(
                "認証前に ICE候補を受信しました");
        string canonical = SecurityProtocol.CanonicalCandidate(
            _macDeviceId, _winNonce, _macNonce,
            message.Mid, message.Candidate!);
        if (!SecurityProtocol.Verify(
                _peer.PublicKey, canonical, message.Signature))
            throw new DeskBridgeSecurityException(
                "ICE候補の署名検証に失敗しました");
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SignalingMessage? message = await _signaling!
                    .ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (message is null)
                    break;
                switch (message.Type)
                {
                    case "answer" when message.Sdp is not null:
                        VerifyRemoteDescription(message, "answer");
                        ApplyRemoteDescription(message.Sdp, "answer");
                        break;
                    case "offer":
                        _log("接続後のofferは無視します（再ネゴシエーション未対応）");
                        break;
                    case "candidate" when message.Candidate is not null:
                        VerifyRemoteCandidate(message);
                        ApplyRemoteCandidate(message.Candidate, message.Mid);
                        break;
                    case "bye":
                        _log("相手が切断しました (bye)");
                        if (!_disposing)
                            _onStateChanged(SessionState.Disconnected, "相手が切断しました");
                        return;
                    case "error":
                        _log($"相手がエラー: {message.Message}");
                        break;
                    case "hello":
                        break;
                    default:
                        _log($"未知のシグナリングメッセージを無視: {message.Type}");
                        break;
                }
            }
            if (!_disposing)
                _onStateChanged(SessionState.Disconnected, "シグナリングが切断されました");
        }
        catch (OperationCanceledException)
        {
            // 自分からの切断
        }
        catch (Exception ex)
        {
            if (!_disposing)
            {
                _log($"シグナリング受信エラー: {ex.Message}");
                _onStateChanged(SessionState.Failed, $"シグナリングエラー: {ex.Message}");
            }
        }
    }

    private async Task SendLocalDescriptionAsync(string type, CancellationToken cancellationToken)
    {
        var buffer = new byte[65536];
        int length = LibDataChannel.rtcGetLocalDescription(_pc, buffer, buffer.Length);
        if (length < 0)
            throw new InvalidOperationException($"rtcGetLocalDescription失敗: {length}");
        string sdp = LibDataChannel.BufferToString(buffer, length);
        int candidates = sdp.Split("a=candidate").Length - 1;
        _log($"{type}送信 ({sdp.Length}バイト, ICE候補{candidates}件をSDPに含む)");

        _sdpSent = true;
        string signature = SecurityProtocol.Sign(_identity!.SigningKey,
            SecurityProtocol.CanonicalDescription(
                type, _identity.DeviceId, _winNonce, _macNonce, sdp));
        await _signaling!.SendAsync(new SignalingMessage(
            Type: type, Sdp: sdp, Signature: signature), cancellationToken)
            .ConfigureAwait(false);

        // gathering完了前に出た候補もtrickleで送る（SDP内候補との重複は相手側で無害）
        List<SignalingMessage> pending;
        lock (_pendingLocalCandidates)
        {
            pending = _pendingLocalCandidates.ToList();
            _pendingLocalCandidates.Clear();
        }
        foreach (SignalingMessage candidate in pending)
            await _signaling.SendAsync(candidate, cancellationToken).ConfigureAwait(false);
    }

    private void ApplyRemoteDescription(string sdp, string type)
    {
        int candidates = sdp.Split("a=candidate").Length - 1;
        _log($"{type}受信 ({sdp.Length}バイト, ICE候補{candidates}件)");
        Check(LibDataChannel.rtcSetRemoteDescription(_pc, sdp, type), $"rtcSetRemoteDescription({type})");
        _remoteDescriptionSet = true;

        List<(string, string?)> pending;
        lock (_pendingRemoteCandidates)
        {
            pending = _pendingRemoteCandidates.ToList();
            _pendingRemoteCandidates.Clear();
        }
        foreach ((string candidate, string? mid) in pending)
            ApplyRemoteCandidate(candidate, mid);
    }

    private void ApplyRemoteCandidate(string candidate, string? mid)
    {
        if (!_remoteDescriptionSet)
        {
            lock (_pendingRemoteCandidates)
                _pendingRemoteCandidates.Add((candidate, mid));
            return;
        }
        int result = LibDataChannel.rtcAddRemoteCandidate(_pc, candidate, mid);
        if (result < 0)
            _log($"ICE候補の追加に失敗（重複の可能性）: {result}");
    }

    private async Task WaitGatheringAsync(CancellationToken cancellationToken)
    {
        Task completed = await Task.WhenAny(
            _gatheringComplete.Task, Task.Delay(GatheringTimeout, cancellationToken))
            .ConfigureAwait(false);
        if (completed != _gatheringComplete.Task)
            _log("ICE gatheringがタイムアウト。集まった候補でSDPを送り、残りはtrickleします");
    }

    // ---- PeerConnection ----

    private void InitializeLogger()
    {
        LogSink = _log;
        if (_loggerInitialized) return;
        _loggerInitialized = true;
        IntPtr callback = Marshal.GetFunctionPointerForDelegate(NativeLog);
        LibDataChannel.rtcInitLogger(LibDataChannel.LogWarning, callback);
    }

    private void CreatePeerConnection()
    {
        string? bindAddress = ResolveBindAddress(_host);
        // M3: 永続DTLS証明書でフィンガープリントを固定する
        (string certPath, string keyPath) = _identity!.MaterializeDtlsPem();
        var config = new LibDataChannel.Configuration
        {
            // 自動ネゴシエーションだとトラック追加前にofferが生成され映像が開かない（スパイクD）
            DisableAutoNegotiation = true,
            BindAddress = AllocNativeString(bindAddress),
            CertificatePemFile = AllocNativeString(certPath),
            KeyPemFile = AllocNativeString(keyPath),
        };
        _pc = LibDataChannel.rtcCreatePeerConnection(ref config);
        if (_pc < 0)
            throw new InvalidOperationException($"rtcCreatePeerConnection失敗: {_pc}");
        _log($"PeerConnection作成 (bind={bindAddress ?? "any"}, STUN/TURNなし・host候補のみ)");

        LibDataChannel.rtcSetStateChangeCallback(_pc, _stateCallback);
        LibDataChannel.rtcSetIceStateChangeCallback(_pc, _iceCallback);
        LibDataChannel.rtcSetGatheringStateChangeCallback(_pc, _gatheringCallback);
        LibDataChannel.rtcSetLocalCandidateCallback(_pc, _localCandidateCallback);
        LibDataChannel.rtcSetDataChannelCallback(_pc, _dataChannelCallback);
        LibDataChannel.rtcSetTrackCallback(_pc, _trackCallback);
    }

    /// <summary>
    /// 相手へ向かうインターフェースのIPv4をbindAddressにする。
    /// 指定しないとTailscale側の候補が選ばれることがある（スパイクD）。
    /// </summary>
    private string? ResolveBindAddress(string host)
    {
        try
        {
            IPAddress? remote = Dns.GetHostAddresses(host)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (remote is null) return null;
            using var udp = new UdpClient();
            udp.Connect(remote, _port); // 実際には送信しない。経路選択だけさせる
            return (udp.Client.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch (Exception ex)
        {
            _log($"bindアドレス解決失敗（anyで続行）: {ex.Message}");
            return null;
        }
    }

    private void SetupReceiveTrack(int trackId)
    {
        _trackId = trackId;
        // 受信チェーンは RtcpReceivingSession → H264RtpDepacketizer の順（スパイクD再測で確定）
        int chain = LibDataChannel.rtcChainRtcpReceivingSession(trackId);
        int depacketizer = LibDataChannel.rtcSetH264Depacketizer(
            trackId, LibDataChannel.NalSeparatorLongStartSequence);
        LibDataChannel.rtcSetFrameCallback(trackId, _frameCallback);
        LibDataChannel.rtcSetOpenCallback(trackId, _openCallback);
        _log($"映像トラック受信設定 (id={trackId}, chain={chain}, depacketizer={depacketizer})");
    }

    private void SetupAudioTrack(int trackId)
    {
        _audioTrackId = trackId;
        int chain = LibDataChannel.rtcChainRtcpReceivingSession(trackId);
        int depacketizer = LibDataChannel.rtcSetOpusDepacketizer(trackId);
        LibDataChannel.rtcSetFrameCallback(trackId, _frameCallback);
        LibDataChannel.rtcSetOpenCallback(trackId, _openCallback);
        _log($"音声トラック受信設定 (id={trackId}, chain={chain}, depacketizer={depacketizer})");
    }

    // ---- ネイティブコールバック ----

    private void OnPeerConnectionState(int pc, int state, IntPtr ptr)
    {
        string name = state switch
        {
            LibDataChannel.StateNew => "new",
            LibDataChannel.StateConnecting => "connecting",
            LibDataChannel.StateConnected => "connected",
            LibDataChannel.StateDisconnected => "disconnected",
            LibDataChannel.StateFailed => "failed",
            LibDataChannel.StateClosed => "closed",
            _ => state.ToString(),
        };
        _log($"PeerConnection状態: {name}");
        if (_disposing) return;

        switch (state)
        {
            case LibDataChannel.StateConnected:
                LogSelectedCandidatePair();
                _onStateChanged(SessionState.Connected, "接続済み");
                RequestKeyframe(force: true);
                break;
            case LibDataChannel.StateDisconnected:
                _onStateChanged(SessionState.Disconnected, "切断されました");
                break;
            case LibDataChannel.StateFailed:
                _onStateChanged(SessionState.Failed, "接続に失敗しました（ICE/DTLS）");
                break;
            case LibDataChannel.StateClosed:
                _onStateChanged(SessionState.Disconnected, "接続が閉じられました");
                break;
        }
    }

    private void LogSelectedCandidatePair()
    {
        var local = new byte[512];
        var remote = new byte[512];
        int result = LibDataChannel.rtcGetSelectedCandidatePair(
            _pc, local, local.Length, remote, remote.Length);
        if (result >= 0)
        {
            _log($"選択候補ペア: local={LibDataChannel.BufferToString(local, local.Length)} " +
                 $"remote={LibDataChannel.BufferToString(remote, remote.Length)}");
        }
    }

    private void OnLocalCandidate(int pc, IntPtr cand, IntPtr mid, IntPtr ptr)
    {
        string candidate = LibDataChannel.PtrToAnsiString(cand);
        string? midText = LibDataChannel.PtrToAnsiString(mid);
        string? signature = _identity is null ? null
            : SecurityProtocol.Sign(_identity.SigningKey,
                SecurityProtocol.CanonicalCandidate(
                    _identity.DeviceId, _winNonce, _macNonce,
                    midText, candidate));
        var message = new SignalingMessage(
            Type: "candidate",
            Candidate: candidate,
            Mid: midText,
            Signature: signature);
        if (!_sdpSent || _signaling is null)
        {
            lock (_pendingLocalCandidates)
                _pendingLocalCandidates.Add(message);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _signaling.SendAsync(message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log($"ICE候補送信失敗: {ex.Message}");
            }
        });
    }

    private void OnDataChannel(int pc, int dc, IntPtr ptr)
    {
        var buffer = new byte[256];
        int length = LibDataChannel.rtcGetDataChannelLabel(dc, buffer, buffer.Length);
        string label = LibDataChannel.BufferToString(buffer, length);
        _log($"DataChannel受信 (id={dc}, label={label})");
        switch (label)
        {
            case "control":
                _controlChannelId = dc;
                break;
            case "input-move":
                _inputMoveChannelId = dc;
                break;
            case "input-event":
                _inputEventChannelId = dc;
                break;
            case "clipboard":
                _clipboardChannelId = dc;
                break;
            case "file":
                _fileChannelId = dc;
                break;
            default:
                _log($"未知のDataChannelラベルを無視します: {label}");
                break;
        }
        LibDataChannel.rtcSetOpenCallback(dc, _openCallback);
        LibDataChannel.rtcSetMessageCallback(dc, _messageCallback);
    }

    private void OnTrack(int pc, int tr, IntPtr ptr)
    {
        var buffer = new byte[64];
        int length = LibDataChannel.rtcGetTrackMid(tr, buffer, buffer.Length);
        string mid = LibDataChannel.BufferToString(buffer, length);
        _log($"トラック通知 (id={tr}, mid={mid})");
        if (mid == "audio")
        {
            if (tr != _audioTrackId)
                SetupAudioTrack(tr);
        }
        else if (tr != _trackId)
        {
            // offerer時は自前で追加済み。別idで通知されたらそちらにも受信チェーンを張る
            SetupReceiveTrack(tr);
        }
    }

    private void OnFrame(int tr, IntPtr data, int size, IntPtr info, IntPtr ptr)
    {
        if (size <= 0 || data == IntPtr.Zero) return;
        var bytes = new byte[size];
        Marshal.Copy(data, bytes, 0, size);
        if (tr == _audioTrackId)
        {
            uint audioTimestamp = info != IntPtr.Zero
                ? Marshal.PtrToStructure<LibDataChannel.FrameInfo>(info).Timestamp
                : 0;
            _onAudioPacket?.Invoke(bytes, audioTimestamp);
            return;
        }
        uint rtpTimestamp = info != IntPtr.Zero
            ? Marshal.PtrToStructure<LibDataChannel.FrameInfo>(info).Timestamp
            : 0;
        _onFrame(new VideoFrame
        {
            Data = bytes,
            RtpTimestamp = rtpTimestamp,
            ArrivalTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
            IsKeyFrame = H264Sps.ContainsNalType(bytes, 5),
        });
    }

    // ---- 終了処理 ----

    public async ValueTask DisposeAsync()
    {
        if (_disposing) return;

        // 押しっぱなし防止: 切断前に全解放を送る（_disposing を立てる前に送ること）。
        // 届かなくても heartbeat 途絶でMac側ウォッチドッグが解放する（DESIGN §4.3）。
        SendReleaseAll();
        _disposing = true;
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;

        if (_signaling is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _signaling.SendAsync(new SignalingMessage(Type: "bye"), timeout.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 相手が既にいない場合は無視
            }
        }

        _receiveCts?.Cancel();
        if (_receiveTask is not null)
        {
            try { await _receiveTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { /* タイムアウト・例外は終了処理では無視 */ }
        }
        _receiveCts?.Dispose();
        _signaling?.Dispose();

        if (_pc >= 0)
        {
            LibDataChannel.rtcClosePeerConnection(_pc);
            LibDataChannel.rtcDeletePeerConnection(_pc);
            _pc = -1;
            _trackId = -1;
            _audioTrackId = -1;
            _controlChannelId = -1;
            _inputMoveChannelId = -1;
            _inputEventChannelId = -1;
            _clipboardChannelId = -1;
            _fileChannelId = -1;
        }

        foreach (IntPtr nativeString in _nativeStrings)
            Marshal.FreeHGlobal(nativeString);
        _nativeStrings.Clear();

        if (LogSink == _log)
            LogSink = null;
    }

    private void ThrowIfDisposing()
    {
        if (_disposing)
            throw new OperationCanceledException("セッションは切断されました");
    }

    private IntPtr AllocNativeString(string? value)
    {
        if (value is null) return IntPtr.Zero;
        IntPtr ptr = Marshal.StringToHGlobalAnsi(value);
        _nativeStrings.Add(ptr);
        return ptr;
    }

    private static void Check(int result, string operation)
    {
        if (result < 0)
            throw new InvalidOperationException($"{operation}失敗: {result}");
    }
}
