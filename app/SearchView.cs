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
    private readonly CoreWebView2Environment _env;
    private readonly Func<string, Task> _runMainScript;
    private WebView2? _view;
    private bool _ready;
    private Rectangle? _want;
    private string? _lastList; // 最後に見ていた一覧(検索結果)のURL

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
            // 表示倍率だけ下げて、狭いパネルでも「サムネイルの下にタイトル」の見やすい並びにする
            // (ブラウザの拡大縮小と同じ。サイトの中身には手を加えない)
            var dipWidth = r.Width / Scale;
            _view.ZoomFactor = Math.Clamp(dipWidth / 560.0, 0.5, 1.0);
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
            Pick(id);
            _ = BackToListAsync(core);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (IsYouTube(e.Uri)) { Program.Log("search load " + e.Uri); return; }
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

    /// <summary>
    /// 動画ページに留まらない(2つ目のプレイヤーで再生しない)。
    /// 「戻る」で検索結果へ戻す(読み込み直さないので、すぐ次の動画を押せる)。戻れなかった時だけ開き直す。
    /// </summary>
    private async Task BackToListAsync(CoreWebView2 core)
    {
        // YouTube が動画ページへの切り替えを終えてから戻る(早すぎると表示が動画ページのまま固まる。0.08秒では失敗、0.7秒で安定)
        await Task.Delay(700);
        if (VideoIdOf(core.Source) == null) return;
        if (core.CanGoBack) core.GoBack();
        await Task.Delay(1500);
        Program.Log("search after back: " + core.Source);
        if (VideoIdOf(core.Source) == null) return;
        Program.Log("search back failed, reload list");
        core.Navigate(_lastList ?? "https://www.youtube.com/");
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
