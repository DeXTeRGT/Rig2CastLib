namespace Rig2Cast.StationBridge.Windows;

internal sealed class SettingsForm : Form
{
    private readonly NumericUpDown _catPort;
    private readonly NumericUpDown _keyerPort;

    public SettingsForm(Icon icon, BridgeSettings settings, string status, bool active)
    {
        Text = "Rig2Cast Station Bridge Settings";
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        ClientSize = new Size(420, 225);

        var heading = new Label
        {
            Text = "Logger local TCP endpoints",
            Font = new Font(Font, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(22, 20)
        };
        var address = new Label { Text = "Address", AutoSize = true, Location = new Point(22, 58) };
        var addressValue = new TextBox
        {
            Text = "127.0.0.1",
            ReadOnly = true,
            Location = new Point(105, 54),
            Size = new Size(170, 23)
        };
        var portLabel = new Label { Text = "CAT port", AutoSize = true, Location = new Point(22, 91) };
        _catPort = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 65535,
            Value = settings.CatPort,
            Location = new Point(105, 87),
            Size = new Size(100, 23)
        };
        var keyerPortLabel = new Label { Text = "Keyer port", AutoSize = true, Location = new Point(22, 124) };
        _keyerPort = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 65535,
            Value = settings.KeyerPort,
            Location = new Point(105, 120),
            Size = new Size(100, 23)
        };
        var state = new Label
        {
            Text = active ? $"Current session: {status}\nPort changes apply to the next bridge launch." : $"Status: {status}",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Location = new Point(22, 155)
        };
        var cancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(235, 188),
            Size = new Size(75, 27)
        };
        var save = new Button
        {
            Text = "Save",
            DialogResult = DialogResult.OK,
            Location = new Point(321, 188),
            Size = new Size(75, 27)
        };
        Controls.AddRange([heading, address, addressValue, portLabel, _catPort, keyerPortLabel, _keyerPort, state, cancel, save]);
        AcceptButton = save;
        CancelButton = cancel;
        FormClosing += (_, eventArgs) =>
        {
            if (DialogResult != DialogResult.OK || _catPort.Value != _keyerPort.Value) return;
            eventArgs.Cancel = true;
            MessageBox.Show(this, "CAT and keyer ports must differ.", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
    }

    public BridgeSettings Settings
    {
        get
        {
            int cat = Decimal.ToInt32(_catPort.Value), keyer = Decimal.ToInt32(_keyerPort.Value);
            return new() { CatPort = cat, KeyerPort = keyer };
        }
    }
}
