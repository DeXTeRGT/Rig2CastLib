using System.Text.Json;

namespace Rig2Cast.CatBridge.Windows;

internal sealed class BridgeSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public int LocalPort { get; set; } = 4533;

    public static BridgeSettings Load()
    {
        try
        {
            string path = SettingsPath();
            if (!File.Exists(path)) return new BridgeSettings();
            BridgeSettings? settings = JsonSerializer.Deserialize<BridgeSettings>(File.ReadAllText(path));
            return settings is not null && settings.LocalPort is >= 1 and <= 65535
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
        "Rig2Cast", "CatBridge", "settings.json");
}
