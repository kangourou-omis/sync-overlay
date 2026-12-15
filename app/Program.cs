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

    internal static string LogPath = Path.Combine(AppContext.BaseDirectory, "app.log");
    private static readonly object LogLock = new();

    internal static void Log(string line)
    {
        try { lock (LogLock) File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
        catch { /* ログ失敗は無視 */ }
    }

    internal static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew(); // 起動からの時間(起動の遅さを調べる用)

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
    public string? VrShot { get; }
    public string? ChipShot { get; }
    public string Page { get; } = "index.html"; // 調査用: 別のページを開く
    // 画面の配信元。公開版では実在するドメイン(同期サーバーと同じ Worker)を既定にする予定。
    // 例: --web http://127.0.0.1:8787(ローカル開発サーバーから配信)
    public string? Web { get; }
    public string? ClickAt { get; }   // 調査用: "x,y,待ちミリ秒"
    public bool NoVr { get; }        // VR表示を使わない(1台で2つ起動して試すとき、片方だけVRに出す)
    public bool AdLog { get; }                 // 調査用: 広告に関係する通信を記録する
    public bool NoTrackingPrevention { get; }  // 調査用: WebView2 の追跡防止を切る   // 確認用: 手首のチップの絵をPNGで保存する     // 確認用: VRへ送る範囲(切り抜き後)を起動12秒後にPNGで保存する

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
                case "--vrshot": VrShot = args[++i]; break;
                case "--chipshot": ChipShot = args[++i]; break;
                case "--kbtest": VrKeyboard.SelfTest(args[++i]); Environment.Exit(0); break;
                case "--page": Page = args[++i]; break;
                case "--web": Web = args[++i]; break;
                case "--clickat": ClickAt = args[++i]; break;
                case "--novr": NoVr = args[++i] == "1"; break;
                case "--adlog": AdLog = args[++i] == "1"; break;
                case "--tracking": NoTrackingPrevention = args[++i] == "off"; break;
            }
        }
    }
}

internal sealed class MainForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly Options _opt;
    private VrManager? _vr;

    public MainForm(Options opt)
    {
        _opt = opt;
        Program.LogPath = Path.Combine(AppContext.BaseDirectory, $"app-{opt.Profile}.log");
        Text = $"Sync Overlay (仮) - {opt.Profile}";
        ClientSize = new Size(1280, 800);
        // 読み込み中も白くせず、アプリの背景色(紺)で待つ
        BackColor = Color.FromArgb(0x14, 0x17, 0x33);
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);
        Load += async (_, _) =>
        {
            try { await InitAsync(); }
            catch (Exception e) { Log("FATAL " + e); MessageBox.Show(e.Message, "起動エラー"); Close(); }
        };
    }

    private async Task InitAsync()
    {
        File.WriteAllText(Program.LogPath, "");
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SyncOverlay", "webview-" + _opt.Profile);

        // 同期のため、ホストの操作に合わせて視聴者側でも再生を始められるようにする。
        // (視聴者は自分で部屋に参加している=同意している。プレイヤーは画面に表示されている時だけ再生する)
        var env = await CoreWebView2Environment.CreateAsync(
            userDataFolder: dataDir,
            options: new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required")
            {
                EnableTrackingPrevention = !_opt.NoTrackingPrevention,
            });
        Log($"T env {Program.Clock.ElapsedMilliseconds}ms");
        await _web.EnsureCoreWebView2Async(env);
        Log($"T core {Program.Clock.ElapsedMilliseconds}ms");
        var core = _web.CoreWebView2;
        core.DOMContentLoaded += (_, _) => Log($"T dom {Program.Clock.ElapsedMilliseconds}ms");
        core.NavigationCompleted += (_, _) =>
        {
            Log($"T loaded {Program.Clock.ElapsedMilliseconds}ms");
            _vr?.OnPageLoaded();
        };
        core.Settings.AreDevToolsEnabled = true;
        // 調査用: 広告に関係する通信を記録する(アドレスの場所だけ。中身や個人に関わる値は残さない)
        if (_opt.AdLog)
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var u)) return;
                var p = u.AbsolutePath;
                if (u.Host.Contains("doubleclick") || u.Host.Contains("googlesyndication") || u.Host.Contains("googleadservices")
                    || p.Contains("/pagead/") || p.Contains("/api/stats/ads") || p.Contains("/ptracking") || p.Contains("ad_break"))
                    Log($"ADREQ {u.Host}{p}");
            };
        }
        core.SetVirtualHostNameToFolderMapping(Program.AppHost,
            Path.Combine(AppContext.BaseDirectory, "web"), CoreWebView2HostResourceAccessKind.Allow);

        // VR表示(SteamVR が動いている時だけ。SteamVR を勝手に起動することはしない)
        var search = new SearchView(this, env, script => core.ExecuteScriptAsync(script));
        _vr = new VrManager(this, _opt.Profile, core, search, _opt.NoVr);
        if (_opt.ChipShot is { } chip) _vr.SaveChipPng(chip);

        // 画面の配信元(公開版は実在するドメイン。未指定ならアプリ内の仮想ドメイン)
        var webBase = _opt.Web?.TrimEnd('/') ?? $"https://{Program.AppHost}";
        var webOrigin = new Uri(webBase).GetLeftPart(UriPartial.Authority);

        core.WebMessageReceived += (_, e) =>
        {
            // 自分たちの画面以外(万一ほかのサイトへ移動した場合など)からの知らせは受け付けない
            if (!e.Source.StartsWith(webOrigin + "/", StringComparison.OrdinalIgnoreCase)) return;
            var m = e.TryGetWebMessageAsString();
            if (m.StartsWith("{\"cmd\":\"vr\"")) _vr.OnPageMessage(m);
            else Log(m);
        };

        // ウィンドウを最小化したら一時停止する(YouTube規約: 見えていないプレイヤーで再生しない)
        // (VRで画面を閉じているときも同じ。どちらも VrManager がまとめてページへ伝える)
        Resize += (_, _) => _vr.SetWindowHidden(WindowState == FormWindowState.Minimized);
        FormClosed += (_, _) => _vr.Dispose();

        var q = $"server={Uri.EscapeDataString(_opt.Server)}";
        if (_opt.Query.Length > 0) q += "&" + _opt.Query;
        // 画面の外(YouTube の動画ページなど)へ移動してしまったら、既定のブラウザで開いて画面はそのまま
        core.NavigationStarting += (_, e) =>
        {
            if (e.Uri.StartsWith(webOrigin + "/", StringComparison.OrdinalIgnoreCase)) return;
            e.Cancel = true;
            if (e.Uri.StartsWith("https://") || e.Uri.StartsWith("http://"))
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri) { UseShellExecute = true }); } catch { }
        };
        // プレイヤーの YouTube ロゴなどから開く新しいウィンドウも、既定のブラウザで開く
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (e.Uri.StartsWith("https://"))
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri) { UseShellExecute = true }); } catch { }
        };
        var page = _opt.Page == "index.html" && _opt.Web != null ? "" : _opt.Page;
        Log($"T navigate {Program.Clock.ElapsedMilliseconds}ms");
        core.Navigate($"{webBase}/{page}?{q}");

        if (_opt.ClickAt is { } ca)
        {
            // 調査用: 指定時間後に指定位置をクリックする(本物のクリックとして扱われる)
            var a = ca.Split(',').Select(double.Parse).ToArray();
            _ = Task.Delay((int)a[2]).ContinueWith(async _ =>
            {
                foreach (var t in new[] { "mousePressed", "mouseReleased" })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        $"{{\"type\":\"{t}\",\"x\":{a[0]},\"y\":{a[1]},\"button\":\"left\",\"buttons\":1,\"clickCount\":1}}");
                Log("clicked " + ca);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        if (_opt.VrShot is { } vshot) _ = _vr.SaveShotAsync(vshot, 12000);

        if (_opt.Screenshot is { } shot)
        {
            await Task.Delay(15000);
            await using var fs = File.Create(shot);
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
            Log("screenshot saved " + shot);
        }
    }

    private static void Log(string line) => Program.Log(line);
}
