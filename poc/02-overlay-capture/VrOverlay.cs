using Vortice.Direct3D11;
using Vortice.DXGI;
using Valve.VR;

namespace Poc02;

/// <summary>SteamVR のオーバーレイを1枚作り、テクスチャを送る。</summary>
internal sealed class VrOverlay : IDisposable
{
    private ulong _handle;
    private ID3D11Texture2D? _shared;
    private uint _w, _h;

    public static VrOverlay? TryCreate()
    {
        // SteamVR が動いていないときに Init すると SteamVR を起動しにいくので、先に確認する
        if (!OpenVR.IsRuntimeInstalled() || !OpenVR.IsHmdPresent())
        {
            Program.Log("OpenVR: runtime not installed or HMD not present");
            return null;
        }
        var err = EVRInitError.None;
        OpenVR.Init(ref err, EVRApplicationType.VRApplication_Overlay);
        if (err != EVRInitError.None)
        {
            Program.Log("OpenVR init error: " + err);
            return null;
        }

        var o = new VrOverlay();
        var oe = OpenVR.Overlay.CreateOverlay("io.github.syncoverlay.poc02", "Sync Overlay PoC", ref o._handle);
        if (oe != EVROverlayError.None)
        {
            Program.Log("CreateOverlay error: " + oe);
            OpenVR.Shutdown();
            return null;
        }

        OpenVR.Overlay.SetOverlayWidthInMeters(o._handle, 1.6f);

        // 立った状態の原点から 正面2m・高さ1.5m に置く(PoC用の固定位置)
        var m = new HmdMatrix34_t
        {
            m0 = 1, m1 = 0, m2 = 0, m3 = 0,
            m4 = 0, m5 = 1, m6 = 0, m7 = 1.5f,
            m8 = 0, m9 = 0, m10 = 1, m11 = -2f,
        };
        OpenVR.Overlay.SetOverlayTransformAbsolute(o._handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref m);
        OpenVR.Overlay.ShowOverlay(o._handle);
        return o;
    }

    public void Submit(WindowCapture cap, ID3D11Texture2D src)
    {
        var d = src.Description;
        lock (cap.ContextLock)
        {
            if (_shared == null || _w != d.Width || _h != d.Height)
            {
                _shared?.Dispose();
                _w = d.Width; _h = d.Height;
                // SteamVR 側のプロセスから開けるよう共有フラグ付きで作る
                _shared = cap.Device.CreateTexture2D(new Texture2DDescription(
                    Format.B8G8R8A8_UNorm, _w, _h, 1, 1,
                    BindFlags.ShaderResource | BindFlags.RenderTarget,
                    ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.Shared));
            }
            cap.Context.CopyResource(_shared, src);
            cap.Context.Flush();
        }

        var t = new Texture_t
        {
            handle = _shared.NativePointer,
            eType = ETextureType.DirectX,
            eColorSpace = EColorSpace.Auto,
        };
        var e = OpenVR.Overlay.SetOverlayTexture(_handle, ref t);
        if (e != EVROverlayError.None) Program.Log("SetOverlayTexture error: " + e);
    }

    public void Dispose()
    {
        if (_handle != 0) OpenVR.Overlay?.DestroyOverlay(_handle);
        _shared?.Dispose();
        OpenVR.Shutdown();
    }
}
