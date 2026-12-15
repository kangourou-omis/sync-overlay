// PoC 01: WebView2 の中で YouTube IFrame Player API が再生できるか(エラー153を回避できるか)を確かめる。
//
// やっていること:
//  - 埋め込みページを file:// ではなく https の仮想ホストから配信する(SetVirtualHostNameToFolderMapping)。
//  - 仮想ホスト名にアプリ識別子を使う。YouTube の RMF は、デスクトップアプリでは
//    Referer の「ドメイン部分にアプリID」を入れるよう求めている。
//  - ページのイベント(状態変化・エラー)を C# 側に postMessage で送り、ウィンドウのタイトルとログファイルに出す。
//
// 使い方: dotnet run -- [videoId]   (省略時は既定の動画)
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Poc01;

internal static class Program
{
    // 仮のアプリ識別子。正式名が決まったら置き換える(「YouTube」「VRChat」は含めない)。
    internal const string AppHost = "io.github.syncoverlay.app";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var videoId = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "M7lc1UVf-VE"; // YouTube公式のIFrame APIサンプル動画
        Application.Run(new PlayerForm(videoId));
    }
}

internal sealed class PlayerForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly string _videoId;
    private readonly string _logPath = Path.Combine(AppContext.BaseDirectory, "poc01.log");

    public PlayerForm(string videoId)
    {
        _videoId = videoId;
        Text = "PoC01 - 起動中";
        ClientSize = new Size(1280, 760);
        Controls.Add(_web);
        Load += async (_, _) => await InitAsync();
    }

    private async Task InitAsync()
    {
        File.WriteAllText(_logPath, "");
        var env = await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(AppContext.BaseDirectory, "webview-data"));
        await _web.EnsureCoreWebView2Async(env);
        var core = _web.CoreWebView2;

        Log($"WebView2 runtime: {env.BrowserVersionString}");

        core.SetVirtualHostNameToFolderMapping(
            Program.AppHost,
            Path.Combine(AppContext.BaseDirectory, "web"),
            CoreWebView2HostResourceAccessKind.Allow);

        core.WebMessageReceived += (_, e) =>
        {
            var msg = e.TryGetWebMessageAsString();
            Log(msg);
            BeginInvoke(() => Text = $"PoC01 - {msg}");
        };

        var auto = Environment.GetCommandLineArgs().Contains("--auto") ? "&auto=1" : "";
        core.Navigate($"https://{Program.AppHost}/player.html?v={Uri.EscapeDataString(_videoId)}{auto}");
    }

    private void Log(string line)
    {
        var stamped = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        File.AppendAllText(_logPath, stamped + Environment.NewLine);
        Console.WriteLine(stamped);
    }
}
