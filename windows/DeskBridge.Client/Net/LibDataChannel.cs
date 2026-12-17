using System.Runtime.InteropServices;

namespace DeskBridge.Client.Net;

/// <summary>
/// libdatachannel C API (v0.25.0) の P/Invoke 定義。
/// 本体で使う最小限だけを定義する。構造体レイアウトは同梱の rtc.h
/// (spikes/libdatachannel/mac/Sources/CLibDataChannel/include/rtc.h) に合わせる。
/// </summary>
internal static class LibDataChannel
{
    private const string Lib = "datachannel";

    // rtcState
    public const int StateNew = 0;
    public const int StateConnecting = 1;
    public const int StateConnected = 2;
    public const int StateDisconnected = 3;
    public const int StateFailed = 4;
    public const int StateClosed = 5;

    // rtcGatheringState
    public const int GatheringComplete = 2;

    // rtcLogLevel
    public const int LogWarning = 3;

    // rtcDirection
    public const int DirectionRecvOnly = 2;

    // rtcCodec
    public const int CodecH264 = 0;
    public const int CodecOpus = 128;

    // rtcNalUnitSeparator
    public const int NalSeparatorLongStartSequence = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Configuration
    {
        public IntPtr IceServers;          // const char** (使わない: host候補のみ)
        public int IceServersCount;
        public IntPtr ProxyServer;
        public IntPtr BindAddress;         // const char* (LAN IPを指定しTailscale候補を避ける)
        public int CertificateType;
        public IntPtr CertificatePemFile;
        public IntPtr KeyPemFile;
        public IntPtr KeyPemPass;
        public int IceTransportPolicy;
        [MarshalAs(UnmanagedType.I1)] public bool EnableIceTcp;
        [MarshalAs(UnmanagedType.I1)] public bool EnableIceUdpMux;
        [MarshalAs(UnmanagedType.I1)] public bool DisableAutoNegotiation;
        [MarshalAs(UnmanagedType.I1)] public bool ForceMediaTransport;
        public ushort PortRangeBegin;
        public ushort PortRangeEnd;
        public int Mtu;
        public int MaxMessageSize;
        [MarshalAs(UnmanagedType.I1)] public bool DisableFingerprintVerification;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TrackInit
    {
        public int Direction;
        public int Codec;
        public int PayloadType;
        public uint Ssrc;
        public IntPtr Mid;      // const char*
        public IntPtr Name;     // const char*
        public IntPtr Msid;     // const char*
        public IntPtr TrackId;  // const char*
        public IntPtr Profile;  // const char*
    }

    // rtcReliability（rtc.h）。bool は C の _Bool（1バイト）
    [StructLayout(LayoutKind.Sequential)]
    public struct Reliability
    {
        [MarshalAs(UnmanagedType.I1)] public bool Unordered;
        [MarshalAs(UnmanagedType.I1)] public bool Unreliable;
        public uint MaxPacketLifeTime; // reliable時は無視
        public uint MaxRetransmits;    // reliable時は無視
    }

    // rtcDataChannelInit（rtc.h）
    [StructLayout(LayoutKind.Sequential)]
    public struct DataChannelInit
    {
        public Reliability Reliability;
        public IntPtr Protocol; // const char* (NULLで空文字列)
        [MarshalAs(UnmanagedType.I1)] public bool Negotiated;
        [MarshalAs(UnmanagedType.I1)] public bool ManualStream;
        public ushort Stream;   // manualStream=false のとき無視
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FrameInfo
    {
        public uint Timestamp;          // RTPタイムスタンプ (90kHz)
        public byte PayloadType;
        // ここに3バイトのパディングが入る (doubleのアライメント)
        public double TimestampSeconds; // 負なら利用不可
    }

    public delegate void StateChangeCallback(int pc, int state, IntPtr ptr);
    public delegate void IceStateChangeCallback(int pc, int state, IntPtr ptr);
    public delegate void GatheringStateCallback(int pc, int state, IntPtr ptr);
    public delegate void LocalCandidateCallback(int pc, IntPtr cand, IntPtr mid, IntPtr ptr);
    public delegate void DataChannelCallback(int pc, int dc, IntPtr ptr);
    public delegate void TrackCallback(int pc, int tr, IntPtr ptr);
    public delegate void OpenCallback(int id, IntPtr ptr);
    public delegate void ClosedCallback(int id, IntPtr ptr);
    public delegate void MessageCallback(int id, IntPtr message, int size, IntPtr ptr);
    public delegate void FrameCallback(int tr, IntPtr data, int size, IntPtr info, IntPtr ptr);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern void rtcInitLogger(int level, IntPtr callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcCreatePeerConnection(ref Configuration config);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcClosePeerConnection(int pc);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcDeletePeerConnection(int pc);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern void rtcSetUserPointer(int id, IntPtr ptr);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetStateChangeCallback(int pc, StateChangeCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetIceStateChangeCallback(int pc, IceStateChangeCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetGatheringStateChangeCallback(int pc, GatheringStateCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetLocalCandidateCallback(int pc, LocalCandidateCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetDataChannelCallback(int pc, DataChannelCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetTrackCallback(int pc, TrackCallback callback);

    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Ansi)]
    public static extern int rtcSetLocalDescription(int pc, string? type);

    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Ansi)]
    public static extern int rtcSetRemoteDescription(int pc, string sdp, string type);

    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Ansi)]
    public static extern int rtcAddRemoteCandidate(int pc, string candidate, string? mid);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcGetLocalDescription(int pc, byte[] buffer, int size);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcGetSelectedCandidatePair(
        int pc, byte[] local, int localSize, byte[] remote, int remoteSize);

    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Ansi)]
    public static extern int rtcCreateDataChannel(int pc, string label);

    [DllImport(Lib, ExactSpelling = true, CharSet = CharSet.Ansi)]
    public static extern int rtcCreateDataChannelEx(int pc, string label, ref DataChannelInit init);

    // C の bool（1バイト）戻り値のため I1 で受ける
    [DllImport(Lib, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool rtcIsOpen(int id);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcAddTrackEx(int pc, ref TrackInit init);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetOpenCallback(int id, OpenCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetClosedCallback(int id, ClosedCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetMessageCallback(int id, MessageCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSendMessage(int id, byte[] data, int size);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcGetDataChannelLabel(int dc, byte[] buffer, int size);

    /// <summary>送信待ちバイト数（バックプレッシャ判定用）。</summary>
    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcGetBufferedAmount(int id);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcChainRtcpReceivingSession(int tr);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetH264Depacketizer(int tr, int nalSeparator);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetOpusDepacketizer(int tr);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcGetTrackMid(int tr, byte[] buffer, int size);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcSetFrameCallback(int tr, FrameCallback callback);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int rtcRequestKeyframe(int tr);

    /// <summary>ヌル終端ANSI文字列として読む。候補文字列・mid用。</summary>
    public static string PtrToAnsiString(IntPtr ptr) =>
        ptr == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(ptr) ?? "";

    /// <summary>バッファに書かれたヌル終端文字列を取り出す。</summary>
    public static string BufferToString(byte[] buffer, int length)
    {
        if (length <= 0) return "";
        int end = Array.IndexOf(buffer, (byte)0, 0, Math.Min(length, buffer.Length));
        if (end < 0) end = Math.Min(length, buffer.Length);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, end);
    }
}
