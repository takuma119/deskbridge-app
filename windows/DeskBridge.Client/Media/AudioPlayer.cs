using System.Runtime.InteropServices;
using Concentus;

namespace DeskBridge.Client.Media;

/// <summary>
/// Opus パケット受信 → Concentus デコード → WASAPI 共有モード再生。
/// ジッタバッファ: 目標約80msまで溜めてから再生開始し（プリバッファ）、
/// アンダーラン時は再び溜め直す。溜めなしだと20msパケット到着の
/// ジッタで無音ギャップが頻発し、音が途切れて聞こえる。
/// RTPタイムスタンプの欠落はFEC（直前フレーム）/PLCで補完する。
/// リング上限約300ms、200msを超えたら古い音を捨てて遅延を抑える。
/// WASAPI は自前 COM 相互運用（NAudio 依存を増やさない）。
/// </summary>
internal sealed class AudioPlayer : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int FrameSamples = 960; // 20ms
    private const int RingCapacityFrames = SampleRate * 3 / 10; // 300ms
    private const int TargetBufferFrames = SampleRate * 80 / 1000; // 80ms
    private const int MaxBufferFrames = SampleRate * 200 / 1000; // 200ms
    private const int TrimToFrames = SampleRate * 120 / 1000; // 120ms

    private readonly Action<string> _log;
    private readonly IOpusDecoder _decoder;
    private readonly float[] _decodeBuffer = new float[FrameSamples * Channels];
    private readonly object _lock = new();
    private readonly float[] _ring = new float[RingCapacityFrames * Channels];
    private int _ringRead;  // フレーム単位
    private int _ringWrite;
    private int _ringCount;
    private volatile float _volume = 1.0f;
    private volatile bool _muted;
    private Thread? _renderThread;
    private volatile bool _running;
    private long _receivedPackets;
    private long _droppedFrames;
    private long _underrunCount;
    private long _plcFrames;
    private bool _priming = true;
    private uint _lastTimestamp;
    private bool _hasTimestamp;
    private bool _started;
    private bool _disposed;

    public AudioPlayer(Action<string> log)
    {
        _log = log;
        _decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);
    }

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    public (long Packets, long Dropped, long Underruns, long PlcFrames,
        int BufferedMs) Stats
    {
        get
        {
            lock (_lock)
            {
                return (_receivedPackets, _droppedFrames, _underrunCount,
                    _plcFrames, _ringCount * 1000 / SampleRate);
            }
        }
    }

    /// <summary>
    /// Opus パケットをデコードしてリングバッファへ入れる（受信スレッドから）。
    /// RTPタイムスタンプ（48kHz）で欠落フレーム数を判定し、FEC/PLCで補う。
    /// </summary>
    public void OnOpusPacket(byte[] packet, uint rtpTimestamp)
    {
        if (_disposed) return;
        EnsureStarted();
        int missing = 0;
        if (_hasTimestamp && rtpTimestamp != 0)
        {
            int diff = unchecked((int)(rtpTimestamp - _lastTimestamp));
            if (diff > FrameSamples && diff <= FrameSamples * 6)
                missing = diff / FrameSamples - 1;
        }
        if (rtpTimestamp != 0)
        {
            _lastTimestamp = rtpTimestamp;
            _hasTimestamp = true;
        }
        try
        {
            // 欠落分: 最初の1フレームは現パケットのin-band FECで復元し、
            // 残りはPLC（空パケット）で補完する。無音ギャップより自然。
            for (int i = 0; i < missing; i++)
            {
                int concealed = i == 0
                    ? _decoder.Decode(packet, _decodeBuffer, FrameSamples, true)
                    : _decoder.Decode(
                        ReadOnlySpan<byte>.Empty, _decodeBuffer,
                        FrameSamples, false);
                if (concealed > 0)
                {
                    lock (_lock) { _plcFrames++; }
                    EnqueueDecoded(concealed);
                }
            }
            int decoded = _decoder.Decode(
                packet, _decodeBuffer, FrameSamples, false);
            if (decoded <= 0) return;
            lock (_lock) { _receivedPackets++; }
            EnqueueDecoded(decoded);
        }
        catch (Exception ex)
        {
            _log($"Opusデコード失敗: {ex.Message}");
        }
    }

    private void EnqueueDecoded(int decoded)
    {
        lock (_lock)
        {
            for (int i = 0; i < decoded; i++)
            {
                if (_ringCount == RingCapacityFrames)
                {
                    _ringRead = (_ringRead + 1) % RingCapacityFrames;
                    _ringCount--;
                    _droppedFrames++;
                }
                _ring[_ringWrite * Channels] = _decodeBuffer[i * Channels];
                _ring[_ringWrite * Channels + 1] = _decodeBuffer[i * Channels + 1];
                _ringWrite = (_ringWrite + 1) % RingCapacityFrames;
                _ringCount++;
            }
            // クロックずれ・バースト到着で溜まり過ぎたら古い分を捨てる
            if (_ringCount > MaxBufferFrames)
            {
                int trim = _ringCount - TrimToFrames;
                _ringRead = (_ringRead + trim) % RingCapacityFrames;
                _ringCount -= trim;
                _droppedFrames += trim;
            }
            if (_priming && _ringCount >= TargetBufferFrames)
                _priming = false;
        }
    }

    private void EnsureStarted()
    {
        lock (_lock)
        {
            if (_started || _disposed) return;
            _started = true;
        }
        _running = true;
        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "DeskBridgeAudioRender",
        };
        _renderThread.Start();
    }

    /// <summary>リングから最大 frames フレーム取り出す。不足分は無音。戻り値は実フレーム数。</summary>
    private int ReadRing(float[] destination, int frames)
    {
        lock (_lock)
        {
            if (_priming)
            {
                // 目標量まで溜まるまでは無音（ジッタ吸収）
                Array.Clear(destination, 0, frames * Channels);
                return 0;
            }
            int available = Math.Min(frames, _ringCount);
            float gain = _muted ? 0f : _volume;
            for (int i = 0; i < available; i++)
            {
                destination[i * Channels] = _ring[_ringRead * Channels] * gain;
                destination[i * Channels + 1] =
                    _ring[_ringRead * Channels + 1] * gain;
                _ringRead = (_ringRead + 1) % RingCapacityFrames;
            }
            _ringCount -= available;
            if (available < frames)
            {
                _underrunCount++;
                _priming = true; // 再び溜め直してから再生再開
                Array.Clear(destination, available * Channels,
                    (frames - available) * Channels);
            }
            return available;
        }
    }

    // ---- WASAPI 共有モード再生 ----

    private void RenderLoop()
    {
        try
        {
            RenderLoopCore();
        }
        catch (Exception ex)
        {
            _log($"音声再生エラー（音声なしで続行）: {ex.Message}");
        }
    }

    private void RenderLoopCore()
    {
        int hr = CoInitializeEx(IntPtr.Zero, CoInitMultithreaded);
        if (hr < 0) throw new InvalidOperationException($"CoInitializeEx失敗: 0x{hr:X8}");
        try
        {
            Guid clsid = ClsidMmDeviceEnumerator;
            Guid iidEnumerator = IidMmDeviceEnumerator;
            hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxAll,
                ref iidEnumerator, out object enumeratorObj);
            Check(hr, "CoCreateInstance(MMDeviceEnumerator)");
            var enumerator = (IMMDeviceEnumerator)enumeratorObj;
            hr = enumerator.GetDefaultAudioEndpoint(
                EDataFlow.Render, ERole.Multimedia, out IMMDevice device);
            Check(hr, "GetDefaultAudioEndpoint");
            Guid iidClient = IidAudioClient;
            hr = device.Activate(ref iidClient, ClsctxAll, IntPtr.Zero,
                out object clientObj);
            Check(hr, "IMMDevice.Activate(IAudioClient)");
            var client = (IAudioClient)clientObj;

            // 48kHz ステレオ Float32 を要求し、共有モードのエンジン変換に任せる
            // （AUTOCONVERTPCM | SRC_DEFAULT_QUALITY）。デバイス形式が違っても鳴る。
            var format = new WaveFormatEx
            {
                FormatTag = WaveFormatIeeeFloat,
                Channels = Channels,
                SamplesPerSec = SampleRate,
                BitsPerSample = 32,
                BlockAlign = Channels * 4,
                AvgBytesPerSec = SampleRate * Channels * 4,
                CbSize = 0,
            };
            const long bufferDuration100Ns = 200_000; // 20ms
            hr = client.Initialize(
                AudioClientShareMode.Shared,
                StreamFlagsEventCallback | StreamFlagsAutoConvertPcm
                    | StreamFlagsSrcDefaultQuality,
                bufferDuration100Ns, 0, ref format, IntPtr.Zero);
            Check(hr, "IAudioClient.Initialize");
            hr = client.GetBufferSize(out uint bufferFrames);
            Check(hr, "IAudioClient.GetBufferSize");
            IntPtr eventHandle = CreateEvent(IntPtr.Zero, false, false, null);
            if (eventHandle == IntPtr.Zero)
                throw new InvalidOperationException("CreateEvent失敗");
            try
            {
                hr = client.SetEventHandle(eventHandle);
                Check(hr, "IAudioClient.SetEventHandle");
                Guid iidRender = IidAudioRenderClient;
                hr = client.GetService(ref iidRender, out object renderObj);
                Check(hr, "IAudioClient.GetService(IAudioRenderClient)");
                var render = (IAudioRenderClient)renderObj;
                hr = client.Start();
                Check(hr, "IAudioClient.Start");
                _log($"音声再生開始（WASAPI共有, バッファ{bufferFrames}フレーム）");
                var staging = new float[bufferFrames * Channels];
                while (_running)
                {
                    uint wait = WaitForSingleObject(eventHandle, 100);
                    if (wait != WaitObject0 && wait != WaitTimeout) break;
                    hr = client.GetCurrentPadding(out uint padding);
                    if (hr < 0) break;
                    int writable = (int)bufferFrames - (int)padding;
                    if (writable <= 0) continue;
                    ReadRing(staging, writable);
                    hr = render.GetBuffer((uint)writable, out IntPtr data);
                    if (hr < 0) break;
                    Marshal.Copy(staging, 0, data, writable * Channels);
                    hr = render.ReleaseBuffer((uint)writable, 0);
                    if (hr < 0) break;
                }
                client.Stop();
            }
            finally
            {
                CloseHandle(eventHandle);
            }
        }
        finally
        {
            CoUninitialize();
        }
    }

    private static void Check(int hr, string operation)
    {
        if (hr < 0)
            throw new InvalidOperationException($"{operation}失敗: 0x{hr:X8}");
    }

    public void Dispose()
    {
        _disposed = true;
        _running = false;
        _renderThread?.Join(TimeSpan.FromSeconds(1));
        _renderThread = null;
    }

    // ---- COM 定義 ----

    private const uint CoInitMultithreaded = 0x0;
    private const uint ClsctxAll = 0x17;
    private const ushort WaveFormatIeeeFloat = 3;
    private const uint StreamFlagsEventCallback = 0x00040000;
    private const uint StreamFlagsAutoConvertPcm = 0x80000000;
    private const uint StreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;

    private static readonly Guid ClsidMmDeviceEnumerator =
        new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidMmDeviceEnumerator =
        new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidAudioClient =
        new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient =
        new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private enum EDataFlow { Render = 0 }
    private enum ERole { Multimedia = 1 }
    private enum AudioClientShareMode { Shared = 0 }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort CbSize;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(
            EDataFlow dataFlow, ERole role, out IMMDevice device);
        // 以降は使わない（vtable 位置合わせのため宣言だけ置く）
        [PreserveSig] int GetDevice(string id, out IntPtr device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(
            ref Guid iid, uint clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IntPtr properties);
        [PreserveSig] int GetId(out IntPtr id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(
            AudioClientShareMode shareMode, uint streamFlags,
            long bufferDuration, long periodicity,
            ref WaveFormatEx format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint bufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint paddingFrames);
        [PreserveSig] int IsFormatSupported(
            AudioClientShareMode shareMode, ref WaveFormatEx format,
            out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(
            ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid clsid, IntPtr outer, uint clsCtx, ref Guid iid,
        [MarshalAs(UnmanagedType.IUnknown)] out object instance);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(
        IntPtr attributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
