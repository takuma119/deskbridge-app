using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace DeskBridge.Client.Media;

/// <summary>
/// Media Foundation H.264デコーダMFT（低遅延モード）。
/// スパイクBの知見: Microsoft H264 Video Decoder MFT、MF_LOW_LATENCY 設定可、
/// CODECAPI_AVLowLatencyMode は ICodecAPI 非対応、MF_SA_D3D11_AWARE で
/// DXGIサーフェス出力（DXVA経路）、溜め込み1フレーム。
/// デコードスレッドからのみ呼ぶこと。
/// </summary>
internal sealed class MfH264Decoder : IDisposable
{
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);   // MF_E_TRANSFORM_NEED_MORE_INPUT
    private const int StreamChange = unchecked((int)0xC00D6D61);    // MF_E_TRANSFORM_STREAM_CHANGE
    private const int NotAccepting = unchecked((int)0xC00D36B5);    // MF_E_NOTACCEPTING

    private readonly ID3D11Device _device;
    private readonly Action<string> _log;

    private IMFTransform? _decoder;
    private IMFDXGIDeviceManager? _deviceManager;
    private long _sampleIndex;

    public MfH264Decoder(ID3D11Device device, Action<string> log)
    {
        _device = device;
        _log = log;
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool IsInitialized => _decoder is not null;

    /// <summary>
    /// 解像度を指定して初期化する。既に別解像度で初期化済みなら作り直す
    /// （表示モード切替でSPSが変わった場合）。
    /// </summary>
    public void EnsureInitialized(int width, int height)
    {
        if (_decoder is not null && Width == width && Height == height)
            return;

        DisposeDecoder();
        _decoder = CreateDecoder(width, height);
        Width = width;
        Height = height;
        _sampleIndex = 0;
    }

    /// <summary>参照を捨てる（欠落後にIDRから再開するため）。</summary>
    public void Flush()
    {
        if (_decoder is null) return;
        try
        {
            _decoder.ProcessMessage(TMessageType.MessageCommandFlush, 0);
        }
        catch (Exception ex)
        {
            _log($"デコーダflush失敗: {ex.Message}（作り直します）");
            DisposeDecoder();
        }
    }

    /// <summary>
    /// アクセスユニット1個を投入し、出力があれば最新1枚だけ返す（呼び出し側がDispose）。
    /// 出力がまだ無い場合は output=null で true。デコードエラー時は false（作り直し済み）。
    /// </summary>
    public bool TryDecode(VideoFrame frame, out IMFSample? output, out double decodeMilliseconds)
    {
        output = null;
        decodeMilliseconds = 0;
        if (_decoder is null) return false;

        long submitTimestamp = Stopwatch.GetTimestamp();
        try
        {
            using IMFSample input = CreateInputSample(frame.Data);
            try
            {
                _decoder.ProcessInput(0, input, 0);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (ex.ResultCode.Code == NotAccepting)
            {
                // 出力を吐き出してから再投入。それでも駄目ならこのフレームは捨てる
                output = DrainOutput();
                _decoder.ProcessInput(0, input, 0);
            }

            IMFSample? drained = DrainOutput();
            if (drained is not null)
            {
                output?.Dispose();
                output = drained;
            }
            decodeMilliseconds =
                (Stopwatch.GetTimestamp() - submitTimestamp) * 1000.0 / Stopwatch.Frequency;
            return true;
        }
        catch (Exception ex)
        {
            _log($"デコードエラー: {ex.Message}（デコーダを作り直し、IDR待ちに入ります）");
            output?.Dispose();
            output = null;
            DisposeDecoder();
            return false;
        }
    }

    /// <summary>ProcessOutputを回し、最新サンプルだけ残して他は破棄する。</summary>
    private IMFSample? DrainOutput()
    {
        IMFSample? latest = null;
        while (true)
        {
            var outBuffer = new OutputDataBuffer { StreamID = 0, Sample = null!, Events = null! };
            SharpGen.Runtime.Result result = _decoder!.ProcessOutput(
                ProcessOutputFlags.None, 1, ref outBuffer, out _);
            if (result.Code == NeedMoreInput)
                return latest;
            if (result.Code == StreamChange)
            {
                // SPSの解像度が入力タイプと違う場合に来る。出力タイプを再交渉する
                using IMFMediaType newType = _decoder.GetOutputAvailableType(0, 0);
                _decoder.SetOutputType(0, newType, 0);
                try
                {
                    ulong packed = newType.GetUInt64(MediaTypeAttributeKeys.FrameSize);
                    Width = (int)(packed >> 32);
                    Height = (int)(packed & 0xFFFFFFFF);
                    _log($"デコーダ出力解像度: {Width}x{Height}（ストリーム変更）");
                }
                catch
                {
                    // FrameSizeが読めなくてもデコード自体は続ける
                }
                continue;
            }
            result.CheckError();
            latest?.Dispose();
            latest = outBuffer.Sample;
        }
    }

    private IMFTransform CreateDecoder(int width, int height)
    {
        var inputInfo = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.H264,
        };
        var outputInfo = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.NV12,
        };

        IMFActivate? chosen = null;
        IMFActivateCollection? chosenCollection = null;
        string chosenName = "";
        foreach (uint flags in new[]
        {
            (uint)(EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter),
            (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagSortandfilter),
            (uint)EnumFlag.EnumFlagSortandfilter,
        })
        {
            // コレクションを破棄すると中身のIMFActivateも解放されるため、
            // 選択したものを含むコレクションはActivateObject完了まで生かす（スパイクBの知見）
            IMFActivateCollection acts = MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoDecoder, flags, inputInfo, outputInfo);
            foreach (IMFActivate act in acts)
            {
                if (chosen is null)
                {
                    chosen = act;
                    chosenName = act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "(no name)";
                }
            }
            if (chosen is not null)
            {
                chosenCollection = acts;
                break;
            }
            acts.Dispose();
        }
        if (chosen is null)
            throw new InvalidOperationException("H.264デコーダMFTが見つかりません");

        IMFTransform decoder = chosen.ActivateObject<IMFTransform>();
        chosenCollection?.Dispose();
        _log($"デコーダ: {chosenName} ({width}x{height})");

        // 低遅延設定。CODECAPI側はこのMFTでは非対応だったため試行のみ（非致命）
        try
        {
            decoder.Attributes.Set(SinkWriterAttributeKeys.LowLatency, 1u).CheckError();
        }
        catch (Exception ex)
        {
            _log($"MF_LOW_LATENCY設定失敗: {ex.Message}");
        }
        TrySetCodecApiLowLatency(decoder);

        bool d3d11Aware = false;
        try
        {
            d3d11Aware = decoder.Attributes.GetUInt32(TransformAttributeKeys.D3D11Aware) != 0;
        }
        catch
        {
            // 属性なし = 非対応
        }
        if (d3d11Aware)
        {
            _deviceManager = MediaFactory.MFCreateDXGIDeviceManager();
            _deviceManager.ResetDevice(_device).CheckError();
            decoder.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_deviceManager.NativePointer);
        }
        else
        {
            _log("警告: デコーダがD3D11非対応のためDXGIサーフェス出力になりません");
        }

        using IMFMediaType inType = CreateMediaType(VideoFormatGuids.H264, width, height);
        decoder.SetInputType(0, inType, 0);
        using IMFMediaType outType = CreateMediaType(VideoFormatGuids.NV12, width, height);
        decoder.SetOutputType(0, outType, 0);

        decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        return decoder;
    }

    private IMFSample CreateInputSample(byte[] frame)
    {
        int hr = MFCreateMemoryBuffer((uint)frame.Length, out IntPtr bufferPtr);
        Marshal.ThrowExceptionForHR(hr);
        using var buffer = new IMFMediaBuffer(bufferPtr);
        buffer.Lock(out IntPtr dest, out _, out _);
        Marshal.Copy(frame, 0, dest, frame.Length);
        buffer.Unlock();
        buffer.CurrentLength = frame.Length;

        hr = MFCreateSample(out IntPtr samplePtr);
        Marshal.ThrowExceptionForHR(hr);
        var sample = new IMFSample(samplePtr);
        sample.AddBuffer(buffer);
        const long durationHns = 10_000_000L / 60;
        sample.SampleTime = _sampleIndex++ * durationHns;
        sample.SampleDuration = durationHns;
        return sample;
    }

    private static IMFMediaType CreateMediaType(Guid subtype, int width, int height)
    {
        int hr = MFCreateMediaType(out IntPtr ptr);
        Marshal.ThrowExceptionForHR(hr);
        var type = new IMFMediaType(ptr);
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, subtype).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameSize, MediaFactory.PackSize((uint)width, (uint)height)).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameRate, MediaFactory.PackRatio(60, 1)).CheckError();
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u).CheckError(); // Progressive
        return type;
    }

    private void DisposeDecoder()
    {
        _decoder?.Dispose();
        _decoder = null;
        _deviceManager?.Dispose();
        _deviceManager = null;
        Width = 0;
        Height = 0;
    }

    public void Dispose() => DisposeDecoder();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IntPtr sample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint maxLength, out IntPtr buffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IntPtr mediaType);

    /// <summary>
    /// ICodecAPI::SetValue(CODECAPI_AVLowLatencyMode, VARIANT_TRUE) を試す。
    /// VorticeにICodecAPIラッパが無いためvtableを直接呼ぶ。
    /// スパイクBでは Microsoft H264 MFT が E_NOINTERFACE で非対応だった（非致命）。
    /// </summary>
    private unsafe void TrySetCodecApiLowLatency(IMFTransform decoder)
    {
        var iid = new Guid("901db4c7-31ce-41a2-85dc-8fdbd41ff8bd"); // ICodecAPI
        int hr = Marshal.QueryInterface(decoder.NativePointer, ref iid, out IntPtr codecApi);
        if (hr < 0 || codecApi == IntPtr.Zero)
            return;
        try
        {
            // vtable: [0]=QueryInterface [1]=AddRef [2]=Release [3]=SetValue
            IntPtr vtable = Marshal.ReadIntPtr(codecApi);
            IntPtr setValuePtr = Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size);
            var setValue = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)setValuePtr;
            var key = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee"); // CODECAPI_AVLowLatencyMode
            var value = new Variant { Vt = 11 /* VT_BOOL */, BoolValue = -1 /* VARIANT_TRUE */ };
            hr = setValue(codecApi, &key, &value);
            if (hr >= 0)
                _log("CODECAPI_AVLowLatencyMode: 設定成功");
        }
        finally
        {
            Marshal.Release(codecApi);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public short BoolValue;
    }
}
