using System.Text.Json;

namespace SyncOverlay;

/// <summary>
/// アプリ(exe)側の設定。このPCの中(%LOCALAPPDATA%\SyncOverlay\app-settings.json)に保存する。
/// 画面側の設定(音量など)は WebView2 の localStorage にあり、ここには入れない。
/// </summary>
internal sealed class AppSettings
{
    /// <summary>SteamVR と一緒に起動する</summary>
    public bool SteamVrAutoLaunch { get; set; }
    /// <summary>起動時に新しい版があるか確認する(GitHub に最新版の番号を問い合わせる)</summary>
    public bool UpdateCheck { get; set; } = true;

    private static string PathName => Path.Combine(Program.DataRoot, "app-settings.json");
    private static readonly object Gate = new();

    public static AppSettings Load()
    {
        lock (Gate)
        {
            try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(PathName)) ?? new(); }
            catch { return new(); }
        }
    }

    /// <summary>読み込んで一部を変えて保存する(ほかの項目を消さないように)</summary>
    public static void Update(Action<AppSettings> change)
    {
        lock (Gate)
        {
            var s = Load();
            change(s);
            try
            {
                Directory.CreateDirectory(Program.DataRoot);
                File.WriteAllText(PathName, JsonSerializer.Serialize(s));
            }
            catch (Exception e) { Program.Log("settings save error: " + e.Message); }
        }
    }
}
