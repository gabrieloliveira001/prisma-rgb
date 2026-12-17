using System.Text.Json;
using Microsoft.Win32;

namespace PrismaRGB;

public class Settings
{
    public string Effect { get; set; } = "rainbow";
    public string Color1 { get; set; } = "#7c4dff";
    public string Color2 { get; set; } = "#00e5ff";
    public int Brightness { get; set; } = 100;
    public int Speed { get; set; } = 40;
    public bool Paused { get; set; }
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Per device: which search result the photo came from, or -1 for a picture the user chose.</summary>
    public Dictionary<string, int> PhotoChoice { get; set; } = new();
    public Dictionary<string, bool> Devices { get; set; } = new();

    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PrismaRGB");
    static string FilePath => Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch { }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool StartWithWindows
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("PrismaRGB") != null;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue("PrismaRGB", $"\"{Environment.ProcessPath}\" --tray");
            else k.DeleteValue("PrismaRGB", false);
        }
    }
}
