using CADSync.Core;

namespace CADSync.App;

/// <summary>A simple "type some text" dialog.</summary>
internal sealed class TextPrompt : Form
{
    private readonly TextBox _box;

    public string Value => _box.Text.Trim();

    public TextPrompt(string title, string question, string initial = "", bool multiline = false,
        string okText = "OK", bool allowEmpty = false, string? placeholder = null)
    {
        Text = title;
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(LogicalToDeviceUnits(460), LogicalToDeviceUnits(multiline ? 250 : 150));
        Padding = new Padding(14);

        var label = new Label { Text = question, Dock = DockStyle.Top, AutoSize = false, Height = LogicalToDeviceUnits(46) };
        _box = new TextBox
        {
            Text = initial, Dock = multiline ? DockStyle.Fill : DockStyle.Top, Multiline = multiline,
            ScrollBars = multiline ? ScrollBars.Vertical : ScrollBars.None,
            PlaceholderText = placeholder ?? "",
        };
        var ok = new Button { Text = okText, DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(100, 34) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 34) };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = LogicalToDeviceUnits(48),
            Padding = new Padding(0, 8, 0, 0),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        Controls.Add(_box);
        Controls.Add(label);
        Controls.Add(buttons);
        AcceptButton = multiline ? null : ok;
        CancelButton = cancel;
        if (!allowEmpty)
        {
            ok.Enabled = Value.Length > 0;
            _box.TextChanged += (_, _) => ok.Enabled = Value.Length > 0;
        }
    }
}

/// <summary>Name, ignore list, version keeping.</summary>
internal sealed class SettingsDialog : Form
{
    public SettingsDialog(AppSettings s)
    {
        Text = "Settings";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(LogicalToDeviceUnits(560), LogicalToDeviceUnits(520));

        var name = new TextBox { Text = s.UserName, Dock = DockStyle.Fill };
        var excludes = new TextBox
        {
            Text = string.Join(Environment.NewLine, s.Excludes), Multiline = true,
            ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 10f),
        };
        var days = new NumericUpDown { Minimum = 0, Maximum = 3650, Value = s.KeepVersionsDays, Width = 90 };
        var ask = new CheckBox { Text = "Ask \"what did you change?\" when sending files", Checked = s.AskForMessage, AutoSize = true };
        var resetExcludes = new LinkLabel { Text = "Reset to defaults", AutoSize = true };
        resetExcludes.LinkClicked += (_, _) => excludes.Text = string.Join(Environment.NewLine, ExcludeFilter.Defaults);

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(14) };
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(new Label { Text = "Your name (shown in History so the team knows who synced):", AutoSize = true });
        grid.Controls.Add(name);
        var exLabel = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        exLabel.Controls.Add(new Label { Text = "Never sync these (one per line; folder\\  or  *.ext  or  ~*):", AutoSize = true });
        exLabel.Controls.Add(resetExcludes);
        grid.Controls.Add(exLabel);
        grid.Controls.Add(excludes);
        var keep = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        keep.Controls.Add(new Label { Text = "Keep replaced/deleted files in .cadsync\\versions for", AutoSize = true, Margin = new Padding(0, 6, 4, 0) });
        keep.Controls.Add(days);
        keep.Controls.Add(new Label { Text = "days (0 = forever)", AutoSize = true, Margin = new Padding(4, 6, 0, 0) });
        grid.Controls.Add(keep);
        grid.Controls.Add(ask);

        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(100, 34) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 34) };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        grid.Controls.Add(buttons);
        Controls.Add(grid);
        AcceptButton = ok;
        CancelButton = cancel;

        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            if (name.Text.Trim().Length == 0)
            {
                MessageBox.Show(this, "Please enter your name.", "Settings");
                e.Cancel = true;
                return;
            }
            s.UserName = name.Text.Trim();
            s.Excludes = excludes.Lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            s.KeepVersionsDays = (int)days.Value;
            s.AskForMessage = ask.Checked;
        };
    }
}
