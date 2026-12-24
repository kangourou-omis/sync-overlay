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

    // 本番の配信元(同期サーバーと画面を配る Cloudflare Worker)。空のうちは開発用(ローカルの wrangler dev)に繋ぐ。
    internal const string ProdBase = "https://sync-overlay-server.syncoverlay.workers.dev";

    // 保存先はユーザーごとの領域(exeの場所は書き込めないことがある: Program Files など)
    internal static readonly string DataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncOverlay");
    internal static string LogPath = Path.Combine(DataRoot, "logs", "app.log");
    private static readonly object LogLock = new();

    internal static void Log(string line)
    {
        try { lock (LogLock) File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
        catch { /* ログ失敗は無視 */ }
    }

    internal static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew(); // 起動からの時間(起動の遅さを調べる用)

    /// <summary>SteamVR の自動起動で立ち上がった(SteamVR を終了したら一緒に閉じる)</summary>
    internal static bool LaunchedBySteamVr;

    /// <summary>配布版: DLL は exe の隣の lib\ にある(一時フォルダへ展開しないため)。そこから読むようにする</summary>
    internal static string? LibDir;

    /// <summary>二重起動防止の目印を手放す(UIスレッドから呼ぶ)</summary>
    internal static Action? ReleaseSingleInstance;

    private static void UseLibFolder()
    {
        var lib = Path.Combine(AppContext.BaseDirectory, "lib");
        if (!Directory.Exists(lib)) return; // 開発時は exe と同じ場所にある
        LibDir = lib; // WebView2Loader の場所は、画面を作る直前(UIスレッド)で指定する
        var openvr = Path.Combine(lib, "openvr_api.dll");
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Program).Assembly, (name, _, _) =>
            name == "openvr_api" && File.Exists(openvr) ? System.Runtime.InteropServices.NativeLibrary.Load(openvr) : IntPtr.Zero);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        UseLibFolder();
        ApplicationConfiguration.Initialize();
        var opt = new Options(args);
        LaunchedBySteamVr = opt.SteamVr;
        // アプリ内の更新で起動し直したとき: 前の版が閉じるのを待ってから始める(同じプロファイルは1つしか動かせないため)
        if (opt.WaitPid is { } wp)
            try { using var prev = System.Diagnostics.Process.GetProcessById(wp); prev.WaitForExit(15000); } catch { /* もう終わっている */ }
        Updater.CleanupOld();

        // 同じプロファイルで2つ目を起動したら、1つ目を手前に出して終わる
        // (SteamVR の自動起動と手動の起動が重なったときなど。2つ動くと保存データを取り合ってしまう)
        var name = "SyncOverlay-" + new string(opt.Profile.Where(char.IsLetterOrDigit).ToArray());
        using var single = new Mutex(true, @"Local\" + name, out var first);
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + name + "-show");
        if (!first) { wake.Set(); return; }
        // アプリ内の更新で新しい版を起動する直前に呼ぶ: 新しい版が「2つ目」と判断して終わらないように目印を手放す
        ReleaseSingleInstance = () => { try { single.ReleaseMutex(); } catch { /* 手放し済み */ } single.Dispose(); }; // 閉じないと目印が残り、新しい版が「2つ目」と判断してしまう

        var form = new MainForm(opt);
        var waiter = new Thread(() =>
        {
            while (true)
            {
                wake.WaitOne();
                try { form.BeginInvoke(() => { if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal; form.Activate(); }); }
                catch { return; } // 終了済み
            }
        }) { IsBackground = true };
        waiter.Start();
        Application.Run(form);
    }
}

internal sealed class Options
{
    // 同期サーバー。未指定なら、本番(ProdBase)か、--dev 1 なら開発用のローカルサーバー
    public string Server { get; }
    public string Profile { get; } = "default";
    public string Query { get; } = "";
    public string? Screenshot { get; } // 確認用: 起動15秒後に画面をPNGで保存する
    public string? VrShot { get; }
    public string? ChipShot { get; }
    public string Page { get; } = "index.html"; // 調査用: 別のページを開く
    // 画面の配信元。未指定なら本番(ProdBase)。--dev 1 ならアプリ内の仮想ドメイン(null)
    // 例: --web http://127.0.0.1:8787(ローカル開発サーバーから配信)
    public string? Web { get; }
    public bool Dev { get; }          // 開発用: ローカルの同期サーバーと、アプリ内の画面を使う
    public string? ClickAt { get; }   // 調査用: "x,y,待ちミリ秒"
    public bool MuteAll { get; }          // 確認用: このアプリの音をすべて消す(自動テストで音を出さない)
    public string? SearchClickAt { get; } // 確認用: 検索画面の中を "x,y,待ちミリ秒" でクリック
    public bool SteamVr { get; }     // SteamVR の自動起動で立ち上がった
    public bool NoVr { get; }        // VR表示を使わない(1台で2つ起動して試すとき、片方だけVRに出す)
    public bool AdLog { get; }                 // 調査用: 広告に関係する通信を記録する
    public bool NoTrackingPrevention { get; }  // 調査用: WebView2 の追跡防止を切る
    public string? FakeVersion { get; }        // 確認用: 古い版のふりをして新しい版のお知らせを出す
    public int? WaitPid { get; }               // アプリ内の更新で起動し直したとき、前の版のプロセス番号

    public Options(string[] args)
    {
        string? server = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--server": server = args[++i]; break;
                case "--dev": Dev = args[++i] == "1"; break;
                case "--profile": Profile = args[++i]; break;
                case "--query": Query = args[++i]; break;
                case "--page": Page = args[++i]; break;
                case "--web": Web = args[++i]; break;
                case "--novr": NoVr = args[++i] == "1"; break;
                case "--steamvr": SteamVr = args[++i] == "1"; break;
                case "--waitpid": WaitPid = int.TryParse(args[++i], out var wp) ? wp : null; break;
#if DEBUG
                // 開発・確認用(配布版には入れない): 画面の保存は YouTube の映像を含みうるため
                case "--clickat": ClickAt = args[++i]; break;
                case "--searchclick": SearchClickAt = args[++i]; break;
                case "--muteall": MuteAll = args[++i] == "1"; break;
                case "--adlog": AdLog = args[++i] == "1"; break;
                case "--tracking": NoTrackingPrevention = args[++i] == "off"; break;
                case "--screenshot": Screenshot = args[++i]; break;
                case "--vrshot": VrShot = args[++i]; break;
                case "--chipshot": ChipShot = args[++i]; break;
                case "--fakeversion": FakeVersion = args[++i]; break;
                case "--kbtest": VrKeyboard.SelfTest(args[++i]); Environment.Exit(0); break;
#endif
            }
        }
        if (Program.ProdBase.Length == 0) Dev = true; // 本番がまだ無い
        if (!Dev) Web ??= Program.ProdBase;
        Server = server ?? (Dev ? "ws://127.0.0.1:8787" : "wss://" + new Uri(Program.ProdBase).Authority);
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
        Program.LogPath = Path.Combine(Program.DataRoot, "logs", $"app-{opt.Profile}.log");
        Text = opt.Profile == "default" ? "Sync Overlay" : $"Sync Overlay - {opt.Profile}";
        ClientSize = new Size(1280, 800);
        // 読み込み中も白くせず、アプリの背景色(紺)で待つ
        BackColor = Color.FromArgb(0x14, 0x17, 0x33);
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);
        Load += async (_, _) =>
        {
            try { await InitAsync(); }
            catch (WebView2RuntimeNotFoundException e)
            {
                // Windows 10 などで WebView2 ランタイムが入っていない
                Log("FATAL no WebView2 " + e.Message);
                var r = MessageBox.Show(
                    "このアプリに必要な「Microsoft Edge WebView2 ランタイム」が見つかりませんでした。\n\n" +
                    "「OK」を押すと Microsoft の配布ページを開きます。「エバーグリーン ブートストラップ」を入れてから、もう一度起動してください。",
                    "Sync Overlay", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                if (r == DialogResult.OK)
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true }); } catch { }
                Close();
            }
            catch (Exception e) { Log("FATAL " + e); MessageBox.Show(e.Message, "起動エラー"); Close(); }
        };
    }

    private async Task InitAsync()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(Program.LogPath)!); File.WriteAllText(Program.LogPath, ""); }
        catch { /* ログが書けなくても動かす */ }
        var dataDir = Path.Combine(Program.DataRoot, "webview-" + _opt.Profile);

        // 同期のため、ホストの操作に合わせて視聴者側でも再生を始められるようにする。
        // (視聴者は自分で部屋に参加している=同意している。プレイヤーは画面に表示されている時だけ再生する)
        if (Program.LibDir is { } lib && File.Exists(Path.Combine(lib, "WebView2Loader.dll"))) CoreWebView2Environment.SetLoaderDllFolderPath(lib);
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
        core.NavigationCompleted += (_, e) =>
        {
            Log($"T loaded {Program.Clock.ElapsedMilliseconds}ms ok={e.IsSuccess} {e.WebErrorStatus}");
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && _startUrl != null)
            {
                ShowOffline();
                return;
            }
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
        // 手元の画面ファイルは開発時(dev モード)だけ。配布版には入っていない(本番から読む)
        var webDir = Path.Combine(AppContext.BaseDirectory, "web");
        if (Directory.Exists(webDir))
            core.SetVirtualHostNameToFolderMapping(Program.AppHost, webDir, CoreWebView2HostResourceAccessKind.Allow);

        // VR表示(SteamVR が動いている時だけ。SteamVR を勝手に起動することはしない)
        if (_opt.MuteAll) core.IsMuted = true;
        var search = new SearchView(this, env, script => core.ExecuteScriptAsync(script));
        _vr = new VrManager(this, _opt.Profile, core, search, _opt.NoVr);
        if (_opt.ChipShot is { } chip) _vr.SaveChipPng(chip);
        var updater = new Updater(script => core.ExecuteScriptAsync(script), () => BeginInvoke(Close), _opt.FakeVersion);

        // 画面の配信元(公開版は実在するドメイン。未指定ならアプリ内の仮想ドメイン)
        var webBase = _opt.Web?.TrimEnd('/') ?? $"https://{Program.AppHost}";
        var webOrigin = new Uri(webBase).GetLeftPart(UriPartial.Authority);

        core.WebMessageReceived += (_, e) =>
        {
            // 自分たちの画面以外(万一ほかのサイトへ移動した場合など)からの知らせは受け付けない
            if (!e.Source.StartsWith(webOrigin + "/", StringComparison.OrdinalIgnoreCase)) return;
            var m = e.TryGetWebMessageAsString();
            if (m.StartsWith("{\"cmd\":\"vr\"")) _vr.OnPageMessage(m);
            else if (m.StartsWith("{\"cmd\":\"app\"")) updater.OnPageMessage(m);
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
            if (e.Uri.StartsWith("data:")) return; // つながらないときのお知らせ画面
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
        _startUrl = $"{webBase}/{page}?{q}";
        core.Navigate(_startUrl);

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

        foreach (var sca in (_opt.SearchClickAt ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var a = sca.Split(',').Select(double.Parse).ToArray();
            _ = Task.Delay((int)a[2]).ContinueWith(async _ =>
            {
                if (search.Core is not { } sc) { Log("searchclick: no search view"); return; }
                // VRと同じ: 押す前に動画かどうか調べ、動画ならページへは送らない
                if (await search.VideoAtAsync(sc, a[0], a[1]) is { } vid) { Log("search vr-pick " + vid); search.PickFromVr(vid); return; }
                foreach (var t in new[] { "mousePressed", "mouseReleased" })
                    await sc.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        $"{{\"type\":\"{t}\",\"x\":{a[0]},\"y\":{a[1]},\"button\":\"left\",\"buttons\":1,\"clickCount\":1}}");
                Log("search clicked " + sca);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        if (_opt.VrShot is { } vshot) _ = _vr.SaveShotAsync(vshot, 12000);

        if (_opt.Screenshot is { } shot)
        {
            await Task.Delay(15000);
            await using var fs = File.Create(shot);
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
            Log("screenshot saved " + shot);
            if (search.Core is { } sc2)
            {
                await using var fs2 = File.Create(Path.ChangeExtension(shot, ".search.png"));
                await sc2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs2);
            }
        }
    }

    private string? _startUrl;
    private bool _retrying;

    /// <summary>画面を読み込めなかった(ネットにつながっていない等): お知らせを出し、10秒ごとに読み込み直す</summary>
    private async void ShowOffline()
    {
        if (_retrying) return;
        _retrying = true;
        const string html = "<!DOCTYPE html><meta charset='utf-8'><body style='margin:0;height:100vh;display:grid;place-items:center;" +
            "background:#141733;color:#EEF0FF;font-family:\"Yu Gothic UI\",sans-serif;text-align:center'>" +
            "<div><div style='font-size:22px;font-weight:bold'>サーバーにつながりません</div>" +
            "<div style='margin-top:10px;color:#A9AED6'>インターネットの接続を確かめてください。10秒ごとに自動でつなぎ直します。</div></div>";
        _web.CoreWebView2.Navigate("data:text/html;charset=utf-8," + Uri.EscapeDataString(html));
        await Task.Delay(10000);
        _retrying = false;
        _web.CoreWebView2.Navigate(_startUrl!);
    }

    private static void Log(string line) => Program.Log(line);
}
