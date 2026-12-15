using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Vortice.Direct3D11;

namespace SyncOverlay;

/// <summary>
/// VR表示のまとめ役。
/// ・SteamVR が「すでに」動いている時だけオーバーレイを出す(こちらから SteamVR を起動しない)
/// ・アプリ画面(タイトルバーを除いた中身)をキャプチャして、オーバーレイへ送り続ける
/// ・SteamVR が終了したら片付け、また起動されたら出し直す
/// </summary>
internal sealed class VrManager : IDisposable
{
    private readonly Form _form;
    private readonly string _key;
    private readonly Func<string, Task> _notify;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly object _gate = new(); // OpenVR とキャプチャの出し入れはこの鍵の中で行う

    private VrConfig _cfg = new() { Enabled = false }; // ページから設定が届くまでは出さない
    private bool _gotConfig;
    private VrOverlay? _overlay;
    private WindowCapture? _cap;
    private bool _starting;
    private bool _needPlace;
    private bool _windowHidden;
    private Rectangle _crop;
    private DateTime _retryAfter = DateTime.MinValue;
    private string _lastStatus = "";
    private TaskCompletionSource<ID3D11Texture2D>? _shotWait;

    public VrManager(Form form, string profile, Func<string, Task> notify)
    {
        _form = form;
        // プロファイルごとにキーを分ける(1台で2つ起動して試すときに重ならないように)
        _key = new string(profile.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (_key.Length == 0) _key = "default";
        _notify = notify;
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        _form.Resize += (_, _) => UpdateCrop();
        _form.Move += (_, _) => UpdateCrop();
    }

    // ---- ページ(JavaScript)から ----

    public void OnPageMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            switch (r.GetProperty("op").GetString())
            {
                case "config":
                    var c = new VrConfig
                    {
                        Enabled = r.GetProperty("enabled").GetBoolean(),
                        Width = r.GetProperty("width").GetSingle(),
                        Distance = r.GetProperty("distance").GetSingle(),
                        Height = r.GetProperty("height").GetSingle(),
                    };
                    var moved = _gotConfig && (c.Distance != _cfg.Distance || c.Height != _cfg.Height);
                    _cfg = c;
                    _gotConfig = true;
                    lock (_gate)
                    {
                        _overlay?.Apply(c);
                        if (moved) _needPlace = true;
                    }
                    Tick();
                    break;
                case "summon":
                    lock (_gate) _needPlace = true;
                    Tick();
                    break;
                case "status":
                    _lastStatus = "";
                    Tick();
                    break;
            }
        }
        catch (Exception e) { Program.Log("VR message error: " + e.Message); }
    }

    public void SetWindowHidden(bool hidden)
    {
        _windowHidden = hidden;
        lock (_gate) _overlay?.SetVisible(!hidden);
        Tick();
    }

    // ---- 定期処理(UIスレッド) ----

    private void Tick()
    {
        try { TickCore(); }
        catch (Exception e) { Program.Log("VR tick error: " + e); Status("error", "VR表示でエラーが起きました"); }
    }

    private void TickCore()
    {
        if (!_gotConfig) return;
        var running = IsSteamVrRunning();

        if (_overlay == null)
        {
            if (!_cfg.Enabled) { Status("disabled", "VR表示はオフです"); return; }
            if (!running) { Status("waiting", "SteamVR が起動するとVRに表示します"); return; }
            if (DateTime.Now < _retryAfter || _starting) return;
            Start();
            return;
        }

        // ここからはオーバーレイが出ている時
        bool alive;
        lock (_gate) alive = running && _overlay.PumpEvents();
        if (!alive || !_cfg.Enabled)
        {
            StopVr();
            _retryAfter = DateTime.Now.AddSeconds(5); // 終了直後の SteamVR へすぐ繋ぎ直さない
            Tick();
            return;
        }

        lock (_gate)
        {
            if (_needPlace && _overlay.PlaceInFront(_cfg)) _needPlace = false;
        }
        UpdateCrop();
        if (_windowHidden) Status("hidden", "ウィンドウが最小化されているため、VRには表示していません");
        else Status("on", "VRに表示しています");
    }

    private async void Start()
    {
        _starting = true;
        VrOverlay? ov = null;
        try
        {
            lock (_gate) ov = VrOverlay.TryCreate(_key);
            if (ov == null)
            {
                _retryAfter = DateTime.Now.AddSeconds(10);
                Status("error", "SteamVR に接続できませんでした。少し待って再試行します");
                return;
            }
            Program.Log("VR overlay created");
            UpdateCrop();
            var cap = _cap ?? await WindowCapture.StartAsync(_form.Handle);
            lock (_gate)
            {
                ov.Apply(_cfg);
                ov.SetVisible(!_windowHidden);
                _overlay = ov;
                _needPlace = true;
                if (_cap == null) { _cap = cap; _cap.FrameArrived += OnFrame; }
            }
        }
        catch (Exception e)
        {
            Program.Log("VR start error: " + e);
            if (ov != null && ov != _overlay) lock (_gate) ov.Dispose();
            StopVr();
            _retryAfter = DateTime.Now.AddSeconds(10);
            Status("error", "VR表示を始められませんでした");
        }
        finally { _starting = false; }
        Tick();
    }

    private void StopVr()
    {
        lock (_gate)
        {
            if (_overlay != null) Program.Log("VR overlay closed");
            _overlay?.Dispose();
            _overlay = null;
            if (_shotWait == null) StopCapture();
        }
    }

    private void StopCapture()
    {
        if (_cap == null) return;
        _cap.FrameArrived -= OnFrame;
        _cap.Dispose();
        _cap = null;
    }

    // ---- キャプチャのスレッドから ----

    private void OnFrame(ID3D11Texture2D tex)
    {
        lock (_gate)
        {
            if (_cap == null) return;
            if (_shotWait != null)
            {
                var copy = CopyRegion(_cap, tex, _crop);
                _shotWait.TrySetResult(copy);
                _shotWait = null;
            }
            if (_overlay != null && !_windowHidden && _crop.Width > 0) _overlay.Submit(_cap, tex, _crop);
        }
    }

    // ---- 確認用: VRへ送る範囲を PNG に保存(VR機器が無くても切り抜きを確かめられる) ----

    public async Task SaveShotAsync(string path, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs);
            UpdateCrop();
            var wait = new TaskCompletionSource<ID3D11Texture2D>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_cap == null)
            {
                var cap = await WindowCapture.StartAsync(_form.Handle);
                lock (_gate) { _cap = cap; _cap.FrameArrived += OnFrame; }
            }
            lock (_gate) _shotWait = wait;
            _form.Invalidate(true); // 新しいフレームを出させる
            using var tex = await wait.Task.WaitAsync(TimeSpan.FromSeconds(10));
            lock (_gate) _cap!.SavePng(tex, path);
            Program.Log($"vrshot saved {path} crop={_crop}");
            lock (_gate) if (_overlay == null) StopCapture();
        }
        catch (Exception e) { Program.Log("vrshot error: " + e); }
    }

    private static ID3D11Texture2D CopyRegion(WindowCapture cap, ID3D11Texture2D src, Rectangle crop)
    {
        var d = src.Description;
        var w = (uint)Math.Clamp(crop.Width, 1, (int)d.Width - crop.X);
        var h = (uint)Math.Clamp(crop.Height, 1, (int)d.Height - crop.Y);
        var dst = cap.Device.CreateTexture2D(new Texture2DDescription(d.Format, w, h, 1, 1));
        lock (cap.ContextLock)
            cap.Context.CopySubresourceRegion(dst, 0, 0, 0, 0, src, 0,
                new Vortice.Mathematics.Box(crop.X, crop.Y, 0, crop.X + (int)w, crop.Y + (int)h, 1));
        return dst;
    }

    // ---- 補助 ----

    /// <summary>キャプチャ画像の中で、ウィンドウの中身(タイトルバーと枠を除く)がある範囲。</summary>
    private void UpdateCrop()
    {
        if (!_form.IsHandleCreated || _form.WindowState == FormWindowState.Minimized) return;
        if (DwmGetWindowAttribute(_form.Handle, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) != 0) return;
        var origin = new POINT();
        if (!ClientToScreen(_form.Handle, ref origin)) return;
        if (!GetClientRect(_form.Handle, out var client)) return;
        var crop = new Rectangle(origin.X - frame.Left, origin.Y - frame.Top, client.Right, client.Bottom);
        crop.Intersect(new Rectangle(0, 0, frame.Right - frame.Left, frame.Bottom - frame.Top));
        lock (_gate) _crop = crop;
    }

    private static bool IsSteamVrRunning()
    {
        var ps = Process.GetProcessesByName("vrserver");
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }

    private void Status(string state, string message)
    {
        var json = JsonSerializer.Serialize(new { state, message });
        if (json == _lastStatus) return;
        _lastStatus = json;
        Program.Log("VR status " + state);
        _ = _notify(json);
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate) { _shotWait = null; }
        StopVr();
        lock (_gate) StopCapture();
    }

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT r);
}
