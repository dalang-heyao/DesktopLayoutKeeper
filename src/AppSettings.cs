using System.Text.Json;

namespace DesktopLayoutKeeper;

public sealed class AppSettings
{
    public bool AutoRestore { get; set; } = true;
    /// <summary>是否启用定时自动保存（每次都会更新自动备份）。</summary>
    public bool AutoSave { get; set; } = true;
    /// <summary>自动保存（自动备份）周期，单位分钟，可手动配置。</summary>
    public int AutoSaveMinutes { get; set; } = LayoutController.DefaultAutoSaveMinutes;
    public bool StartWithWindows { get; set; }

    private static string PathFor(string root) => Path.Combine(root, "settings.json");

    public static AppSettings Load(string root)
    {
        try
        {
            var path = PathFor(root);
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
                if (s != null)
                {
                    int original = s.AutoSaveMinutes;
                    // 旧版 settings.json 没有该字段（反序列化为 0）→ 用默认值
                    if (s.AutoSaveMinutes <= 0) s.AutoSaveMinutes = LayoutController.DefaultAutoSaveMinutes;
                    s.AutoSaveMinutes = Math.Clamp(s.AutoSaveMinutes,
                        LayoutController.MinAutoSaveMinutes, LayoutController.MaxAutoSaveMinutes);
                    if (s.AutoSaveMinutes != original) { try { s.Save(root); } catch { } } // 把被钳制后的值写回文件
                    return s;
                }
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save(string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            var path = PathFor(root);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(path)) File.Replace(temp, path, null, true);
            else File.Move(temp, path);
        }
        catch { }
    }
}

/// <summary>开机自启：只写当前用户的 Run 键，明确由用户勾选才会执行。</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DesktopLayoutKeeper";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) != null;
        }
        catch { return false; }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key == null) return false;
            if (enabled)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length == 0) return false;
                key.SetValue(ValueName, $"\"{exe}\" --tray");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 程序被移动/改名后，自启项会指向不存在的旧路径。
    /// 若用户此前已开启自启，这里把它修正到当前 exe，避免“开机不启动”的静默失效。
    /// 只在自启已开启时才改动，不会替用户开启或关闭。
    /// </summary>
    public static bool RepairIfStale(out string previousPath)
    {
        previousPath = "";
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key == null) return false;

            if (key.GetValue(ValueName) is not string current || current.Length == 0) return false;

            string recorded = current.Trim();
            if (recorded.StartsWith('"'))
            {
                int end = recorded.IndexOf('"', 1);
                recorded = end > 1 ? recorded[1..end] : recorded.Trim('"');
            }
            else
            {
                int space = recorded.IndexOf(" --", StringComparison.Ordinal);
                if (space > 0) recorded = recorded[..space];
            }

            string actual = Environment.ProcessPath ?? "";
            if (actual.Length == 0) return false;
            if (string.Equals(recorded, actual, StringComparison.OrdinalIgnoreCase)) return false;

            previousPath = recorded;
            return SetEnabled(true);
        }
        catch { return false; }
    }
}
