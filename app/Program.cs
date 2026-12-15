// アプリ本体(M1: デスクトップ版)
// C# は WebView2 を表示する外枠だけ。同期の処理はすべて web/index.html(JavaScript)側にある。
// (同じページをそのままブラウザ版の参加画面にも使えるようにするため)
//
// 起動オプション:
//   --server ws://127.0.0.1:8787   同期サーバー(省略時はローカル開発サーバー)
//   --profile NAME                 設定・保存データを分ける(1台のPCで複数起動して試すとき用)
//   --query "room=ABC123&name=..." ページに渡す追加パラメータ(自動テスト用)
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SyncOverlay;

internal static class Program
{
    // 仮のアプリ識別子(YouTube の Referer にも使われる)。正式名が決まったら置き換える。
    internal const string AppHost = "io.github.syncoverlay.app";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(new Options(args)));
    }
}

internal sealed class Options
{
    public string Server { get; } = "ws://127.0.0.1:8787";
    public string Profile { get; } = "default";
    public string Query { get; } = "";
    public string? Screenshot { get; } // 確認用: 起動15秒後に画面をPNGで保存する

    public Options(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--server": Server = args[++i]; break;
                case "--profile": Profile = args[++i]; break;
                case "--query": Query = args[++i]; break;
                case "--screenshot": Screenshot = args[++i]; break;
            }
        }
    }
}

internal sealed class MainForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly Options _opt;
    private readonly string _logPath;

    public MainForm(Options opt)
    {
        _opt = opt;
        _logPath = Path.Combine(AppContext.BaseDirectory, $"app-{opt.Profile}.log");
        Text = $"Sync Overlay (仮) - {opt.Profile}";
        ClientSize = new Size(1280, 800);
        Controls.Add(_web);
        Load += async (_, _) =>
        {
            try { await InitAsync(); }
            catch (Exception e) { Log("FATAL " + e); MessageBox.Show(e.Message, "起動エラー"); Close(); }
        };
    }

    private async Task InitAsync()
    {
        File.WriteAllText(_logPath, "");
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SyncOverlay", "webview-" + _opt.Profile);

        // 同期のため、ホストの操作に合わせて視聴者側でも再生を始められるようにする。
        // (視聴者は自分で部屋に参加している=同意している。プレイヤーは画面に表示されている時だけ再生する)
        var env = await CoreWebView2Environment.CreateAsync(
            userDataFolder: dataDir,
            options: new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
        await _web.EnsureCoreWebView2Async(env);
        var core = _web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = true;
        core.SetVirtualHostNameToFolderMapping(Program.AppHost,
            Path.Combine(AppContext.BaseDirectory, "web"), CoreWebView2HostResourceAccessKind.Allow);

        core.WebMessageReceived += (_, e) => Log(e.TryGetWebMessageAsString());

        // ウィンドウを最小化したら一時停止する(YouTube規約: 見えていないプレイヤーで再生しない)
        Resize += async (_, _) =>
        {
            var hidden = WindowState == FormWindowState.Minimized;
            await core.ExecuteScriptAsync($"window.app?.setHidden({(hidden ? "true" : "false")})");
        };

        var q = $"server={Uri.EscapeDataString(_opt.Server)}";
        if (_opt.Query.Length > 0) q += "&" + _opt.Query;
        core.Navigate($"https://{Program.AppHost}/index.html?{q}");

        if (_opt.Screenshot is { } shot)
        {
            await Task.Delay(15000);
            await using var fs = File.Create(shot);
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
            Log("screenshot saved " + shot);
        }
    }

    private void Log(string line)
    {
        try { File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
        catch { /* ログ失敗は無視 */ }
    }
}
