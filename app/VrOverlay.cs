using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Valve.VR;

namespace SyncOverlay;

/// <summary>VRでの置き方(ページの設定から送られてくる)</summary>
internal sealed class VrConfig
{
    public bool Enabled { get; set; } = true;
    public float Width { get; set; } = 1.6f;     // 板の横幅(m)
    public float Distance { get; set; } = 1.5f;  // 目からの距離(m)
    public float Height { get; set; } = -0.1f;   // 目の高さからのずれ(m)
}

/// <summary>SteamVR のオーバーレイを1枚作り、アプリの画面(テクスチャ)を送る。</summary>
internal sealed class VrOverlay : IDisposable
{
    private ulong _handle;
    private ID3D11Texture2D? _shared;
    private uint _w, _h;
    private bool _placedFallback;

    public static VrOverlay? TryCreate(string key)
    {
        var err = EVRInitError.None;
        OpenVR.Init(ref err, EVRApplicationType.VRApplication_Overlay);
        if (err != EVRInitError.None) { Program.Log("OpenVR init error: " + err); return null; }

        var o = new VrOverlay();
        var oe = OpenVR.Overlay.CreateOverlay("io.github.syncoverlay." + key, "Sync Overlay", ref o._handle);
        if (oe != EVROverlayError.None)
        {
            Program.Log("CreateOverlay error: " + oe);
            OpenVR.Shutdown();
            return null;
        }
        OpenVR.Overlay.ShowOverlay(o._handle);
        return o;
    }

    public void Apply(VrConfig c) => OpenVR.Overlay.SetOverlayWidthInMeters(_handle, Math.Clamp(c.Width, 0.5f, 4f));

    /// <summary>今の頭の向きの正面に置く(上下の傾きは無視して、水平に正面)。</summary>
    public bool PlaceInFront(VrConfig c)
    {
        var poses = new TrackedDevicePose_t[1];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);
        if (!poses[0].bPoseIsValid)
        {
            // 頭の位置がまだ取れない(ヘッドセットを着けていない等): ひとまずプレイエリアの正面に置き、取れたら置き直す
            if (!_placedFallback)
            {
                var f = new HmdMatrix34_t { m0 = 1, m5 = 1, m10 = 1, m7 = 1.5f, m11 = -2f };
                OpenVR.Overlay.SetOverlayTransformAbsolute(_handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref f);
                _placedFallback = true;
            }
            return false;
        }
        var m = poses[0].mDeviceToAbsoluteTracking;
        float px = m.m3, py = m.m7, pz = m.m11;
        // 頭の正面(-Z 方向)を水平にしたもの
        float fx = -m.m2, fz = -m.m10;
        var len = MathF.Sqrt(fx * fx + fz * fz);
        if (len < 1e-3f) { fx = 0; fz = -1; } else { fx /= len; fz /= len; }
        var d = Math.Clamp(c.Distance, 0.5f, 5f);
        // 板の -Z が頭の正面を向くよう、Y軸まわりに回す
        var t = new HmdMatrix34_t
        {
            m0 = -fz, m1 = 0, m2 = -fx, m3 = px + fx * d,
            m4 = 0, m5 = 1, m6 = 0, m7 = py + Math.Clamp(c.Height, -1f, 1f),
            m8 = fx, m9 = 0, m10 = -fz, m11 = pz + fz * d,
        };
        OpenVR.Overlay.SetOverlayTransformAbsolute(_handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref t);
        return true;
    }

    public void SetVisible(bool v)
    {
        if (v) OpenVR.Overlay.ShowOverlay(_handle); else OpenVR.Overlay.HideOverlay(_handle);
    }

    /// <summary>キャプチャした画面のうち、crop の範囲(ウィンドウの中身)だけを送る。</summary>
    public void Submit(WindowCapture cap, ID3D11Texture2D src, Rectangle crop)
    {
        var d = src.Description;
        var x = (uint)Math.Clamp(crop.X, 0, (int)d.Width - 1);
        var y = (uint)Math.Clamp(crop.Y, 0, (int)d.Height - 1);
        var w = (uint)Math.Clamp(crop.Width, 1, (int)(d.Width - x));
        var h = (uint)Math.Clamp(crop.Height, 1, (int)(d.Height - y));
        lock (cap.ContextLock)
        {
            if (_shared == null || _w != w || _h != h)
            {
                _shared?.Dispose();
                _w = w; _h = h;
                // SteamVR 側のプロセスから開けるよう共有フラグ付きで作る
                _shared = cap.Device.CreateTexture2D(new Texture2DDescription(
                    Format.B8G8R8A8_UNorm, _w, _h, 1, 1,
                    BindFlags.ShaderResource | BindFlags.RenderTarget,
                    ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.Shared));
            }
            cap.Context.CopySubresourceRegion(_shared, 0, 0, 0, 0, src, 0, new Vortice.Mathematics.Box((int)x, (int)y, 0, (int)(x + w), (int)(y + h), 1));
            cap.Context.Flush();
        }
        var t = new Texture_t { handle = _shared.NativePointer, eType = ETextureType.DirectX, eColorSpace = EColorSpace.Auto };
        var e = OpenVR.Overlay.SetOverlayTexture(_handle, ref t);
        if (e != EVROverlayError.None) Program.Log("SetOverlayTexture error: " + e);
    }

    /// <summary>SteamVR からの知らせを処理する。SteamVR が終了するときは false。</summary>
    public bool PumpEvents()
    {
        var ev = new VREvent_t();
        var size = (uint)Marshal.SizeOf<VREvent_t>();
        while (OpenVR.System != null && OpenVR.System.PollNextEvent(ref ev, size))
        {
            if ((EVREventType)ev.eventType == EVREventType.VREvent_Quit)
            {
                OpenVR.System.AcknowledgeQuit_Exiting();
                return false;
            }
        }
        return OpenVR.System != null;
    }

    public void Dispose()
    {
        try { if (_handle != 0) OpenVR.Overlay?.DestroyOverlay(_handle); } catch { /* SteamVR 終了済み */ }
        _shared?.Dispose();
        OpenVR.Shutdown();
    }
}
