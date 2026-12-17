using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;

namespace DeskBridge.Client.Media;

/// <summary>
/// D3D11 スワップチェーン描画。MFデコーダ出力のNV12テクスチャを
/// VideoProcessor で BGRA へ変換し、レターボックスで表示する（CPU読み戻しなし）。
/// 全メソッドは内部ロックで直列化する（デコードスレッドのPresentとUIスレッドのResizeが競合しない）。
/// </summary>
internal sealed class D3D11VideoRenderer : IDisposable
{
    private readonly object _lock = new();
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly IDXGISwapChain1 _swapChain;

    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private int _processorSourceWidth;
    private int _processorSourceHeight;
    private int _processorOutputWidth;
    private int _processorOutputHeight;

    private int _width;
    private int _height;
    private bool _disposed;

    public D3D11VideoRenderer(IntPtr hwnd, int width, int height)
    {
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        D3D11.D3D11CreateDevice(
            null, DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            null!, out _device, out _context).CheckError();
        _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _context.QueryInterface<ID3D11VideoContext>();

        using IDXGIDevice dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetParent<IDXGIAdapter>();
        using IDXGIFactory2 factory = adapter.GetParent<IDXGIFactory2>();

        var swapDesc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
        };
        _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, swapDesc);
    }

    /// <summary>MFデコーダのDXGIデバイスマネージャに渡す同一デバイス。</summary>
    public ID3D11Device Device => _device;

    public (int Width, int Height) Size
    {
        get { lock (_lock) return (_width, _height); }
    }

    public void Resize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        lock (_lock)
        {
            if (_disposed || (width == _width && height == _height)) return;
            _swapChain.ResizeBuffers(0, (uint)width, (uint)height, Format.Unknown, SwapChainFlags.None)
                .CheckError();
            _width = width;
            _height = height;
        }
    }

    /// <summary>
    /// デコード済みサンプルを表示する。DXGIサーフェスでない（ソフトウェアデコード等）場合は false。
    /// </summary>
    public bool PresentSample(IMFSample sample, int sourceWidth, int sourceHeight)
    {
        lock (_lock)
        {
            if (_disposed) return false;

            using IMFMediaBuffer buffer = sample.ConvertToContiguousBuffer();
            using IMFDXGIBuffer? dxgiBuffer = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();
            if (dxgiBuffer is null) return false;

            EnsureVideoProcessor(sourceWidth, sourceHeight);

            IntPtr texturePtr = dxgiBuffer.GetResource(typeof(ID3D11Texture2D).GUID);
            using var texture = new ID3D11Texture2D(texturePtr);
            var inputViewDesc = new VideoProcessorInputViewDescription
            {
                FourCC = 0,
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView
                {
                    MipSlice = 0,
                    ArraySlice = dxgiBuffer.SubresourceIndex,
                },
            };
            using ID3D11VideoProcessorInputView inputView =
                _videoDevice.CreateVideoProcessorInputView(texture, _enumerator!, inputViewDesc);

            using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            ClearBackBuffer(backBuffer);

            var outputViewDesc = new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
            };
            using ID3D11VideoProcessorOutputView outputView =
                _videoDevice.CreateVideoProcessorOutputView(backBuffer, _enumerator!, outputViewDesc);

            Rectangle dest = Letterbox.Fit(sourceWidth, sourceHeight, _width, _height);
            _videoContext.VideoProcessorSetStreamSourceRect(_processor!, 0, true,
                new RawRect(0, 0, sourceWidth, sourceHeight));
            _videoContext.VideoProcessorSetStreamDestRect(_processor!, 0, true,
                new RawRect(dest.X, dest.Y, dest.X + dest.Width, dest.Y + dest.Height));

            var stream = new VideoProcessorStream
            {
                Enable = true,
                OutputIndex = 0,
                InputFrameOrField = 0,
                PastFrames = 0,
                FutureFrames = 0,
                InputSurface = inputView,
            };
            _videoContext.VideoProcessorBlt(_processor!, outputView, 0, 1, new[] { stream });
            // vsync待ちで1フレーム遅らせない（ティアリング許容はM5で設定化）
            _swapChain.Present(0, PresentFlags.None);
            return true;
        }
    }

    /// <summary>黒画面を表示する（切断時・初期表示）。</summary>
    public void PresentBlack()
    {
        lock (_lock)
        {
            if (_disposed) return;
            using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            ClearBackBuffer(backBuffer);
            _swapChain.Present(0, PresentFlags.None);
        }
    }

    private void ClearBackBuffer(ID3D11Texture2D backBuffer)
    {
        using ID3D11RenderTargetView rtv = _device.CreateRenderTargetView(backBuffer);
        _context.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 1f));
    }

    private void EnsureVideoProcessor(int sourceWidth, int sourceHeight)
    {
        if (_processor is not null
            && _processorSourceWidth == sourceWidth && _processorSourceHeight == sourceHeight
            && _processorOutputWidth == _width && _processorOutputHeight == _height)
        {
            return;
        }

        _processor?.Dispose();
        _enumerator?.Dispose();

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = (uint)sourceWidth,
            InputHeight = (uint)sourceHeight,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)_width,
            OutputHeight = (uint)_height,
            Usage = VideoUsage.PlaybackNormal,
        };
        _enumerator = _videoDevice.CreateVideoProcessorEnumerator(contentDesc);
        _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);
        _processorSourceWidth = sourceWidth;
        _processorSourceHeight = sourceHeight;
        _processorOutputWidth = _width;
        _processorOutputHeight = _height;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _processor?.Dispose();
            _enumerator?.Dispose();
            _swapChain.Dispose();
            _videoContext.Dispose();
            _videoDevice.Dispose();
            _context.Dispose();
            _device.Dispose();
        }
    }
}
