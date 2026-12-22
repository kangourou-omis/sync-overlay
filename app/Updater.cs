using System.Net.Http.Headers;
using System.Text.Json;

namespace SyncOverlay;

/// <summary>
/// 新しい版のお知らせ。起動時に GitHub のリリース情報(最新版の番号)を1回だけ確認し、
/// 新しい版があれば画面に知らせる。ダウンロードや入れ替えはしない(リリースページを開くだけ)。
/// 送るのは通信に必要な情報とアプリの版(User-Agent)だけ。設定でオフにできる。
/// </summary>
internal sealed class Updater
{
    public const string Repo = "kangourou-omis/sync-overlay";
    private const string ReleasesPage = "https://github.com/" + Repo + "/releases/";

    private readonly Func<string, Task> _run;
    private readonly Version _current;
    private Task<(Version ver, string url)?>? _check;

    public Updater(Func<string, Task> run, string? fakeVersion)
    {
        _run = run;
        _current = fakeVersion != null && Version.TryParse(fakeVersion, out var f) ? f
            : typeof(Program).Assembly.GetName().Version ?? new Version(0, 0);
    }

    private string CurrentText => $"{_current.Major}.{_current.Minor}.{Math.Max(0, _current.Build)}";

    public void OnPageMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            switch (r.GetProperty("op").GetString())
            {
                case "getUpdate":
                    _ = SendAsync();
                    break;
                case "updateCheck": // 設定の「起動時に新しい版を確認する」
                    var on = r.GetProperty("on").GetBoolean();
                    AppSettings.Update(s => s.UpdateCheck = on);
                    _ = SendAsync();
                    break;
            }
        }
        catch (Exception e) { Program.Log("updater message error: " + e.Message); }
    }

    private async Task SendAsync()
    {
        var check = AppSettings.Load().UpdateCheck;
        (Version ver, string url)? found = null;
        if (check)
        {
            _check ??= FetchAsync(); // 起動中に問い合わせるのは1回だけ
            found = await _check;
        }
        var payload = JsonSerializer.Serialize(new
        {
            check,
            current = CurrentText,
            version = found is { } a && a.ver > _current ? $"{a.ver.Major}.{a.ver.Minor}.{Math.Max(0, a.ver.Build)}" : null,
            url = found is { } b && b.ver > _current ? b.url : null,
        });
        await _run($"window.app?.update?.({payload})");
    }

    private async Task<(Version, string)?> FetchAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SyncOverlay", CurrentText));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            // /releases/latest は下書き・プレリリースを除いた最新の正式版
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            var url = doc.RootElement.GetProperty("html_url").GetString() ?? "";
            var plain = tag.TrimStart('v', 'V').Split('-', '+')[0];
            if (!Version.TryParse(plain, out var ver)) return null;
            // 開くのはこのリポジトリのリリースページだけ
            if (!url.StartsWith(ReleasesPage, StringComparison.Ordinal)) url = ReleasesPage + "latest";
            Program.Log($"update check: latest={ver} current={CurrentText}");
            return (ver, url);
        }
        catch (Exception e)
        {
            Program.Log("update check failed: " + e.Message); // つながらなくても何も表示しない
            return null;
        }
    }
}
