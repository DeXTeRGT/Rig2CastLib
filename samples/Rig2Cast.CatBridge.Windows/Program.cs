namespace Rig2Cast.CatBridge.Windows;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Any(value => value.Equals("--install", StringComparison.OrdinalIgnoreCase)))
        {
            ProtocolRegistration.Install();
            MessageBox.Show("The rig2cast-cat:// protocol was registered for this Windows user.",
                "Rig2Cast CAT Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (args.Any(value => value.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            ProtocolRegistration.Uninstall();
            MessageBox.Show("The rig2cast-cat:// protocol registration was removed.",
                "Rig2Cast CAT Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Uri? launchUri = args.Select(value => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri : null)
            .FirstOrDefault(uri => uri?.Scheme.Equals("rig2cast-cat", StringComparison.OrdinalIgnoreCase) == true);
        Application.Run(new BridgeApplicationContext(launchUri));
    }
}
