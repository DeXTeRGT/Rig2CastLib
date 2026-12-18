using Microsoft.Win32;

namespace Rig2Cast.StationBridge.Windows;

internal static class ProtocolRegistration
{
    private const string KeyPath = @"Software\Classes\rig2cast-bridge";

    public static void Install()
    {
        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine the bridge executable path.");
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue(null, "URL:Rig2Cast Station Bridge");
        key.SetValue("URL Protocol", "");
        using RegistryKey icon = key.CreateSubKey("DefaultIcon");
        icon.SetValue(null, $"\"{executable}\",0");
        using RegistryKey command = key.CreateSubKey(@"shell\open\command");
        command.SetValue(null, $"\"{executable}\" \"%1\"");
    }

    public static void Uninstall() => Registry.CurrentUser.DeleteSubKeyTree(KeyPath, false);
}
