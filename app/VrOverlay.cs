using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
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

/// <summary>SteamVR からの知らせ(まとめて受け取る)</summary>
internal sealed class VrEvents
{
    public bool Quit;
    public string? KeyboardDone;  // 入力が確定した文字
    public bool KeyboardClosed;
}

/// <summary>SteamVR のオーバーレイ(大きな画面)を作り、アプリの画面(テクスチャ)を送る。</summary>
internal sealed class VrOverlay : IDisposable
{
    private ulong _handle;
    private ID3D11Texture2D? _shared;
    private uint _w, _h;
    private bool _placedFallback;

    /// <summary>今の置き場所(プレイエリア基準)。つかんで動かすときや当たり判定に使う。</summary>
    public HmdMatrix34_t Transform { get; private set; }
    public bool Placed { get; private set; }
    public float Width { get; private set; } = 1.6f;
    public float Aspect => _w == 0 ? 0.625f : (float)_h / _w;
    public bool Visible { get; private set; }
    public ulong Handle => _handle;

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
        return o;
    }

    public void SetWidth(float w)
    {
        Width = Math.Clamp(w, 0.5f, 4f);
        OpenVR.Overlay.SetOverlayWidthInMeters(_handle, Width * (_anim != null ? _scale : 1f));
    }

    public void SetTransform(HmdMatrix34_t t)
    {
        Transform = t;
        Placed = true;
        OpenVR.Overlay.SetOverlayTransformAbsolute(_handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref t);
    }

    public static bool HeadPose(out HmdMatrix34_t m)
    {
        var poses = new TrackedDevicePose_t[1];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);
        m = poses[0].mDeviceToAbsoluteTracking;
        return poses[0].bPoseIsValid;
    }

    /// <summary>今の頭の向きの正面に置く(上下の傾きは無視して、水平に正面)。</summary>
    public bool PlaceInFront(VrConfig c)
    {
        if (!HeadPose(out var m))
        {
            // 頭の位置がまだ取れない(ヘッドセットを着けていない等): ひとまずプレイエリアの正面に置き、取れたら置き直す
            if (!_placedFallback)
            {
                SetTransform(new HmdMatrix34_t { m0 = 1, m5 = 1, m10 = 1, m7 = 1.5f, m11 = -2f });
                _placedFallback = true;
            }
            return false;
        }
        float px = m.m3, py = m.m7, pz = m.m11;
        // 頭の正面(-Z 方向)を水平にしたもの
        float fx = -m.m2, fz = -m.m10;
        var len = MathF.Sqrt(fx * fx + fz * fz);
        if (len < 1e-3f) { fx = 0; fz = -1; } else { fx /= len; fz /= len; }
        var d = Math.Clamp(c.Distance, 0.5f, 5f);
        // 板の -Z が頭の正面を向くよう、Y軸まわりに回す
        SetTransform(new HmdMatrix34_t
        {
            m0 = -fz, m1 = 0, m2 = -fx, m3 = px + fx * d,
            m4 = 0, m5 = 1, m6 = 0, m7 = py + Math.Clamp(c.Height, -1f, 1f),
            m8 = fx, m9 = 0, m10 = -fz, m11 = pz + fz * d,
        });
        return true;
    }

    /// <summary>まだ置いていない、または頭から遠すぎる(歩いて離れた等)か。</summary>
    public bool NeedsReplace(float limit)
    {
        if (!Placed || _placedFallback && !HeadPose(out _)) return !Placed;
        if (!HeadPose(out var h)) return false;
        return System.Numerics.Vector3.Distance(VrMath.Pos(h), VrMath.Pos(Transform)) > limit;
    }

    public void SetVisible(bool v)
    {
        _anim = null; ApplyLook(1f, 1f);
        Visible = v;
        if (v) OpenVR.Overlay.ShowOverlay(_handle); else OpenVR.Overlay.HideOverlay(_handle);
    }

    // ---- 開く/閉じるの動き: その場でふわっと ----
    // 開く: 少し小さく透けた状態(92%・透明)から 0.25秒で元へ。閉じる: 0.2秒で 94%・透明になってから隠す
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private (bool open, double t0, double dur, float a0, float s0)? _anim;
    private float _alpha = 1f, _scale = 1f;
    public bool Animating => _anim != null;

    public void AnimateVisible(bool v)
    {
        if (v == Visible && _anim == null) return;
        if (v)
        {
            if (!Visible && _anim == null) { _alpha = 0f; _scale = 0.92f; }
            Visible = true;
            ApplyLook(_alpha, _scale);
            OpenVR.Overlay.ShowOverlay(_handle);
            _anim = (true, Clock.Elapsed.TotalSeconds, 0.25, _alpha, _scale);
        }
        else
        {
            Visible = false; // 当たり判定はすぐ外す(見た目だけ消えていく)
            _anim = (false, Clock.Elapsed.TotalSeconds, 0.20, _alpha, _scale);
        }
    }

    /// <summary>入力のループから毎フレーム呼ぶ</summary>
    public void StepAnim()
    {
        if (_anim is not { } a) return;
        var t = (float)Math.Clamp((Clock.Elapsed.TotalSeconds - a.t0) / a.dur, 0, 1);
        if (a.open)
        {
            var e = 1 - MathF.Pow(1 - t, 3); // だんだんゆっくり
            ApplyLook(a.a0 + (1 - a.a0) * e, a.s0 + (1 - a.s0) * e);
        }
        else
        {
            var e = t * t; // だんだん速く
            ApplyLook(a.a0 * (1 - e), a.s0 + (0.94f - a.s0) * e);
        }
        if (t >= 1)
        {
            _anim = null;
            if (!a.open) { OpenVR.Overlay.HideOverlay(_handle); ApplyLook(1f, 1f); _alpha = 0f; _scale = 0.92f; }
        }
    }

    private void ApplyLook(float alpha, float scale)
    {
        _alpha = alpha; _scale = scale;
        OpenVR.Overlay.SetOverlayAlpha(_handle, Math.Clamp(alpha, 0f, 1f));
        OpenVR.Overlay.SetOverlayWidthInMeters(_handle, Width * scale);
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

    /// <summary>SteamVR からの知らせを処理する。</summary>
    public VrEvents PumpEvents()
    {
        var r = new VrEvents();
        var ev = new VREvent_t();
        var size = (uint)Marshal.SizeOf<VREvent_t>();
        if (OpenVR.System == null) { r.Quit = true; return r; }
        while (OpenVR.System.PollNextEvent(ref ev, size))
        {
            if ((EVREventType)ev.eventType == EVREventType.VREvent_Quit)
            {
                OpenVR.System.AcknowledgeQuit_Exiting();
                r.Quit = true;
            }
        }
        while (OpenVR.Overlay.PollNextOverlayEvent(_handle, ref ev, size))
        {
            switch ((EVREventType)ev.eventType)
            {
                case EVREventType.VREvent_KeyboardDone:
                    var sb = new StringBuilder(1024);
                    OpenVR.Overlay.GetKeyboardText(sb, 1024);
                    r.KeyboardDone = sb.ToString();
                    break;
                case EVREventType.VREvent_KeyboardClosed:
                    r.KeyboardClosed = true;
                    break;
            }
        }
        return r;
    }

    /// <summary>オーバーレイを消す(OpenVR の終了は VrManager が行う)。</summary>
    public void Dispose()
    {
        try { if (_handle != 0) OpenVR.Overlay?.DestroyOverlay(_handle); } catch { /* SteamVR 終了済み */ }
        _shared?.Dispose();
    }
}
