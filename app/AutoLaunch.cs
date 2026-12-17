using System.Text.Json;
using Valve.VR;

namespace SyncOverlay;

/// <summary>
/// 「SteamVR と一緒に起動する」設定。
/// SteamVR の公式の仕組み(アプリの登録 + 自動起動)を使う。登録すると SteamVR の
/// 設定 → 起動/終了 → 「起動時のオーバーレイアプリ」にも並び、そこからも切り替えられる。
/// 設定はこのPCの中(%LOCALAPPDATA%\SyncOverlay\app-settings.json)に保存する。
/// 登録や切り替えは SteamVR につながっている時にしかできないので、つながった時にまとめて反映する。
/// </summary>
internal static class AutoLaunch
{
    private static string SettingsPath => Path.Combine(Program.DataRoot, "app-settings.json");

    /// <summary>SteamVR 側でのこのアプリの名前(プロファイルごとに分ける)</summary>
    public static string AppKey(string key) =>
        key == "default" ? "io.github.syncoverlay" : $"io.github.syncoverlay.{key}";

    private sealed class Settings { public bool SteamVrAutoLaunch { get; set; } }

    private static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch { return new(); }
    }

    public static bool Enabled => Load().SteamVrAutoLaunch;

    public static void SetEnabled(bool on)
    {
        try
        {
            Directory.CreateDirectory(Program.DataRoot);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings { SteamVrAutoLaunch = on }));
        }
        catch (Exception e) { Program.Log("autolaunch save error: " + e.Message); }
    }

    /// <summary>SteamVR につながった時に呼ぶ: 設定どおりに登録・自動起動を切り替える</summary>
    /// <param name="profile">起動するときに渡すプロファイル名</param>
    /// <param name="safeKey">プロファイル名から英数字だけにしたもの(SteamVR 側の名前に使う)</param>
    public static void Apply(string profile, string safeKey)
    {
        try
        {
            var apps = OpenVR.Applications;
            if (apps == null) return;
            var key = AppKey(safeKey);
            var on = Enabled;
            if (on)
            {
                var manifest = WriteManifest(profile, key);
                var err = apps.AddApplicationManifest(manifest, false);
                if (err != EVRApplicationError.None) { Program.Log("autolaunch add manifest: " + err); return; }
                apps.SetApplicationAutoLaunch(key, true);
                apps.IdentifyApplication((uint)Environment.ProcessId, key);
            }
            else if (apps.IsApplicationInstalled(key))
            {
                apps.SetApplicationAutoLaunch(key, false);
            }
            Program.Log($"autolaunch {(on ? "on" : "off")} key={key}");
        }
        catch (Exception e) { Program.Log("autolaunch error: " + e.Message); }
    }

    /// <summary>SteamVR へ渡す説明書き(どの exe をどう起動するか)</summary>
    private static string WriteManifest(string profile, string key)
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "SyncOverlay.exe");
        var args = "--steamvr 1" + (profile == "default" ? "" : $" --profile {profile}");
        var name = profile == "default" ? "Sync Overlay" : $"Sync Overlay ({profile})";
        var doc = new
        {
            source = "builtin",
            applications = new[]
            {
                new Dictionary<string, object>
                {
                    ["app_key"] = key,
                    ["launch_type"] = "binary",
                    ["binary_path_windows"] = exe,
                    ["arguments"] = args,
                    ["is_dashboard_overlay"] = true,
                    ["strings"] = new Dictionary<string, object>
                    {
                        ["en_us"] = new { name, description = "Watch YouTube in sync with friends in VR" },
                        ["ja_jp"] = new { name, description = "友だちと YouTube を同時に見る" },
                    },
                },
            },
        };
        Directory.CreateDirectory(Program.DataRoot);
        var path = Path.Combine(Program.DataRoot, $"{key}.vrmanifest");
        File.WriteAllText(path, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }
}
