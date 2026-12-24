using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace SyncOverlay;

/// <summary>
/// 新しい版のお知らせと、アプリ内での更新。
/// - 起動時に GitHub のリリース情報(最新版の番号)を1回だけ確認し、新しい版があれば画面に知らせる。
///   送るのは通信に必要な情報とアプリの版(User-Agent)だけ。設定でオフにできる。
/// - 画面の「更新する」が押されたときだけ、リリースの zip をダウンロードし、GitHub が公開している
///   SHA-256 と照らし合わせてから入れ替えて、起動し直す。
///   入れ替えは別のプログラムを使わず、動いている exe・DLL の名前を *.old に変えてから新しいものを置く
///   (Windows は使用中のファイルでも名前は変えられる)。*.old は次の起動時に消す。
/// </summary>
internal sealed class Updater
{
    public const string Repo = "kangourou-omis/sync-overlay";
    private const string ReleasesPage = "https://github.com/" + Repo + "/releases/";
    private const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";

    private sealed record Release(Version Ver, string Page, string? ZipUrl, string? Sha256);

    private readonly Func<string, Task> _run;
    private readonly Action _exit;
    private readonly Version _current;
    private Task<Release?>? _check;
    private bool _installing;

    public Updater(Func<string, Task> run, Action exit, string? fakeVersion)
    {
        _run = run;
        _exit = exit;
        _current = fakeVersion != null && Version.TryParse(fakeVersion, out var f) ? f
            : typeof(Program).Assembly.GetName().Version ?? new Version(0, 0);
    }

    private static string Text(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    private string CurrentText => Text(_current);
    private static string AppDir => AppContext.BaseDirectory;
    private static string WorkDir => Path.Combine(Program.DataRoot, "update");

    /// <summary>アプリ内で入れ替えられるか(配布版のフォルダ構成で、書き込める場所にあるとき)</summary>
    private static bool CanInstall()
    {
        if (Program.LibDir == null) return false; // 開発中(bin フォルダ)は入れ替えない
        try
        {
            var probe = Path.Combine(AppDir, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; } // Program Files など書き込めない場所
    }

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
                case "install": // お知らせの「更新する」
                    _ = InstallAsync();
                    break;
            }
        }
        catch (Exception e) { Program.Log("updater message error: " + e.Message); }
    }

    private async Task SendAsync()
    {
        var check = AppSettings.Load().UpdateCheck;
        Release? found = null;
        if (check)
        {
            _check ??= FetchAsync(); // 起動中に問い合わせるのは1回だけ
            found = await _check;
        }
        var newer = found != null && found.Ver > _current ? found : null;
        var payload = JsonSerializer.Serialize(new
        {
            check,
            current = CurrentText,
            version = newer != null ? Text(newer.Ver) : null,
            url = newer?.Page,
            canInstall = newer?.ZipUrl != null && newer.Sha256 != null && CanInstall(),
        });
        await _run($"window.app?.update?.({payload})");
    }

    private HttpClient NewHttp(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SyncOverlay", CurrentText));
        return http;
    }

    private async Task<Release?> FetchAsync()
    {
        try
        {
            using var http = NewHttp(TimeSpan.FromSeconds(10));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            // /releases/latest は下書き・プレリリースを除いた最新の正式版
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            var page = root.GetProperty("html_url").GetString() ?? "";
            var plain = tag.TrimStart('v', 'V').Split('-', '+')[0];
            if (!Version.TryParse(plain, out var ver)) return null;
            // 開くのはこのリポジトリのリリースページだけ
            if (!page.StartsWith(ReleasesPage, StringComparison.Ordinal)) page = ReleasesPage + "latest";
            // 配布用 zip と、GitHub が計算した SHA-256(どちらもこのリポジトリのものだけ使う)
            string? zip = null, sha = null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.StartsWith("SyncOverlay-", StringComparison.Ordinal) || !name.EndsWith("-win-x64.zip", StringComparison.Ordinal)) continue;
                var u = a.GetProperty("browser_download_url").GetString() ?? "";
                if (!u.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;
                var d = a.TryGetProperty("digest", out var dg) ? dg.GetString() : null;
                if (d == null || !d.StartsWith("sha256:", StringComparison.Ordinal)) continue;
                zip = u; sha = d["sha256:".Length..].ToLowerInvariant();
                break;
            }
            Program.Log($"update check: latest={ver} current={CurrentText} zip={(zip != null ? "yes" : "no")}");
            return new Release(ver, page, zip, sha);
        }
        catch (Exception e)
        {
            Program.Log("update check failed: " + e.Message); // つながらなくても何も表示しない
            return null;
        }
    }

    // ---- 更新(ダウンロード → 確認 → 入れ替え → 起動し直す) ----

    private Task Progress(string stage, int pct = 0, string? message = null) =>
        _run($"window.app?.updateProgress?.({JsonSerializer.Serialize(new { stage, pct, message })})");

    private async Task InstallAsync()
    {
        if (_installing) return;
        _installing = true;
        try
        {
            var rel = _check != null ? await _check : null;
            if (rel?.ZipUrl == null || rel.Sha256 == null || rel.Ver <= _current || !CanInstall())
                throw new UpdateError("この環境ではアプリの中から更新できません。ダウンロードページから入れ替えてください");

            if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true);
            Directory.CreateDirectory(WorkDir);
            var zipPath = Path.Combine(WorkDir, "update.zip");

            // 1. ダウンロード(進み具合を画面へ)
            await Progress("download", 0);
            using (var http = NewHttp(TimeSpan.FromMinutes(10)))
            using (var res = await http.GetAsync(rel.ZipUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? 0;
                await using var src = await res.Content.ReadAsStreamAsync();
                await using var dst = File.Create(zipPath);
                var buf = new byte[81920];
                long done = 0; var lastPct = -1; int n;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    done += n;
                    var pct = total > 0 ? (int)(done * 100 / total) : 0;
                    if (pct != lastPct && pct % 5 == 0) { lastPct = pct; _ = Progress("download", pct); }
                }
            }

            // 2. GitHub が公開している SHA-256 と照らし合わせる(壊れた・すり替えられたファイルは使わない)
            await Progress("verify");
            string hash;
            await using (var fs = File.OpenRead(zipPath)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs));
            if (hash != rel.Sha256) throw new UpdateError("ダウンロードしたファイルが正しくありませんでした。もう一度お試しください");

            // 3. 展開して中身を確かめる
            var ex = Path.Combine(WorkDir, "files");
            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, ex));
            var root = Directory.GetFiles(ex, "SyncOverlay.exe", SearchOption.AllDirectories).Select(Path.GetDirectoryName).FirstOrDefault()
                ?? throw new UpdateError("更新ファイルの中身が足りませんでした");
            foreach (var need in new[] { "SyncOverlay.exe", "lib/openvr_api.dll", "lib/WebView2Loader.dll" })
                if (!File.Exists(Path.Combine(root, need))) throw new UpdateError("更新ファイルの中身が足りませんでした");
            var info = FileVersionInfo.GetVersionInfo(Path.Combine(root, "SyncOverlay.exe"));
            if (info.ProductName != "Sync Overlay") throw new UpdateError("更新ファイルの中身が正しくありませんでした");

            // 4. 入れ替え(失敗したら元に戻す)
            await Progress("apply");
            await Task.Run(() => Replace(root!));
            Program.Log($"update installed: {CurrentText} -> {Text(rel.Ver)}");

            // 5. 新しい版を起動して、このアプリは閉じる(新しい方はこちらが閉じるのを待ってから始まる)
            await Progress("restart");
            var args = Environment.GetCommandLineArgs().Skip(1).ToList();
            var w = args.IndexOf("--waitpid");
            if (w >= 0 && w + 1 < args.Count) args.RemoveRange(w, 2);
            args.Add("--waitpid"); args.Add(Environment.ProcessId.ToString());
            var psi = new ProcessStartInfo(Path.Combine(AppDir, "SyncOverlay.exe")) { UseShellExecute = false, WorkingDirectory = AppDir };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Program.ReleaseSingleInstance?.Invoke(); // 新しい版が待たずに始められるように(--waitpid を知らない版へ更新する場合も)
            Process.Start(psi);
            await Task.Delay(300);
            _exit();
        }
        catch (Exception e)
        {
            Program.Log("update install failed: " + e);
            _installing = false;
            await Progress("error", 0, e is UpdateError ? e.Message : "更新できませんでした。ダウンロードページから入れ替えてください");
        }
        finally
        {
            try { if (Directory.Exists(WorkDir) && !_installing) Directory.Delete(WorkDir, true); } catch { }
        }
    }

    /// <summary>展開した中身でアプリのフォルダを上書きする。途中で失敗したら元に戻す</summary>
    private static void Replace(string srcRoot)
    {
        var moved = new List<(string dest, string old)>();
        var added = new List<string>();
        try
        {
            foreach (var src in Directory.GetFiles(srcRoot, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(srcRoot, src);
                var dest = Path.Combine(AppDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (File.Exists(dest))
                {
                    var old = dest + ".old";
                    if (File.Exists(old))
                    {
                        try { File.Delete(old); }
                        catch { old = dest + "." + Guid.NewGuid().ToString("N")[..8] + ".old"; } // 前回の .old がまだ使用中
                    }
                    File.Move(dest, old); // 使用中の exe・DLL でも名前は変えられる
                    moved.Add((dest, old));
                }
                File.Copy(src, dest);
                added.Add(dest);
            }
        }
        catch (Exception e)
        {
            foreach (var f in added) try { File.Delete(f); } catch { }
            foreach (var (dest, old) in moved) try { File.Move(old, dest, true); } catch { }
            throw new UpdateError("ファイルを入れ替えられませんでした（" + e.Message + "）。ダウンロードページから入れ替えてください");
        }
    }

    /// <summary>起動時: 前回の更新で残った *.old を消す(使用中で消せなければ次の機会に)</summary>
    public static void CleanupOld()
    {
        if (Program.LibDir == null) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000);
            foreach (var f in Directory.GetFiles(AppDir, "*.old", SearchOption.AllDirectories))
                try { File.Delete(f); } catch { }
            try { if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true); } catch { }
        });
    }

    private sealed class UpdateError(string message) : Exception(message);
}
