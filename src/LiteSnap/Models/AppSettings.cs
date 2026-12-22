using System.IO;
using System.Text.Json;

namespace LiteSnap.Models;

public sealed class HotkeySpec
{
    public bool Alt { get; set; }
    public bool Ctrl { get; set; }
    public bool Shift { get; set; }
    public bool Win { get; set; }
    public int VirtualKey { get; set; }

    public HotkeySpec() { }

    public HotkeySpec(bool ctrl, bool alt, bool shift, bool win, int virtualKey)
    {
        Ctrl = ctrl;
        Alt = alt;
        Shift = shift;
        Win = win;
        VirtualKey = virtualKey;
    }

    public uint ToWin32Modifiers()
    {
        uint mod = 0;
        if (Alt) mod |= 0x0001;
        if (Ctrl) mod |= 0x0002;
        if (Shift) mod |= 0x0004;
        if (Win) mod |= 0x0008;
        return mod;
    }

    public bool Matches(bool ctrl, bool alt, bool shift, bool win, int vk)
    {
        return VirtualKey != 0
            && VirtualKey == vk
            && Ctrl == ctrl
            && Alt == alt
            && Shift == shift
            && Win == win;
    }

    public bool IsAltA => Alt && !Ctrl && !Shift && !Win && VirtualKey == 0x41;

    public string FormatDisplay()
    {
        if (VirtualKey == 0) return "未设置";
        var parts = new List<string>();
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        parts.Add(VkToName(VirtualKey));
        return string.Join("+", parts);
    }

    public HotkeySpec Clone() => new(Ctrl, Alt, Shift, Win, VirtualKey);

    public static string VkToName(int vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x7B) return $"F{vk - 0x6F}";
        return vk switch
        {
            0x2C => "PrintScreen",
            0x20 => "Space",
            0x09 => "Tab",
            0xC0 => "`",
            0xBD => "-",
            0xBB => "=",
            0xDB => "[",
            0xDD => "]",
            _ => $"Key(0x{vk:X2})"
        };
    }
}

public sealed class AppSettings
{
    public const string DefaultSaveDir = @"E:\截图";
    public const string DefaultUpdateRepo = "qq1756043613/LiteSnap-app";

    public HotkeySpec PrimaryHotkey { get; set; } = new(ctrl: false, alt: true, shift: false, win: false, virtualKey: 0x41); // Alt+A
    public HotkeySpec FallbackHotkey { get; set; } = new(ctrl: true, alt: true, shift: false, win: false, virtualKey: 0x41); // Ctrl+Alt+A
    public bool YieldToWeChat { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public string LastSaveDirectory { get; set; } = DefaultSaveDir;
    public string UpdateRepo { get; set; } = DefaultUpdateRepo;
    public bool AutoCheckUpdates { get; set; } = true;
    public string GitHubToken { get; set; } = string.Empty;

    private static string SettingsPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LiteSnap");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.LastSaveDirectory))
                        loaded.LastSaveDirectory = DefaultSaveDir;
                    if (string.IsNullOrWhiteSpace(loaded.UpdateRepo))
                        loaded.UpdateRepo = DefaultUpdateRepo;
                    return loaded;
                }
            }
        }
        catch
        {
            // Fallback to default settings if corrupted.
        }

        var defaults = new AppSettings();
        defaults.EnsureSaveDirectoryExists();
        return defaults;
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore write errors on shutdown.
        }
    }

    public string EnsureSaveDirectoryExists()
    {
        var dir = string.IsNullOrWhiteSpace(LastSaveDirectory) ? DefaultSaveDir : LastSaveDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            var fallback = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            return fallback;
        }
    }
}
