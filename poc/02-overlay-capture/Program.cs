// PoC 02: WebView2 の描画を GPU テクスチャとして取り出し、SteamVR のオーバーレイに表示する。
//
// 流れ: WebView2 を載せたウィンドウ → Windows.Graphics.Capture(WGC) → ID3D11Texture2D
//       → 共有可能な自前テクスチャへ CopyResource → IVROverlay::SetOverlayTexture(DirectX)
// 映像はこのPCのGPU内で受け渡すだけで、保存・送信はしない(--snapshot の検証用PNGを除く)。
//
// 使い方:
//   Poc02.exe              SteamVR が起動していればオーバーレイに表示(なければスナップショットのみ)
//   Poc02.exe --snapshot   SteamVR を使わず、再生中の1フレームを snapshot.png に保存して終了
using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Valve.VR;

namespace Poc02;

internal static class Program
{
    internal const string AppHost = "io.github.syncoverlay.app";
    internal static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "poc02.log");

    internal static void Log(string line)
    {
        var stamped = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        lock (LogPath) File.AppendAllText(LogPath, stamped + Environment.NewLine);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        File.WriteAllText(LogPath, "");
        ApplicationConfiguration.Initialize();
        Application.Run(new HostForm(snapshotOnly: args.Contains("--snapshot")));
    }
}

internal sealed class HostForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly bool _snapshotOnly;
    private WindowCapture? _capture;
    private VrOverlay? _overlay;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _snapshotTaken;
    private int _frames;

    public HostForm(bool snapshotOnly)
    {
        _snapshotOnly = snapshotOnly;
        Text = "PoC02";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        ClientSize = new Size(1280, 720);
        Controls.Add(_web);
        Load += async (_, _) =>
        {
            try { await InitAsync(); }
            catch (Exception e) { Program.Log("FATAL: " + e); Close(); }
        };
        FormClosed += (_, _) => { _capture?.Dispose(); _overlay?.Dispose(); };
    }

    private async Task InitAsync()
    {
        // PoC用: ユーザー操作なしでも音ありで再生できるよう自動再生ポリシーを緩める
        var env = await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(AppContext.BaseDirectory, "webview-data"),
            options: new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
        await _web.EnsureCoreWebView2Async(env);
        var core = _web.CoreWebView2;
        core.SetVirtualHostNameToFolderMapping(Program.AppHost,
            Path.Combine(AppContext.BaseDirectory, "web"), CoreWebView2HostResourceAccessKind.Allow);
        core.WebMessageReceived += (_, e) => Program.Log("page: " + e.TryGetWebMessageAsString());
        core.Navigate($"https://{Program.AppHost}/player.html?v=M7lc1UVf-VE&auto=1&sound=1");

        if (!_snapshotOnly)
        {
            _overlay = VrOverlay.TryCreate();
            Program.Log(_overlay != null ? "OpenVR: overlay created" : "OpenVR: unavailable -> snapshot only");
        }

        _capture = await WindowCapture.StartAsync(Handle);
        _capture.FrameArrived += OnFrame;
        Program.Log("capture started");
    }

    // WGC のフレームプール(フリースレッド)から呼ばれる
    private void OnFrame(Vortice.Direct3D11.ID3D11Texture2D tex)
    {
        try { HandleFrame(tex); }
        catch (Exception e) { Program.Log("FRAME ERROR: " + e); BeginInvoke(Close); }
    }

    private void HandleFrame(Vortice.Direct3D11.ID3D11Texture2D tex)
    {
        _frames++;
        if (_frames % 60 == 1) Program.Log($"frame #{_frames} {tex.Description.Width}x{tex.Description.Height}");

        _overlay?.Submit(_capture!, tex);

        // 再生が始まって映像が出ている頃(起動12秒後)に1枚だけ保存して、取り出せているか確認する
        if (!_snapshotTaken && _clock.Elapsed.TotalSeconds > 12)
        {
            _snapshotTaken = true;
            var path = Path.Combine(AppContext.BaseDirectory, "snapshot.png");
            _capture!.SavePng(tex, path);
            Program.Log($"snapshot saved: {path}");
            if (_snapshotOnly || _overlay == null) BeginInvoke(Close);
        }
    }
}
