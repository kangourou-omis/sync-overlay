using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SyncOverlay;

/// <summary>
/// 検索タブ: YouTube のサイトの検索結果を、そのまま右パネルの検索欄の場所に表示する。
/// サイトには手を加えない。動画ページへ移ったらURLから動画IDを取り、部屋のページへ渡して
/// 「今すぐ/次に/最後に」を選んでもらい、検索結果へ戻す。
/// YouTube 以外へのリンク(広告など)は既定のブラウザで開く。
/// </summary>
internal sealed class SearchView
{
    private readonly Form _form;
    private readonly DesktopClicks _mouse;
    private readonly CoreWebView2Environment _env;
    private readonly Func<string, Task> _runMainScript;
    private WebView2? _view;
    private bool _ready;
    private Rectangle? _want;
    private string? _lastList; // 最後に見ていた一覧(検索結果)のURL

    public SearchView(Form form, CoreWebView2Environment env, Func<string, Task> runMainScript)
    {
        _form = form;
        _mouse = new DesktopClicks(this);
        form.FormClosed += (_, _) => _mouse.Uninstall();
        _env = env;
        _runMainScript = runMainScript;
    }

    /// <summary>今見えている範囲(クライアント座標)。見えていなければ null。</summary>
    public Rectangle? Bounds => _view is { Visible: true } v ? v.Bounds : null;
    public CoreWebView2? Core => _ready ? _view!.CoreWebView2 : null;
    public float Scale => _form.DeviceDpi / 96f;

    public async void Search(string q)
    {
        try
        {
            await EnsureAsync();
            _view!.CoreWebView2.Navigate("https://m.youtube.com/results?search_query=" + Uri.EscapeDataString(q));
            Apply();
        }
        catch (Exception e) { Program.Log("search error: " + e.Message); }
    }

    /// <summary>ページ側から届いた表示範囲(CSSピクセル)。null なら隠す。</summary>
    public void SetRect(double? x, double? y, double? w, double? h)
    {
        _want = x is null ? null : new Rectangle(
            (int)Math.Round(x.Value * Scale), (int)Math.Round(y!.Value * Scale),
            (int)Math.Round(w!.Value * Scale), (int)Math.Round(h!.Value * Scale));
        Apply();
    }

    private void Apply()
    {
        if (_view == null || !_ready) return;
        if (_want is { } r)
        {
            _view.Bounds = r;
            // 表示倍率だけ下げて、狭いパネルでも「サムネイルの下にタイトル」の見やすい並びにする
            // (ブラウザの拡大縮小と同じ。サイトの中身には手を加えない)
            var dipWidth = r.Width / Scale;
            _view.ZoomFactor = Math.Clamp(dipWidth / 560.0, 0.5, 1.0);
            _view.Visible = true;
            _view.BringToFront();
            _mouse.Install();
        }
        else { _view.Visible = false; _mouse.Uninstall(); }
    }

    private async Task EnsureAsync()
    {
        if (_view != null) { while (!_ready) await Task.Delay(50); return; }
        _view = new WebView2 { Visible = false };
        _form.Controls.Add(_view);
        await _view.EnsureCoreWebView2Async(_env);
        var core = _view.CoreWebView2;
        // 検索画面は動画を探す場所。音は常に消す(再生は部屋の公式プレイヤーだけで行う)。
        // 動画を押した瞬間に開く動画ページの音が鳴らないように。サイトの中身には手を加えない(タブのミュートと同じ)
        core.IsMuted = true;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;

        // YouTube のサイトには手を加えない(スクリプトを差し込まない・身元を偽らない)。
        // 動画を押して動画ページへ移ったら、その動画IDを部屋へ渡し、検索結果へ戻す
        core.SourceChanged += (_, _) =>
        {
            var id = VideoIdOf(core.Source);
            if (id == null) { if (IsYouTube(core.Source)) _lastList = core.Source; return; }
            // ここに来るのはパソコンのマウスで押した時など(VRでは押す前に動画かどうか調べて、ここまで来させない)。
            // 動画ページで再生させない: すぐ検索結果を開き直す(「戻る」だとミニプレイヤーで再生が続く)
            Pick(id);
            core.Navigate(_lastList ?? "https://www.youtube.com/");
        };
        core.NavigationStarting += (_, e) =>
        {
            // ログインはさせない(パスワードをこのアプリの中で入力させない。ブラウザも開かない)
            if (IsLogin(e.Uri)) { e.Cancel = true; LoginBlocked(); return; }
            if (IsYouTube(e.Uri)) { Program.Log("search load " + e.Uri); return; }
            e.Cancel = true;
            OpenExternal(e.Uri);
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (IsLogin(e.Uri)) LoginBlocked();
            else if (VideoIdOf(e.Uri) is { } id) Pick(id); else OpenExternal(e.Uri);
        };
        _ready = true;
    }

    /// <summary>表示倍率(VRのポインター位置をページの座標へ直すのに使う)</summary>
    public double Zoom => _view?.ZoomFactor ?? 1.0;

    /// <summary>
    /// VRで押す前に: その位置にあるリンクが動画なら動画IDを返す(ページは読むだけで変えない)。
    /// 動画なら押したことをYouTubeへ送らずに部屋へ渡す → 動画ページを開かない(再生も広告の読み込みも起きない)
    /// </summary>
    public async Task<string?> VideoAtAsync(CoreWebView2 core, double x, double y)
    {
        try
        {
            var js = "(() => { const e = document.elementFromPoint(" + x.ToString(System.Globalization.CultureInfo.InvariantCulture) + ","
                + y.ToString(System.Globalization.CultureInfo.InvariantCulture) + "); const a = e && e.closest && e.closest('a[href]'); return a ? a.href : null; })()";
            var json = await core.ExecuteScriptAsync(js);
            var href = JsonSerializer.Deserialize<string?>(json);
            return href == null ? null : VideoIdOf(href);
        }
        catch { return null; }
    }

    public void PickFromVr(string id) => Pick(id);

    private void Pick(string? id)
    {
        if (id == null || !System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{11}$")) return;
        Program.Log("search pick " + id);
        _ = _runMainScript($"window.app?.searchPick?.({JsonSerializer.Serialize(id)})");
    }

    private static string? VideoIdOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !IsYouTube(url)) return null;
        if (u.AbsolutePath == "/watch")
            return System.Web.HttpUtility.ParseQueryString(u.Query).Get("v");
        var m = System.Text.RegularExpressions.Regex.Match(u.AbsolutePath, "^/shorts/([A-Za-z0-9_-]{11})");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Google / YouTube のログイン(アカウント)のページか</summary>
    private static bool IsLogin(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var h = u.Host.ToLowerInvariant();
        return h == "accounts.google.com" || h.StartsWith("accounts.google.") || h == "accounts.youtube.com"
            || (h.EndsWith("youtube.com") && (u.AbsolutePath.StartsWith("/signin") || u.AbsolutePath.Contains("ServiceLogin")));
    }

    private void LoginBlocked()
    {
        Program.Log("search login blocked");
        _ = _runMainScript("SO.ui?.toast('検索画面では YouTube にログインできません。ログインしなくても、そのまま検索して部屋に追加できます', null, 6000)");
    }

    private static bool IsYouTube(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" &&
        (u.Host == "youtube.com" || u.Host.EndsWith(".youtube.com") || u.Host == "consent.youtube.com");

    private static void OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* 開けなくても続行 */ }
    }

    /// <summary>
    /// パソコンのマウスで検索結果を押した時も、VRと同じく「押す前に動画かどうか調べる」ための仕組み。
    /// 検索画面の上での左クリックだけをいったん止め(移動やホイールはそのまま通す)、
    /// 動画なら部屋へ渡す。動画でなければ同じクリックをページへ送り直す。
    /// アプリのウィンドウが手前にあり、検索画面が見えている間だけ動かす。
    /// </summary>
    private sealed class DesktopClicks
    {
        private const int WH_MOUSE_LL = 14, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;
        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr wParam, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);

        private readonly SearchView _s;
        private readonly HookProc _proc; // 呼ばれている間は消えないように持っておく
        private IntPtr _hook;
        private bool _held;              // 押したのを止めている最中
        private PointF _downAt;
        private Task<string?>? _check;

        public DesktopClicks(SearchView s) { _s = s; _proc = OnMouse; }

        public void Install()
        {
            if (_hook != IntPtr.Zero) return;
            _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
            Program.Log(_hook == IntPtr.Zero ? "search mouse hook failed" : "search mouse hook on");
        }

        public void Uninstall()
        {
            if (_hook == IntPtr.Zero) return;
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero; _held = false;
            Program.Log("search mouse hook off");
        }

        private IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                var msg = (int)wParam;
                if (code >= 0 && (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP))
                {
                    var x = System.Runtime.InteropServices.Marshal.ReadInt32(lParam);
                    var y = System.Runtime.InteropServices.Marshal.ReadInt32(lParam, 4);
                    if (msg == WM_LBUTTONDOWN && Target(new Point(x, y)) is { } p)
                    {
                        _held = true; _downAt = p;
                        _check = _s._view!.CoreWebView2 is { } core ? _s.VideoAtAsync(core, p.X, p.Y) : null;
                        return (IntPtr)1; // ページへは送らない(後で決める)
                    }
                    if (msg == WM_LBUTTONUP && _held)
                    {
                        _held = false;
                        var up = Target(new Point(x, y)) ?? _downAt;
                        var down = _downAt; var check = _check; _check = null;
                        _s._form.BeginInvoke(async () => await Finish(check, down, up));
                        return (IntPtr)1;
                    }
                }
            }
            catch (Exception e) { Program.Log("search mouse error: " + e.Message); }
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        /// <summary>画面上の位置が、手前にあるこのアプリの検索結果の上なら、ページの座標を返す</summary>
        private PointF? Target(Point screen)
        {
            var v = _s._view;
            if (v == null || !v.Visible || GetForegroundWindow() != _s._form.Handle) return null;
            var local = v.PointToClient(screen);
            if (!v.ClientRectangle.Contains(local)) return null;
            var k = _s.Scale * (float)_s.Zoom;
            return new PointF(local.X / k, local.Y / k);
        }

        private async Task Finish(Task<string?>? check, PointF down, PointF up)
        {
            var id = check == null ? null : await check;
            if (id != null) { Program.Log("search desk-pick " + id); _s.PickFromVr(id); return; }
            if (_s._view?.CoreWebView2 is not { } core) return;
            _s._view.Focus(); // 押した欄に文字を打てるように
            foreach (var (type, p) in new[] { ("mousePressed", down), ("mouseReleased", up) })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new
                {
                    type, x = p.X, y = p.Y, button = "left", buttons = type == "mousePressed" ? 1 : 0, clickCount = 1,
                }));
        }
    }
}
