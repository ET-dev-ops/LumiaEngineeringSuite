using System.Diagnostics;

namespace LesSetup;

/// <summary>The one-page Setup window.</summary>
internal sealed class SetupForm : Form
{
    private readonly TextBox _dir = new() { Width = 420 };
    private readonly Button _browse = new() { Text = "Browse…", AutoSize = true };
    private readonly CheckBox _desktop = new() { Text = "Create a desktop shortcut", Checked = true, AutoSize = true };
    private readonly CheckBox _launch = new() { Text = "Start Lumia Engineering Suite when Setup finishes", Checked = true, AutoSize = true };
    private readonly ProgressBar _bar = new() { Width = 520, Height = 18 };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(520, 0) };
    private readonly Button _install = new() { Text = "Install", Width = 100, Height = 30 };
    private readonly Button _cancel = new() { Text = "Cancel", Width = 100, Height = 30 };
    private bool _done;

    public SetupForm(string dir)
    {
        Text = $"{Product.Name} {Product.Version} Setup";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9.5f);
        _dir.Text = dir;

        var title = new Label { Text = $"{Product.Name} {Product.Version}", Font = new Font("Segoe UI Semibold", 14f), AutoSize = true };
        var intro = new Label
        {
            AutoSize = true, MaximumSize = new Size(520, 0),
            Text = "Lumia 950 / 950 XL engineering: phone detection, flash-mode info and boot control, Windows on ARM " +
                   "deployment, partition and FFU tools, brick recovery.\n\n" +
                   "Installs for your account only; no administrator rights needed. Anything that touches a phone " +
                   "needs LES started with right-click → Run as administrator."
        };
        var where = new Label { Text = "Install to:", AutoSize = true, Margin = new Padding(3, 12, 3, 3) };
        var dirRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        dirRow.Controls.AddRange(new Control[] { _dir, _browse });
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 520, Margin = new Padding(3, 12, 3, 3) };
        buttons.Controls.AddRange(new Control[] { _cancel, _install });

        var layout = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(18)
        };
        layout.Controls.AddRange(new Control[] { title, intro, where, dirRow, _desktop, _launch, _bar, _status, buttons });
        Controls.Add(layout);
        AcceptButton = _install;
        CancelButton = _cancel;

        _browse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _dir.Text, ShowNewFolderButton = true };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                _dir.Text = dlg.SelectedPath.EndsWith(Product.Folder, StringComparison.OrdinalIgnoreCase)
                    ? dlg.SelectedPath : Path.Combine(dlg.SelectedPath, Product.Folder);
        };
        _cancel.Click += (_, _) => Close();
        _install.Click += async (_, _) => await OnInstallAsync();

        if (!Setup.PayloadPresent())
        {
            _status.Text = "This Setup was built without the application files. Build it with scripts\\build-installer.ps1.";
            _install.Enabled = false;
        }
    }

    private async Task OnInstallAsync()
    {
        if (_done)
        {
            if (_launch.Checked)
                try { Process.Start(new ProcessStartInfo(Path.Combine(_dir.Text, Product.Exe)) { UseShellExecute = true }); } catch { }
            Close();
            return;
        }

        _install.Enabled = _browse.Enabled = _dir.Enabled = _desktop.Enabled = false;
        var progress = new Progress<(int Percent, string Text)>(p => { _bar.Value = Math.Clamp(p.Percent, 0, 100); _status.Text = p.Text; });
        var dir = _dir.Text.Trim();
        bool desktop = _desktop.Checked;
        var result = await Task.Run(() => Setup.Install(dir, desktop, progress));

        _status.Text = result.Message;
        _status.ForeColor = result.Ok ? Color.DarkGreen : Color.DarkRed;
        if (result.Ok)
        {
            _done = true;
            _install.Text = "Finish";
            _cancel.Visible = false;
        }
        else
        {
            _bar.Value = 0;
            _install.Enabled = _browse.Enabled = _dir.Enabled = _desktop.Enabled = true;
        }
        _install.Enabled = true;
    }
}
