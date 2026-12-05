using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Nowline;

internal sealed class AppSettings
{
    public static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nowline");

    static string FilePath => Path.Combine(Dir, "settings.json");

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>表示先モニターのデバイス名（例: \\.\DISPLAY2）。</summary>
    public string MonitorDevice { get; set; } = "";

    /// <summary>"Left" か "Right"。タスクバーのどちらの端を基準に置くか。</summary>
    public string Anchor { get; set; } = "Right";

    /// <summary>基準の端からずらす幅（論理px）。</summary>
    public double OffsetDip { get; set; } = 0;

    /// <summary>表示部分の最大の幅（論理px）。これより長い曲名は横に流す。</summary>
    public double WidthDip { get; set; } = 360;

    /// <summary>表示部分の最小の幅（論理px）。歌詞パネルも同じ幅になる。</summary>
    public double MinWidthDip { get; set; } = 260;

    /// <summary>対象アプリ。アプリIDにこの文字列が含まれていれば対象にする。</summary>
    public List<string> AllowedApps { get; set; } = new() { "Spotify" };

    /// <summary>歌詞パネルに見せる行数（パネルの高さ）。</summary>
    public int LyricsLines { get; set; } = 5;

    /// <summary>歌詞の文字の大きさ（論理px）。</summary>
    public double LyricsFontSize { get; set; } = 13;

    /// <summary>背景（ぼかしたジャケット）の濃さ。0.15〜1。小さいほどタスクバーが透けて見える。</summary>
    public double BackgroundOpacity { get; set; } = 0.55;

    /// <summary>NetEase に翻訳歌詞があれば、各行の下に小さく出す。</summary>
    public bool ShowTranslation { get; set; } = true;

    /// <summary>Spotify の広告中は表示しない。</summary>
    public bool HideAds { get; set; } = true;

    /// <summary>Ctrl+Alt+L で歌詞パネルを開閉する。</summary>
    public bool LyricsHotkey { get; set; } = true;

    public bool LyricsEnabled { get; set; } = true;
    public bool LyricsOpen { get; set; }
    public bool AutoStart { get; set; }

    /// <summary>旧名（TaskbarNowPlaying）のときのデータを、新しい場所へ移す。</summary>
    static void MigrateFromOldName()
    {
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaskbarNowPlaying");
            if (Directory.Exists(old) && !Directory.Exists(Dir))
            {
                Directory.Move(old, Dir);
                Log.Write("旧名 TaskbarNowPlaying の設定と歌詞キャッシュを引き継ぎました");
            }
        }
        catch (Exception ex)
        {
            Log.Write("旧名の設定の引き継ぎに失敗", ex);
        }
    }

    public static AppSettings Load()
    {
        MigrateFromOldName();
        AppSettings s;
        try
        {
            s = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Write("設定の読み込みに失敗", ex);
            s = new AppSettings();
        }

        if (string.IsNullOrEmpty(s.MonitorDevice))
        {
            // 初回はサブモニターがあればそちら、なければメインに出す
            var screens = System.Windows.Forms.Screen.AllScreens;
            s.MonitorDevice = (screens.FirstOrDefault(x => !x.Primary) ?? screens.FirstOrDefault(x => x.Primary))?.DeviceName ?? "";
        }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Write("設定の保存に失敗", ex);
        }
    }

    public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this))!;
}

internal static class AutoStart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Nowline";

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key.GetValue("TaskbarNowPlaying") != null) key.DeleteValue("TaskbarNowPlaying"); // 旧名
            if (enabled && Environment.ProcessPath is { } path)
                key.SetValue(Name, $"\"{path}\"");
            else if (key.GetValue(Name) != null)
                key.DeleteValue(Name);
        }
        catch (Exception ex)
        {
            Log.Write("自動起動の設定に失敗", ex);
        }
    }
}

internal static class Theme
{
    /// <summary>タスクバー（システム側）がライトテーマかどうか。</summary>
    public static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
        }
        catch
        {
            return false;
        }
    }
}

internal static class Log
{
    static readonly object Gate = new();

    public static void Write(string message, Exception? ex = null)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.Dir);
                var path = Path.Combine(AppSettings.Dir, "log.txt");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 512 * 1024) info.Delete();
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{(ex != null ? " : " + ex : "")}{Environment.NewLine}");
            }
        }
        catch
        {
            // ログに失敗しても本体は止めない
        }
    }
}
