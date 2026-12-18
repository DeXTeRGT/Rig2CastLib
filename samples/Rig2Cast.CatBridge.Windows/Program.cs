namespace Rig2Cast.StationBridge.Windows;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Any(value => value.Equals("--install", StringComparison.OrdinalIgnoreCase)))
        {
            ProtocolRegistration.Install();
            MessageBox.Show("The rig2cast-bridge:// protocol was registered for this Windows user.",
                "Rig2Cast Station Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (args.Any(value => value.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            ProtocolRegistration.Uninstall();
            MessageBox.Show("The rig2cast-bridge:// protocol registration was removed.",
                "Rig2Cast Station Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Uri? launchUri = args.Select(value => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri : null)
            .FirstOrDefault(uri => uri?.Scheme.Equals("rig2cast-bridge", StringComparison.OrdinalIgnoreCase) == true);
        Application.Run(new BridgeApplicationContext(launchUri));
    }
}
