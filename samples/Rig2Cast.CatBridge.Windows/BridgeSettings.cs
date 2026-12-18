using System.Text.Json;

namespace Rig2Cast.StationBridge.Windows;

internal sealed class BridgeSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public int CatPort { get; set; } = 4533;
    public int KeyerPort { get; set; } = 4534;

    public static BridgeSettings Load()
    {
        try
        {
            string path = SettingsPath();
            if (!File.Exists(path)) return new BridgeSettings();
            BridgeSettings? settings = JsonSerializer.Deserialize<BridgeSettings>(File.ReadAllText(path));
            return settings is not null && settings.CatPort is >= 1 and <= 65535 &&
                settings.KeyerPort is >= 1 and <= 65535 && settings.CatPort != settings.KeyerPort
                ? settings
                : new BridgeSettings();
        }
        catch (IOException) { return new BridgeSettings(); }
        catch (UnauthorizedAccessException) { return new BridgeSettings(); }
        catch (JsonException) { return new BridgeSettings(); }
    }

    public void Save()
    {
        string path = SettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    private static string SettingsPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Rig2Cast", "StationBridge", "settings.json");
}
