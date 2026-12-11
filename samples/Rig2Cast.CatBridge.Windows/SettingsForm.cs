namespace Rig2Cast.CatBridge.Windows;

internal sealed class SettingsForm : Form
{
    private readonly NumericUpDown _port;

    public SettingsForm(Icon icon, BridgeSettings settings, string status, bool active)
    {
        Text = "Rig2Cast CAT Bridge Settings";
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        ClientSize = new Size(420, 190);

        var heading = new Label
        {
            Text = "DXLog local TCP endpoint",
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
        var portLabel = new Label { Text = "Port", AutoSize = true, Location = new Point(22, 91) };
        _port = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 65535,
            Value = settings.LocalPort,
            Location = new Point(105, 87),
            Size = new Size(100, 23)
        };
        var state = new Label
        {
            Text = active ? $"Current session: {status}\nPort changes apply to the next bridge launch." : $"Status: {status}",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Location = new Point(22, 122)
        };
        var cancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(235, 153),
            Size = new Size(75, 27)
        };
        var save = new Button
        {
            Text = "Save",
            DialogResult = DialogResult.OK,
            Location = new Point(321, 153),
            Size = new Size(75, 27)
        };
        Controls.AddRange([heading, address, addressValue, portLabel, _port, state, cancel, save]);
        AcceptButton = save;
        CancelButton = cancel;
    }

    public BridgeSettings Settings => new() { LocalPort = Decimal.ToInt32(_port.Value) };
}
