using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SyncOverlay;

/// <summary>
/// 検索タブ: YouTube のサイト(スマホ向け表示)の検索結果を、右パネルの検索欄の場所に重ねて表示する。
/// 動画を押すと、その場で再生はせず、動画IDを部屋のページへ渡して「今すぐ/次に/最後に」を選んでもらう。
/// YouTube 以外へのリンク(広告など)は既定のブラウザで開く。
/// </summary>
internal sealed class SearchView
{
    private const string MobileUA =
        "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36";

    // 動画へのリンクを押したら、移動せずにアプリへ知らせる。結果一覧の小さな自動再生は消音にする。
    private const string PageScript = """
        (() => {
          const idOf = (href) => {
            try {
              const u = new URL(href, location.href);
              if (u.pathname === '/watch') return u.searchParams.get('v');
              const m = u.pathname.match(/^\/shorts\/([\w-]{11})/);
              return m ? m[1] : null;
            } catch { return null; }
          };
          const stop = (e) => {
            const a = e.target.closest && e.target.closest('a[href]');
            if (!a) return;
            const id = idOf(a.getAttribute('href'));
            if (!id) return;
            e.preventDefault(); e.stopImmediatePropagation();
            if (e.type === 'click') window.chrome.webview.postMessage(JSON.stringify({ pick: id }));
          };
          for (const t of ['click', 'touchend', 'mouseup']) document.addEventListener(t, stop, true);
          document.addEventListener('play', (e) => { try { e.target.muted = true; } catch {} }, true);
        })();
        """;

    private readonly Form _form;
    private readonly CoreWebView2Environment _env;
    private readonly Func<string, Task> _runMainScript;
    private WebView2? _view;
    private bool _ready;
    private Rectangle? _want;

    public SearchView(Form form, CoreWebView2Environment env, Func<string, Task> runMainScript)
    {
        _form = form;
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
            _view.Visible = true;
            _view.BringToFront();
        }
        else _view.Visible = false;
    }

    private async Task EnsureAsync()
    {
        if (_view != null) { while (!_ready) await Task.Delay(50); return; }
        _view = new WebView2 { Visible = false };
        _form.Controls.Add(_view);
        await _view.EnsureCoreWebView2Async(_env);
        var core = _view.CoreWebView2;
        core.Settings.UserAgent = MobileUA;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(PageScript);

        core.WebMessageReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
                if (doc.RootElement.TryGetProperty("pick", out var id)) Pick(id.GetString());
            }
            catch { /* 想定外の知らせは無視 */ }
        };
        // 念のため: ページ内の移動で動画ページへ行ってしまったら、戻して動画IDだけ渡す
        core.SourceChanged += (_, _) =>
        {
            var id = VideoIdOf(core.Source);
            if (id == null) return;
            Pick(id);
            if (core.CanGoBack) core.GoBack();
        };
        core.NavigationStarting += (_, e) =>
        {
            if (IsYouTube(e.Uri)) return;
            e.Cancel = true;
            OpenExternal(e.Uri);
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (VideoIdOf(e.Uri) is { } id) Pick(id); else OpenExternal(e.Uri);
        };
        _ready = true;
    }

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

    private static bool IsYouTube(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" &&
        (u.Host == "youtube.com" || u.Host.EndsWith(".youtube.com") || u.Host == "consent.youtube.com");

    private static void OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* 開けなくても続行 */ }
    }
}
