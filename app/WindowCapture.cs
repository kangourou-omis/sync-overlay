using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace SyncOverlay;

/// <summary>Windows.Graphics.Capture でウィンドウを D3D11 テクスチャとして受け取る。</summary>
internal sealed class WindowCapture : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public object ContextLock { get; } = new();
    public event Action<ID3D11Texture2D>? FrameArrived;

    private readonly IDirect3DDevice _winrtDevice;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Windows.Graphics.SizeInt32 _size;
    private IntPtr _hwnd;
    private int _frames;

    /// <summary>取り込み中か(大きな画面を閉じている間は止めて、画面描画の負担を減らす)</summary>
    public bool Capturing => _session != null;
    /// <summary>前回呼んでから届いたコマ数(記録用)</summary>
    public int TakeFrameCount() => Interlocked.Exchange(ref _frames, 0);

    private WindowCapture()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out ID3D11Device device, out ID3D11DeviceContext ctx).CheckError();
        Device = device;
        Context = ctx;
        using var dxgi = Device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var inspectable));
        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        Marshal.Release(inspectable);
    }

    public static async Task<WindowCapture> StartAsync(IntPtr hwnd)
    {
        var cap = new WindowCapture { _hwnd = hwnd };

        // Windows 11: 黄色い枠を消す許可を求める(拒否されても続行)
        try { await GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless); }
        catch (Exception e) { Program.Log("borderless request failed: " + e.Message); }

        cap.Resume();
        return cap;
    }

    /// <summary>取り込みを始める(止めていたら再開)。GPU の部品(Device)はそのまま使い続ける。</summary>
    public void Resume()
    {
        if (_session != null) return;
        var item = CreateItemForWindow(_hwnd);
        _size = item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(item);
        _session.IsCursorCaptureEnabled = false;
        try { _session.IsBorderRequired = false; } catch { /* 古いWindowsでは未対応 */ }
        _session.StartCapture();
        Program.Log("capture started");
    }

    /// <summary>取り込みを止める(GPU の部品は残す。手首のチップやキーボードの絵に使っているため)</summary>
    public void Pause()
    {
        if (_session == null) return;
        if (_pool != null) _pool.FrameArrived -= OnFrameArrived;
        _session.Dispose(); _session = null;
        _pool?.Dispose(); _pool = null;
        Program.Log("capture paused");
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool pool, object _)
    {
        try { ProcessFrame(pool); }
        catch (Exception e) { Program.Log("CAPTURE ERROR: " + e); }
    }

    private void ProcessFrame(Direct3D11CaptureFramePool pool)
    {
        using var frame = pool.TryGetNextFrame();
        if (frame == null) return;

        if (frame.ContentSize.Width != _size.Width || frame.ContentSize.Height != _size.Height)
        {
            _size = frame.ContentSize;
            pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
        }

        using var tex = new ID3D11Texture2D(GetTexturePtr(frame.Surface));
        Interlocked.Increment(ref _frames);
        FrameArrived?.Invoke(tex);
    }

    /// <summary>検証用: テクスチャを PNG に保存する。</summary>
    public void SavePng(ID3D11Texture2D src, string path)
    {
        var d = src.Description;
        var desc = new Texture2DDescription(d.Format, d.Width, d.Height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        using var staging = Device.CreateTexture2D(desc);
        lock (ContextLock)
        {
            Context.CopyResource(staging, src);
            var map = Context.Map(staging, 0, MapMode.Read);
            try
            {
                using var bmp = new Bitmap((int)d.Width, (int)d.Height, PixelFormat.Format32bppArgb);
                var bits = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, bmp.PixelFormat);
                for (var y = 0; y < bmp.Height; y++)
                {
                    unsafe
                    {
                        Buffer.MemoryCopy((byte*)map.DataPointer + y * map.RowPitch,
                            (byte*)bits.Scan0 + y * bits.Stride, bits.Stride, bmp.Width * 4);
                    }
                }
                bmp.UnlockBits(bits);
                bmp.Save(path, ImageFormat.Png);
            }
            finally { Context.Unmap(staging, 0); }
        }
    }

    public void Dispose()
    {
        Pause();
        Context.Dispose();
        Device.Dispose();
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    // CsWinRT では [ComImport] インターフェイスへのキャストが通らないため、
    // QueryInterface して vtable を直接呼ぶ(どちらも IUnknown の3関数の次、slot 3 が目的の関数)。
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private static unsafe GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var iidInterop = IID_IGraphicsCaptureItemInterop;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr, ref iidInterop, out var pInterop));
        try
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)pInterop)[3];
            var iidItem = IID_IGraphicsCaptureItem;
            IntPtr pItem;
            Marshal.ThrowExceptionForHR(fn(pInterop, hwnd, &iidItem, &pItem));
            var item = GraphicsCaptureItem.FromAbi(pItem);
            Marshal.Release(pItem);
            return item;
        }
        finally { Marshal.Release(pInterop); }
    }

    private static unsafe IntPtr GetTexturePtr(IDirect3DSurface surface)
    {
        var pSurface = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var iidAccess = IID_IDirect3DDxgiInterfaceAccess;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(pSurface, ref iidAccess, out var pAccess));
            try
            {
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)pAccess)[3];
                var iidTex = typeof(ID3D11Texture2D).GUID;
                IntPtr pTex;
                Marshal.ThrowExceptionForHR(fn(pAccess, &iidTex, &pTex));
                return pTex; // 参照は ID3D11Texture2D ラッパーの Dispose で解放される
            }
            finally { Marshal.Release(pAccess); }
        }
        finally { Marshal.Release(pSurface); }
    }
}
