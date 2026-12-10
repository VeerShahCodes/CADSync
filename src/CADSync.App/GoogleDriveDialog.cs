using System.Diagnostics;
using CADSync.Core;
using Google.Apis.Drive.v3;

namespace CADSync.App;

/// <summary>
/// "Connect to Google Drive", like FreeFileSync's "Access Online Storage":
///   Connected Google accounts   [Add account…] [Disconnect]
///   Drive                       (My Drive, shared drives…)
///   Folder on the drive         [Browse…]
/// No Google Drive for Desktop needed: CADSync talks to Google directly.
/// </summary>
internal sealed class GoogleDriveDialog : Form
{
    private readonly AppSettings _settings;
    private readonly GoogleAccounts _accounts;
    private readonly Dictionary<string, DriveService> _services = new(StringComparer.OrdinalIgnoreCase);

    private readonly Panel _setupPanel = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12), BackColor = Color.FromArgb(255, 244, 214) };
    private readonly ListBox _accountList = new() { Dock = DockStyle.Fill, IntegralHeight = false, };
    private readonly ListBox _driveList = new() { Dock = DockStyle.Fill, IntegralHeight = false, };
    private readonly TextBox _folderBox = new() { Dock = DockStyle.Fill, ReadOnly = true, Margin = new Padding(3, 6, 3, 3) };
    private readonly Button _addBtn = new() { Text = "➕  Add account…", AutoSize = true, MinimumSize = new Size(150, 34) };
    private readonly Button _removeBtn = new() { Text = "Disconnect", AutoSize = true, MinimumSize = new Size(150, 34) };
    private readonly Button _browseBtn = new() { Text = "Browse…", AutoSize = true, MinimumSize = new Size(100, 32) };
    private readonly Button _okBtn = new() { Text = "Connect", AutoSize = true, MinimumSize = new Size(110, 36) };
    private readonly Label _status = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(0, 10, 0, 0) };

    private CancellationTokenSource? _signIn;
    private string _folderId = "";
    private string _folderPath = "";
    private int _loadVersion;

    public GoogleDriveDialog(AppSettings settings, GoogleAccounts accounts)
    {
        _settings = settings;
        _accounts = accounts;
        Text = "Connect to Google Drive";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowIcon = false;
        // Sizes are given at 100% and scaled for the screen (125%, 150%…).
        ClientSize = new Size(LogicalToDeviceUnits(640), LogicalToDeviceUnits(660));
        MinimumSize = new Size(LogicalToDeviceUnits(560), LogicalToDeviceUnits(600));
        _accountList.MinimumSize = new Size(0, LogicalToDeviceUnits(84));
        _driveList.MinimumSize = new Size(0, LogicalToDeviceUnits(110));

        BuildSetupPanel();

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(14) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));        // accounts label
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));        // accounts
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));        // drive label
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));    // drives
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));        // folder label
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));        // folder
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));        // status

        grid.Controls.Add(Heading("1.  Google account"), 0, 0);
        grid.SetColumnSpan(grid.GetControlFromPosition(0, 0)!, 2);
        grid.Controls.Add(_accountList, 0, 1);
        var accountButtons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        accountButtons.Controls.AddRange([_addBtn, _removeBtn]);
        grid.Controls.Add(accountButtons, 1, 1);

        grid.Controls.Add(Heading("2.  Drive  (your My Drive, or a team shared drive)"), 0, 2);
        grid.SetColumnSpan(grid.GetControlFromPosition(0, 2)!, 2);
        grid.Controls.Add(_driveList, 0, 3);
        grid.SetColumnSpan(_driveList, 2);

        grid.Controls.Add(Heading("3.  Folder to sync on that drive"), 0, 4);
        grid.SetColumnSpan(grid.GetControlFromPosition(0, 4)!, 2);
        grid.Controls.Add(_folderBox, 0, 5);
        grid.Controls.Add(_browseBtn, 1, 5);
        grid.Controls.Add(_status, 0, 6);
        grid.SetColumnSpan(_status, 2);

        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(100, 36) };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(10),
        };
        buttons.Controls.AddRange([cancel, _okBtn]);

        Controls.Add(grid);
        Controls.Add(_setupPanel);
        Controls.Add(buttons);
        CancelButton = cancel;
        AcceptButton = _okBtn;

        _addBtn.Click += async (_, _) => await AddAccountAsync();
        _removeBtn.Click += async (_, _) => await RemoveAccountAsync();
        _accountList.SelectedIndexChanged += async (_, _) => await LoadDrivesAsync();
        _driveList.SelectedIndexChanged += (_, _) => DriveChanged();
        _browseBtn.Click += (_, _) => BrowseFolder();
        _okBtn.Click += (_, _) => Finish();
        FormClosing += (_, _) => _signIn?.Cancel();

        RefreshAccounts(_settings.GoogleAccount);
    }

    private static Label Heading(string text) => new()
    {
        Text = text, AutoSize = true, Font = new Font("Segoe UI Semibold", 10.5f), Margin = new Padding(0, 10, 0, 4),
    };

    // ------------------------------------------------------------------ one-time client setup

    private void BuildSetupPanel()
    {
        var text = new Label
        {
            AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(600), 0),
            Text = "CADSync needs a Google sign-in ID before it can connect (Google requires one per app).\n" +
                   "One person on the team makes it once and shares the file \"google-client.json\" " +
                   "(see the README: \"One-time: create CADSync's Google sign-in ID\").",
        };
        var import = new Button { Text = "Import google-client.json…", AutoSize = true, MinimumSize = new Size(0, 32) };
        var link = new LinkLabel { Text = "Open Google Cloud Console", AutoSize = true, Margin = new Padding(10, 9, 0, 0) };
        import.Click += (_, _) => ImportClient();
        link.LinkClicked += (_, _) => OpenUrl("https://console.cloud.google.com/apis/credentials");
        var row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        row.Controls.AddRange([import, link]);
        var stack = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        stack.Controls.AddRange([text, row]);
        _setupPanel.Controls.Add(stack);
        _setupPanel.Visible = !GoogleClient.IsConfigured;
    }

    private void ImportClient()
    {
        using var dlg = new OpenFileDialog { Title = "Choose google-client.json", Filter = "Google client file (*.json)|*.json" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            GoogleClient.Import(dlg.FileName);
            _setupPanel.Visible = false;
            UpdateState();
            _status.Text = "✓ Sign-in ID imported. Now click \"Add account…\".";
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, e.Message, "Can't use that file", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    // ------------------------------------------------------------------ accounts

    private void RefreshAccounts(string? select)
    {
        _accountList.Items.Clear();
        foreach (var e in _accounts.Emails) _accountList.Items.Add(e);
        var idx = select is null ? -1 : _accountList.FindStringExact(select);
        if (idx < 0 && _accountList.Items.Count > 0) idx = 0;
        _accountList.SelectedIndex = idx;
        if (idx < 0) { _driveList.Items.Clear(); DriveChanged(); }
        UpdateState();
    }

    private async Task AddAccountAsync()
    {
        if (_signIn is not null) { _signIn.Cancel(); return; }   // "Cancel sign-in"
        if (!GoogleClient.IsConfigured)
        {
            MessageBox.Show(this, new GoogleClientMissingException().Message, "Google sign-in ID missing",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _signIn = new CancellationTokenSource();
        _addBtn.Text = "✕  Cancel sign-in";
        _status.Text = "Sign in in the browser window that just opened, then come back here…";
        UpdateState();
        try
        {
            var email = await Task.Run(() => _accounts.AddAsync(_signIn.Token));
            _services.Remove(email);
            RefreshAccounts(email);
            _status.Text = $"✓ Connected {email}.";
            Activate();
        }
        catch (OperationCanceledException) { _status.Text = "Sign-in cancelled."; }
        catch (Exception e) { _status.Text = ""; ShowError("Couldn't sign in", e); }
        finally
        {
            _signIn.Dispose();
            _signIn = null;
            _addBtn.Text = "➕  Add account…";
            UpdateState();
        }
    }

    private async Task RemoveAccountAsync()
    {
        if (_accountList.SelectedItem is not string email) return;
        if (MessageBox.Show(this, $"Disconnect {email} from CADSync on this PC?\n\nNo files are touched.",
                "Disconnect", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _services.Remove(email);
        await _accounts.RemoveAsync(email, CancellationToken.None);
        RefreshAccounts(null);
        _status.Text = $"Disconnected {email}.";
    }

    private async Task<DriveService> ServiceAsync(string email)
    {
        if (_services.TryGetValue(email, out var s)) return s;
        s = await Task.Run(() => _accounts.ServiceAsync(email, CancellationToken.None));
        _services[email] = s;
        return s;
    }

    // ------------------------------------------------------------------ drives & folder

    private async Task LoadDrivesAsync()
    {
        int version = ++_loadVersion;
        _driveList.Items.Clear();
        DriveChanged();
        if (_accountList.SelectedItem is not string email) return;
        _status.Text = "Loading drives…";
        UseWaitCursor = true;
        try
        {
            var svc = await ServiceAsync(email);
            var drives = await Task.Run(() => GoogleAccounts.ListDrivesAsync(svc, CancellationToken.None));
            if (version != _loadVersion) return;
            foreach (var d in drives) _driveList.Items.Add(d);
            var want = email.Equals(_settings.GoogleAccount, StringComparison.OrdinalIgnoreCase)
                ? drives.FindIndex(d => (d.Id ?? "") == _settings.GoogleDriveId) : -1;
            _driveList.SelectedIndex = want >= 0 ? want : 0;
            if (want >= 0 && _settings.GoogleFolderId.Length > 0)
            {
                _folderId = _settings.GoogleFolderId;
                _folderPath = _settings.GoogleFolderPath;
                _folderBox.Text = _folderPath;
            }
            _status.Text = drives.Count > 1 ? $"{drives.Count - 1} shared drive(s) found." : "No shared drives on this account (only My Drive).";
        }
        catch (Exception e)
        {
            if (version != _loadVersion) return;
            _status.Text = "";
            ShowError("Couldn't load drives", e);
        }
        finally
        {
            UseWaitCursor = false;
            UpdateState();
        }
    }

    private void DriveChanged()
    {
        // A new drive starts at its top folder.
        if (_driveList.SelectedItem is DriveChoice d)
        {
            _folderId = d.RootFolderId;
            _folderPath = "\\";
        }
        else _folderId = _folderPath = "";
        _folderBox.Text = _folderPath;
        UpdateState();
    }

    private async void BrowseFolder()
    {
        if (_accountList.SelectedItem is not string email || _driveList.SelectedItem is not DriveChoice drive) return;
        try
        {
            var svc = await ServiceAsync(email);
            using var picker = new DriveFolderPicker(svc, drive);
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            _folderId = picker.SelectedId;
            _folderPath = picker.SelectedPath;
            _folderBox.Text = _folderPath;
            UpdateState();
        }
        catch (Exception e) { ShowError("Couldn't browse", e); }
    }

    private void UpdateState()
    {
        bool signingIn = _signIn is not null;
        _addBtn.Enabled = signingIn || GoogleClient.IsConfigured;
        _removeBtn.Enabled = !signingIn && _accountList.SelectedItem is not null;
        _accountList.Enabled = _driveList.Enabled = !signingIn;
        _browseBtn.Enabled = !signingIn && _driveList.SelectedItem is DriveChoice;
        _okBtn.Enabled = !signingIn && _folderId.Length > 0 && _accountList.SelectedItem is not null;
    }

    private void Finish()
    {
        if (_accountList.SelectedItem is not string email || _driveList.SelectedItem is not DriveChoice drive || _folderId.Length == 0) return;
        if (_folderPath == "\\" && MessageBox.Show(this,
                $"Sync the whole drive \"{drive.Name}\"?\n\n" +
                "Yes if this drive is just for this CAD project.\n" +
                "No if the CAD files are in a folder inside it: then pick that folder with Browse….",
                "Whole drive?", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _settings.RemoteType = "google";
        _settings.GoogleAccount = email;
        _settings.GoogleDriveId = drive.Id ?? "";
        _settings.GoogleDriveName = drive.Name;
        _settings.GoogleFolderId = _folderId;
        _settings.GoogleFolderPath = _folderPath;
        DialogResult = DialogResult.OK;
    }

    private void ShowError(string title, Exception e)
    {
        var msg = e is GoogleClientMissingException or InvalidDataException ? e.Message : SyncRunner.Explain(e);
        MessageBox.Show(this, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}

/// <summary>Folder tree of one Google drive, loaded as you expand it.</summary>
internal sealed class DriveFolderPicker : Form
{
    private const string Dummy = "…";
    private readonly DriveService _svc;
    private readonly DriveChoice _drive;
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false, PathSeparator = "\\" };

    public string SelectedId { get; private set; } = "";
    public string SelectedPath { get; private set; } = "";

    public DriveFolderPicker(DriveService svc, DriveChoice drive)
    {
        _svc = svc;
        _drive = drive;
        Text = $"Choose a folder in {drive.Name}";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowIcon = false;
        ClientSize = new Size(LogicalToDeviceUnits(520), LogicalToDeviceUnits(560));

        var root = new TreeNode(drive.Name) { Tag = drive.RootFolderId };
        root.Nodes.Add(Dummy);
        _tree.Nodes.Add(root);
        _tree.BeforeExpand += async (_, e) => await LoadChildrenAsync(e.Node!);

        var ok = new Button { Text = "Choose this folder", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(150, 36) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(100, 36) };
        var newFolder = new Button { Text = "New folder…", AutoSize = true, MinimumSize = new Size(110, 36) };
        newFolder.Click += async (_, _) => await NewFolderAsync();
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange([cancel, ok, newFolder]);
        Controls.Add(_tree);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;

        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            var node = _tree.SelectedNode ?? root;
            if (node.Tag is null || node.Text == "(no folders)") node = node.Parent ?? root;
            SelectedId = (string)node.Tag!;
            SelectedPath = node == root ? "\\" : node.FullPath[root.Text.Length..];
        };
        Shown += (_, _) => { _tree.SelectedNode = root; root.Expand(); };
    }

    private async Task LoadChildrenAsync(TreeNode node, bool force = false)
    {
        if (!force && !(node.Nodes.Count == 1 && node.Nodes[0].Text == Dummy && node.Nodes[0].Tag is null)) return;
        node.Nodes.Clear();
        node.Nodes.Add(new TreeNode("Loading…") { ForeColor = Color.Gray });
        try
        {
            var folders = await Task.Run(() => GoogleAccounts.ListFoldersAsync(_svc, _drive, (string)node.Tag!, CancellationToken.None));
            node.Nodes.Clear();
            foreach (var f in folders)
            {
                var child = new TreeNode(f.Name) { Tag = f.Id, Name = f.Name };
                child.Nodes.Add(Dummy);
                node.Nodes.Add(child);
            }
            if (folders.Count == 0) node.Nodes.Add(new TreeNode("(no folders)") { ForeColor = Color.Gray, Tag = node.Tag });
        }
        catch (Exception e)
        {
            node.Nodes.Clear();
            node.Nodes.Add(Dummy);
            node.Collapse();
            MessageBox.Show(this, SyncRunner.Explain(e), "Couldn't list folders", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task NewFolderAsync()
    {
        var parent = _tree.SelectedNode ?? _tree.Nodes[0];
        if (parent.Text == "(no folders)" || parent.Text == "Loading…") parent = parent.Parent!;
        using var dlg = new TextPrompt("New folder", $"Name of the new folder inside \"{parent.Text}\":");
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var id = await Task.Run(() => GoogleAccounts.CreateFolderAsync(_svc, (string)parent.Tag!, dlg.Value, CancellationToken.None));
            await LoadChildrenAsync(parent, force: true);
            parent.Expand();
            _tree.SelectedNode = parent.Nodes.Cast<TreeNode>().FirstOrDefault(n => (string?)n.Tag == id) ?? parent;
        }
        catch (Exception e)
        {
            MessageBox.Show(this, SyncRunner.Explain(e), "Couldn't create the folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
