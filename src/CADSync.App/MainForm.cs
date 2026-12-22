using System.Diagnostics;
using CADSync.Core;

namespace CADSync.App;

/// <summary>
/// One window, FreeFileSync-style:
///   [This PC folder]  [Google Drive folder]
///   [Compare] [Sync]   summary
///   grid: file | this PC | action | Google Drive | why
/// </summary>
internal sealed class MainForm : Form
{
    // Row colours (light, so the text stays readable).
    private static readonly Color SendColor = Color.FromArgb(222, 245, 226);
    private static readonly Color ReceiveColor = Color.FromArgb(222, 236, 252);
    private static readonly Color DeleteColor = Color.FromArgb(252, 226, 226);
    private static readonly Color ConflictColor = Color.FromArgb(255, 241, 196);
    private static readonly Color Accent = Color.FromArgb(26, 115, 232);
    private static readonly Color Go = Color.FromArgb(30, 142, 62);

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly GoogleAccounts _accounts = new();
    private IRemoteStore? _remote;   // kept from Compare to Sync (Google Drive remembers file ids)
    private CompareResult? _result;
    private CancellationTokenSource? _cts;
    private bool _busy;

    private readonly TextBox _localBox = new() { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 3) };
    private readonly TextBox _driveBox = new() { Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 3), ReadOnly = true };
    private readonly Button _compareBtn = BigButton("🔍  Compare", Accent);
    private readonly Button _syncBtn = BigButton("⇄  Sync", Go);
    private readonly Label _summary = new() { AutoSize = true, Margin = new Padding(16, 14, 0, 0), Font = new Font("Segoe UI", 10.5f) };
    private readonly CheckBox _showSame = new() { Text = "Show unchanged files", AutoSize = true, Dock = DockStyle.Right, Padding = new Padding(0, 2, 10, 0) };
    private readonly DataGridView _grid = new();
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Padding = new Point(16, 6) };
    private readonly ProgressPanel _progressPanel = new();
    private readonly Dictionary<CompareRow, DataGridViewRow> _gridRows = [];
    private readonly ContextMenuStrip _rowMenu = new();
    private readonly ListView _history = new();
    private readonly ListView _historyFiles = new();
    private readonly Button _restoreBtn = new() { Text = "↺  Restore the version before this sync", AutoSize = true, MinimumSize = new Size(0, 34) };
    private readonly ToolTip _tips = new();
    private TeamPanel _teamPanel = null!;

    // Who else is syncing this team copy right now (checked every few seconds).
    private SyncPresence? _presence;
    private IRemoteStore? _presenceFor;
    private readonly System.Windows.Forms.Timer _othersTimer = new() { Interval = 8000 };
    // A full-width strip under the buttons: "🔄 Alex is syncing: 40 of 120 files".
    private readonly Label _othersLabel = new()
    {
        Dock = DockStyle.Top, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(16, 0, 8, 0), Font = new Font("Segoe UI Semibold", 10.5f), Visible = false,
    };
    private List<ActiveSync> _others = [];
    private bool _checkingOthers;
    private string _finishedWho = "";
    private bool _wantedToSync;     // Sync was refused because of them: flash the taskbar when they finish

    private bool _syncRunning, _closeWhenDone;
    private readonly TextBox _search = new() { PlaceholderText = "Search files  (Ctrl+F)", Dock = DockStyle.Left };
    private readonly System.Windows.Forms.Timer _searchTimer = new() { Interval = 200 };
    private readonly Label _shown = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray, Padding = new Padding(10, 0, 0, 0) };
    private readonly ToolStripStatusLabel _problems = new() { IsLink = true, Visible = false, LinkColor = Color.FromArgb(176, 60, 0) };
    private Team? _team;   // .cadsync\team.json on the team copy, null = no team (everyone can do everything)

    /// <summary>Who you are on the team: the Google account you sync with (teams need Google Drive).</summary>
    private string? MyEmail => _settings.UsesGoogle && _settings.GoogleAccount.Length > 0 ? Team.Normalize(_settings.GoogleAccount) : null;
    private Team? ActiveTeam => _settings.UsesGoogle ? _team : null;
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripProgressBar _progress = new() { Visible = false, Width = 260 };
    private readonly Label _hint = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 12f),
        ForeColor = Color.DimGray, Visible = false,
    };

    public MainForm()
    {
        Text = "CADSync";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        var screen = Screen.PrimaryScreen?.WorkingArea.Size ?? new Size(1600, 900);
        Size = new Size(Math.Min(1500, screen.Width * 9 / 10), Math.Min(860, screen.Height * 9 / 10));
        MinimumSize = new Size(900, 500);
        if (_settings.WindowWidth > 0)
            Size = new Size(Math.Min(_settings.WindowWidth, screen.Width), Math.Min(_settings.WindowHeight, screen.Height));
        if (_settings.WindowMaximized) WindowState = FormWindowState.Maximized;
        StartPosition = FormStartPosition.CenterScreen;
        using (var ico = typeof(MainForm).Assembly.GetManifestResourceStream("CADSync.ico"))
            Icon = ico is null ? SystemIcons.Application : new Icon(ico);

        BuildLayout();
        _localBox.Text = _settings.LocalFolder;
        _driveBox.Text = _settings.RemoteDescription;
        UpdateButtons();
        Shown += (_, _) => OnFirstShown();
        _othersTimer.Tick += async (_, _) => await RefreshOthersAsync();
        FormClosing += OnClosing;
    }

    /// <summary>Closing while a sync runs: ask first, then stop it and tell teammates we're done.</summary>
    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        var size = WindowState == FormWindowState.Normal ? Size : RestoreBounds.Size;
        (_settings.WindowWidth, _settings.WindowHeight) = (size.Width, size.Height);
        _settings.WindowMaximized = WindowState == FormWindowState.Maximized;
        SaveSettings();

        if (!_syncRunning || _cts is null || _closeWhenDone) return;   // (closing again while stopping: just close)
        if (e.CloseReason == CloseReason.WindowsShutDown)
        {
            _cts.Cancel();
            if (_presence is { } p) try { Task.Run(p.StopAsync).Wait(TimeSpan.FromSeconds(3)); } catch { }
            return;
        }
        if (MessageBox.Show(this,
                "A sync is still running. Stop it and close CADSync?\n\n" +
                "Files already synced stay synced. The rest are synced next time.",
                "CADSync", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        if (!_syncRunning || _cts is null) return;   // it finished while we asked
        // Let it stop properly (remember what was synced, write History), then close.
        e.Cancel = true;
        _closeWhenDone = true;
        _status.Text = "Stopping the sync, then closing…";
        _cts.Cancel();
    }

    // ------------------------------------------------------------------ who else is syncing

    private SyncPresence PresenceFor(IRemoteStore remote)
    {
        if (_presence is null || !ReferenceEquals(_presenceFor, remote))
        {
            _presence = new SyncPresence(remote, _settings.UserName, MyEmail, Environment.MachineName);
            _presenceFor = remote;
        }
        return _presence;
    }

    /// <summary>Look (in the background) for teammates who are syncing the same team copy.</summary>
    private async Task RefreshOthersAsync()
    {
        var remote = _remote;
        if (_checkingOthers || remote is null || _presence is { IsSyncing: true }) return;
        _checkingOthers = true;
        try
        {
            var presence = PresenceFor(remote);
            var now = await Task.Run(() => presence.OthersAsync(CancellationToken.None));
            if (!ReferenceEquals(remote, _remote)) return;   // switched folders meanwhile
            var finished = _others.Where(o => now.All(n => n.Id != o.Id)).ToList();
            _others = now;
            ShowOthers(finished);
        }
        catch (Exception) { /* offline for a moment: keep showing what we last knew */ }
        finally { _checkingOthers = false; }
    }

    private void ShowOthers(List<ActiveSync>? justFinished = null)
    {
        if (_others.Count > 0)
        {
            var first = _others[0];
            _othersLabel.Cursor = Cursors.Default;
            _othersLabel.Text = "🔄  " + first.Describe() + (_others.Count > 1 ? $"  (+{_others.Count - 1} more)" : "");
            _othersLabel.ForeColor = Color.FromArgb(138, 74, 0);
            _othersLabel.BackColor = Color.FromArgb(255, 241, 196);
            _othersLabel.Text += "   ·   Wait for them to finish before you sync.";
            _othersLabel.Visible = true;
            _tips.SetToolTip(_othersLabel, string.Join("\n", _others.Select(o =>
                $"{o.Describe()}  (started {Fmt.Time(o.StartedUtc)})")) +
                "\n\nWait until they finish, then press Compare to get their changes.");
        }
        else if (justFinished is { Count: > 0 })
        {
            _finishedWho = justFinished[0].Who;
            _othersLabel.Text = $"✓  {_finishedWho} finished syncing. Click here to compare again and get their changes.";
            _othersLabel.Cursor = Cursors.Hand;
            if (_wantedToSync) Taskbar.Flash(this);
            _wantedToSync = false;
            _othersLabel.ForeColor = Accent;
            _othersLabel.BackColor = Color.FromArgb(226, 238, 253);
            _othersLabel.Visible = true;
            _tips.SetToolTip(_othersLabel, "");
        }
        else if (_othersLabel.ForeColor != Accent) _othersLabel.Visible = false;
    }

    // ------------------------------------------------------------------ layout

    /// <summary>Scale a size in pixels for the screen's display scaling (125%, 150%, ...).</summary>
    private int S(int pixels) => LogicalToDeviceUnits(pixels);

    private static Button BigButton(string text, Color color) => new()
    {
        Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowOnly, MinimumSize = new Size(150, 44),
        Padding = new Padding(10, 0, 10, 0), FlatStyle = FlatStyle.Flat,
        BackColor = color, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 11.5f),
        Cursor = Cursors.Hand, Margin = new Padding(0, 4, 10, 4),
        FlatAppearance = { BorderSize = 0 },
    };

    private void BuildLayout()
    {
        // Folder pickers
        var folders = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(12, 10, 12, 4) };
        folders.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        folders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        folders.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        folders.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var localBrowse = new Button { Text = "Browse…", AutoSize = true, MinimumSize = new Size(90, 32) };
        var googleBtn = new Button { Text = "☁  Google Drive…", AutoSize = true, MinimumSize = new Size(90, 32), Margin = new Padding(3, 3, 0, 3) };
        var folderBtn = new Button { Text = "Folder…", AutoSize = true, MinimumSize = new Size(70, 32) };
        var driveBrowse = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        driveBrowse.Controls.AddRange([googleBtn, folderBtn]);
        new ToolTip().SetToolTip(folderBtn, "Use a folder on this PC or the network instead (e.g. Google Drive for Desktop's G: drive)");
        var openLocal = new LinkLabel { Text = "Open", AutoSize = true, Margin = new Padding(6, 9, 0, 0) };
        var openDrive = new LinkLabel { Text = "Open", AutoSize = true, Margin = new Padding(6, 9, 0, 0) };
        folders.Controls.Add(FolderLabel("💻  This PC (your working copy)"), 0, 0);
        folders.Controls.Add(_localBox, 1, 0);
        folders.Controls.Add(localBrowse, 2, 0);
        folders.Controls.Add(openLocal, 3, 0);
        folders.Controls.Add(FolderLabel("☁  Google Drive (team copy)"), 0, 1);
        folders.Controls.Add(_driveBox, 1, 1);
        folders.Controls.Add(driveBrowse, 2, 1);
        folders.Controls.Add(openDrive, 3, 1);
        localBrowse.Click += (_, _) => BrowseLocal();
        googleBtn.Click += (_, _) => ConnectGoogle();
        folderBtn.Click += (_, _) => BrowseDriveFolder();
        openLocal.LinkClicked += (_, _) => OpenFolder(_localBox.Text);
        openDrive.LinkClicked += (_, _) => OpenRemote();
        _localBox.Leave += (_, _) => FoldersChanged();

        // Action bar
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(12, 4, 0, 8), WrapContents = false };
        var barRight = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, Padding = new Padding(0, 4, 12, 8), WrapContents = false };
        var barRow = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        barRow.Controls.Add(bar);
        barRow.Controls.Add(barRight);
        var settingsBtn = new Button { Text = "⚙  Settings", AutoSize = true, MinimumSize = new Size(100, 36), Margin = new Padding(16, 8, 0, 0) };
        var helpBtn = new Button { Text = "❓  Help", AutoSize = true, MinimumSize = new Size(90, 36), Margin = new Padding(8, 8, 0, 0) };
        bar.Controls.AddRange([_compareBtn, _syncBtn, _summary]);
        barRight.Controls.AddRange([settingsBtn, helpBtn]);
        helpBtn.Click += (_, _) => ShowHelp();
        KeyPreview = true;
        KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.F1) { e.Handled = true; ShowHelp(); }
            else if (e.KeyCode == Keys.F5) { e.Handled = true; await CompareAsync(); }
            else if (e is { Control: true, KeyCode: Keys.F }) { e.Handled = e.SuppressKeyPress = true; _tabs.SelectedIndex = 0; _search.Focus(); _search.SelectAll(); }
            else if (e.KeyCode == Keys.Escape && _search.Focused) { e.Handled = e.SuppressKeyPress = true; _search.Clear(); }
        };
        _tips.SetToolTip(_compareBtn, "See what changed on this PC and on the team copy (F5). Nothing is copied yet.");
        _tips.SetToolTip(_syncBtn, "Do everything shown in the Action column");
        _othersLabel.Click += async (_, _) => { if (_othersLabel.ForeColor == Accent) await CompareAsync(); };
        _search.TextChanged += (_, _) => { _searchTimer.Stop(); _searchTimer.Start(); };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); if (!_busy) FillGrid(); };
        _problems.Click += (_, _) => ShowProblems();
        _compareBtn.Click += async (_, _) => await CompareAsync();
        _syncBtn.Click += async (_, _) => await SyncOrStopAsync();
        _showSame.CheckedChanged += (_, _) => FillGrid();
        settingsBtn.Click += (_, _) => OpenSettings();

        // Files tab
        SetUpGrid();
        var filesPage = new TabPage("Files");
        filesPage.Controls.Add(_grid);
        filesPage.Controls.Add(_hint);
        var filterBar = new Panel { Dock = DockStyle.Top, Padding = new Padding(6, 4, 6, 2), Height = S(34) };
        _search.Width = S(260);
        filterBar.Controls.Add(_shown);
        filterBar.Controls.Add(_search);
        filterBar.Controls.Add(_showSame);
        filesPage.Controls.Add(filterBar);
        filesPage.Controls.Add(_progressPanel);
        var footer = new Panel { Dock = DockStyle.Bottom, Height = Font.Height + 12 };
        footer.Controls.Add(new Label
        {
            Dock = DockStyle.Fill, ForeColor = Color.DimGray, Padding = new Padding(6, 4, 0, 0), AutoEllipsis = true,
            Text = "Click the Action of a file (or right-click several) to change what happens to it. Double-click opens the file's folder.",
        });
        filesPage.Controls.Add(footer);

        // History tab
        var historyPage = new TabPage("History (who sent what)");
        historyPage.Controls.Add(BuildHistory());

        // Team tab
        var teamPage = new TabPage("Team");
        _teamPanel = new TeamPanel(_settings, RemoteAsync, team => { _team = team; ApplyTeam(); });
        teamPage.Controls.Add(_teamPanel);

        var tabs = _tabs;
        tabs.TabPages.Add(filesPage);
        tabs.TabPages.Add(historyPage);
        tabs.TabPages.Add(teamPage);
        tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (tabs.SelectedTab == historyPage) LoadHistory();
            else if (tabs.SelectedTab == teamPage && !_busy) await _teamPanel.LoadAsync();
        };

        // No sizing grip: with it, the spring label no longer fits once the progress bar hides, and
        // WinForms then drops the label completely (the "Synced N files" message never showed).
        var statusStrip = new StatusStrip { SizingGrip = false };
        statusStrip.Items.Add(_status);
        statusStrip.Items.Add(_problems);
        statusStrip.Items.Add(_progress);

        Controls.Add(tabs);
        _othersLabel.Height = Font.Height + 14;
        Controls.Add(_othersLabel);   // docked below the buttons
        Controls.Add(barRow);
        Controls.Add(folders);
        Controls.Add(statusStrip);
    }

    private static Label FolderLabel(string text) => new()
    {
        Text = text, AutoSize = true, Margin = new Padding(0, 9, 10, 0), Font = new Font("Segoe UI Semibold", 10f),
    };

    private void SetUpGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = _grid.AllowUserToDeleteRows = _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = true;
        _grid.BackgroundColor = SystemColors.Window;
        _grid.BorderStyle = BorderStyle.None;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _grid.GridColor = Color.FromArgb(235, 235, 235);
        _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        _grid.RowTemplate.Height = Font.Height + 12;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        _grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(0, 6, 0, 6);
        _grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI Semibold", 10f);
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(245, 246, 248);
        _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(204, 228, 255);
        _grid.DefaultCellStyle.SelectionForeColor = Color.Black;

        // Every column except File is sized to its content after the list is filled (FitColumns);
        // File takes the rest of the width. (Sizing on every added row froze the window for big lists.)
        DataGridViewTextBoxColumn Col(string name, string header, int width, bool fill = false,
            DataGridViewContentAlignment align = DataGridViewContentAlignment.MiddleLeft) => new()
        {
            Name = name, HeaderText = header, Width = width,
            AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
            DefaultCellStyle = { Alignment = align }, SortMode = DataGridViewColumnSortMode.Automatic,
        };
        _grid.Columns.Add(Col("file", "File", 260, fill: true));
        _grid.Columns.Add(Col("lsize", "PC size", 95, align: DataGridViewContentAlignment.MiddleRight));
        _grid.Columns.Add(Col("ltime", "PC modified", 155));
        var action = Col("action", "Action  ▾", 205);
        action.DefaultCellStyle.Font = new Font("Segoe UI Semibold", 10f);
        _grid.Columns.Add(action);
        _grid.Columns.Add(Col("rsize", "Drive size", 95, align: DataGridViewContentAlignment.MiddleRight));
        _grid.Columns.Add(Col("rtime", "Drive modified", 155));
        _grid.Columns.Add(Col("why", "Why", 185));
        _grid.Columns["file"]!.MinimumWidth = S(220);

        _grid.CellClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "action" && !_busy)
            {
                if (!_grid.Rows[e.RowIndex].Selected)
                {
                    _grid.ClearSelection();
                    _grid.Rows[e.RowIndex].Selected = true;
                }
                ShowRowMenu(Cursor.Position);
            }
        };
        _grid.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && !_grid.Rows[e.RowIndex].Selected)
            {
                _grid.ClearSelection();
                _grid.Rows[e.RowIndex].Selected = true;
            }
        };
        _grid.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && !_busy && _grid.SelectedRows.Count > 0) ShowRowMenu(Cursor.Position);
        };
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _grid.Rows[e.RowIndex].Tag is CompareRow row) RevealFile(row);
        };
    }

    private Control BuildHistory()
    {
        foreach (var lv in new[] { _history, _historyFiles })
        {
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HideSelection = false;
            lv.BorderStyle = BorderStyle.None;
        }
        _history.MultiSelect = false;
        _history.Columns.Add("When", S(150));
        _history.Columns.Add("Who", S(130));
        _history.Columns.Add("What they changed", S(520));
        _history.Columns.Add("Files", S(60), HorizontalAlignment.Right);
        _historyFiles.Columns.Add("Change", S(90));
        _historyFiles.Columns.Add("File", S(520));
        _historyFiles.Columns.Add("Size", S(90), HorizontalAlignment.Right);
        _history.SelectedIndexChanged += (_, _) => ShowHistoryEntry();

        var restore = _restoreBtn;
        var reveal = new Button { Text = "Save old version as…", AutoSize = true, MinimumSize = new Size(0, 34) };
        restore.Click += (_, _) => RestoreFromHistory();
        reveal.Click += (_, _) => SaveOldVersion();
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(4) };
        buttons.Controls.AddRange([restore, reveal]);

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_historyFiles);
        right.Controls.Add(buttons);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 320 };
        split.Panel1.Controls.Add(_history);
        split.Panel2.Controls.Add(right);
        return split;
    }

    // ------------------------------------------------------------------ startup & folders

    private async void OnFirstShown()
    {
        if (string.IsNullOrWhiteSpace(_settings.UserName))
        {
            using var dlg = new TextPrompt("Welcome to CADSync",
                "What's your name? It's shown in History so the team knows who synced what.",
                Environment.UserName, okText: "Continue");
            if (dlg.ShowDialog(this) == DialogResult.OK) _settings.UserName = dlg.Value;
            else _settings.UserName = Environment.UserName;
            SaveSettings();
        }
        _othersTimer.Start();
        if (FoldersReady(quiet: true)) await CompareAsync();
        else
        {
            ShowHint("1.  Choose your folder on this PC.\n2.  Click \"Google Drive…\" to sign in and pick the team's folder.\n3.  Press Compare.\n\nNew to CADSync? Click ❓ Help (or press F1) for the manual.");
        }
    }

    private void BrowseLocal()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose your working folder on this PC (your Inventor project folder)",
            UseDescriptionForTitle = true, ShowNewFolderButton = true,
            InitialDirectory = Directory.Exists(_localBox.Text) ? _localBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _localBox.Text = dlg.SelectedPath;
            FoldersChanged();
        }
    }

    private void ConnectGoogle()
    {
        using var dlg = new GoogleDriveDialog(_settings, _accounts);
        if (dlg.ShowDialog(this) == DialogResult.OK) RemoteChanged();
    }

    private void BrowseDriveFolder()
    {
        var start = !_settings.UsesGoogle && Directory.Exists(_settings.DriveFolder) ? _settings.DriveFolder : DriveDesktop.BestStartFolder();
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose the team's shared folder (on this PC, the network, or Google Drive for Desktop's drive)",
            UseDescriptionForTitle = true, ShowNewFolderButton = true,
            InitialDirectory = start ?? "",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _settings.RemoteType = "folder";
        _settings.DriveFolder = dlg.SelectedPath;
        RemoteChanged();
    }

    private void RemoteChanged()
    {
        _driveBox.Text = _settings.RemoteDescription;
        _remote = null;
        _team = null;
        _others = [];
        _othersLabel.Visible = false;
        SaveSettings();
        _result = null;
        FillGrid();
        _history.Items.Clear();
        _historyFiles.Items.Clear();
        if (FoldersReady(quiet: true)) _ = CompareAsync();
    }

    private void FoldersChanged()
    {
        var l = _localBox.Text.Trim();
        if (l == _settings.LocalFolder) return;
        _settings.LocalFolder = l;
        SaveSettings();
        _result = null;
        FillGrid();
        if (FoldersReady(quiet: true)) _ = CompareAsync();
    }

    private bool FoldersReady(bool quiet)
    {
        string? problem = null;
        var l = _settings.LocalFolder;
        if (l.Length == 0 || !_settings.RemoteChosen)
            problem = "Choose your folder on this PC, and click \"Google Drive…\" to pick the team's folder.";
        else if (!Directory.Exists(l)) problem = $"Your folder doesn't exist:\n{l}";
        else if (_settings.UsesGoogle)
        {
            if (!GoogleClient.IsConfigured) problem = new GoogleClientMissingException().Message;
        }
        else
        {
            var d = _settings.DriveFolder;
            if (!Directory.Exists(d)) problem = $"The team folder isn't available:\n{d}";
            else
            {
                var lf = Path.GetFullPath(l).TrimEnd('\\') + "\\";
                var df = Path.GetFullPath(d).TrimEnd('\\') + "\\";
                if (lf.StartsWith(df, StringComparison.OrdinalIgnoreCase) || df.StartsWith(lf, StringComparison.OrdinalIgnoreCase))
                    problem = "The two folders must be separate (one can't be inside the other).";
            }
        }
        if (problem is not null && !quiet) MessageBox.Show(this, problem, "CADSync", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return problem is null;
    }

    /// <summary>The team copy as set in Settings. Signing in to Google may open the browser.</summary>
    private async Task<IRemoteStore> RemoteAsync(CancellationToken ct)
    {
        if (_remote is not null) return _remote;
        if (_settings.UsesGoogle)
        {
            var svc = await Task.Run(() => _accounts.ServiceAsync(_settings.GoogleAccount, ct), ct);
            _remote = new GoogleDriveRemote(svc, _settings.GoogleDriveId.Length > 0 ? _settings.GoogleDriveId : null,
                _settings.GoogleFolderId, _settings.RemoteDescription);
        }
        else _remote = new FolderRemote(_settings.DriveFolder);
        return _remote;
    }

    private static string Explain(Exception e) =>
        e is GoogleClientMissingException or InvalidOperationException or InvalidDataException ? e.Message : SyncRunner.Explain(e);

    private void SaveSettings()
    {
        try { _settings.Save(); }
        catch (IOException e) { _status.Text = "Couldn't save settings: " + e.Message; }
    }

    private void OpenSettings()
    {
        using var dlg = new SettingsDialog(_settings);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            SaveSettings();
            _presence = null;   // your name may have changed
            if (FoldersReady(quiet: true)) _ = CompareAsync();
        }
    }

    // ------------------------------------------------------------------ compare

    private async Task CompareAsync()
    {
        if (_busy) return;
        _settings.LocalFolder = _localBox.Text.Trim();
        SaveSettings();
        if (!FoldersReady(quiet: false)) return;

        _cts = new CancellationTokenSource();
        _syncBtn.Text = "■  Stop";
        SetBusy(true, _settings.UsesGoogle ? "Comparing… (reading your folder and Google Drive)" : "Comparing… (reading both folders)");
        string local = _settings.LocalFolder;
        var filter = _settings.Filter();
        var token = _cts.Token;
        _progressPanel.StartCompare(_settings.UsesGoogle ? "Connecting to Google Drive…" : "Reading both folders…");
        Taskbar.Set(this, Taskbar.State.Busy);
        string? hint = null;
        var phase = new Progress<string>(_progressPanel.SetPhase);
        try
        {
            var remote = await RemoteAsync(token);
            if (remote is GoogleDriveRemote g) g.ScanStatus = phase;
            _result = await Task.Run(() => Comparer.CompareAsync(local, remote, filter, SyncDatabase.Load(local, remote.Identity), token, phase));
            try { _team = Team.TryParse(await Task.Run(() => remote.ReadTeamFileAsync(token))); }
            catch (Exception e) when (e is not OperationCanceledException) { /* keep the last known team */ }
            TeamRules.Apply(ActiveTeam, MyEmail, _result.Rows);
            _status.Text = $"Compared at {DateTime.Now:HH:mm:ss} in {ProgressPanel.Clock(_progressPanel.Elapsed)}: {_result.Rows.Count} files checked.";
            // Reachable again: send History entries left over from a sync that lost the internet.
            if (TeamRules.CanSync(ActiveTeam, MyEmail))
                _ = Task.Run(() => new HistoryOutbox(local, remote.Identity).SendAsync(remote));
            if (!TeamRules.CanSync(ActiveTeam, MyEmail))
                _status.Text = $"You ({MyEmail}) aren't on this folder's CADSync team, so you can't sync. Ask the team leader to add you (Team tab).";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _result = null;
            _status.Text = "Compare stopped.";
            hint = "Compare was stopped. Press Compare to see what changed.";
        }
        catch (Exception e) when (SyncRunner.IsConnectionProblem(e))
        {
            _result = null;
            _status.Text = "No connection to Google Drive.";
            hint = NoInternet;
        }
        catch (Exception e)
        {
            _result = null;
            _remote = null;
            hint = "Couldn't compare: " + Explain(e);
            MessageBox.Show(this, Explain(e), "Couldn't compare", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _status.Text = "Compare failed.";
        }
        finally
        {
            _progressPanel.Finish();
            _cts.Dispose();
            _cts = null;
            _syncBtn.Text = "⇄  Sync";
            SetBusy(false);
            Taskbar.Set(this, Taskbar.State.None);
        }
        FillGrid();
        ApplyTeam();
        if (hint is not null) ShowHint(hint);
        if (_othersLabel.ForeColor == Accent) _othersLabel.Visible = false;   // "X finished": you just compared
        await RefreshOthersAsync();
    }

    private const string NoInternet = "Can't reach Google Drive.\n\nCheck your internet connection, then press Compare.\nYour files on this PC are fine.";

    /// <summary>Everything Compare couldn't handle (two files with the same name, unreadable files...).</summary>
    private void ShowProblems()
    {
        if (_result is not { Errors.Count: > 0 } r) return;
        MessageBox.Show(this, string.Join("\n\n", r.Errors.Take(12).Select(e => "• " + e)) +
            (r.Errors.Count > 12 ? $"\n\n…and {r.Errors.Count - 12} more" : ""),
            $"{r.Errors.Count} problem{(r.Errors.Count == 1 ? "" : "s")} found while comparing", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void FillGrid()
    {
        int problems = _result?.Errors.Count ?? 0;
        _problems.Visible = problems > 0;
        _problems.Text = $"⚠ {problems} problem{(problems == 1 ? "" : "s")} (click to see)";
        _shown.Text = "";
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        _gridRows.Clear();
        if (_result is null)
        {
            _summary.Text = "";
            _grid.ResumeLayout();
            UpdateButtons();
            return;
        }
        // Search: every word must be somewhere in the path.
        var words = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var listed = _result.Rows.Where(r => _showSame.Checked || r.Change != ChangeKind.Same).ToList();
        var rows = listed
            .Where(r => words.All(w => r.RelativePath.Contains(w, StringComparison.OrdinalIgnoreCase)))
            // Conflicts first, then by folder/name.
            .OrderBy(r => r.IsConflict ? 0 : 1).ThenBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase);
        var built = new List<DataGridViewRow>();
        foreach (var row in rows)
        {
            var gr = new DataGridViewRow();
            gr.CreateCells(_grid, row.RelativePath,
                row.Local is null ? "" : Fmt.Size(row.Local.Size), row.Local is null ? "—" : Fmt.Time(row.Local.ModifiedUtc),
                "", row.Remote is null ? "" : Fmt.Size(row.Remote.Size), row.Remote is null ? "—" : Fmt.Time(row.Remote.ModifiedUtc),
                row.Suggested == SyncAction.DeleteOnDrive && !TeamRules.CanDeleteOnDrive(ActiveTeam, MyEmail)
                    ? "🔒 Deleted here (only admins delete on Drive)" : Fmt.Describe(row.Change));
            gr.Height = _grid.RowTemplate.Height;
            gr.Tag = row;
            built.Add(gr);
        }
        // Adding all rows at once is much faster than one by one. Cells can only be found
        // by column name once the row is in the grid, so styling comes after.
        _grid.Rows.AddRange([.. built]);
        foreach (DataGridViewRow gr in _grid.Rows)
        {
            _gridRows[(CompareRow)gr.Tag!] = gr;
            StyleRow(gr);
        }
        FitColumns();
        _grid.ResumeLayout();
        _grid.ClearSelection();

        if (words.Length > 0)
            _shown.Text = $"Showing {_grid.Rows.Count} of {listed.Count}. Sync still does all of them.";
        if (_grid.Rows.Count == 0 && listed.Count > 0)
            ShowHint($"No files match \"{_search.Text.Trim()}\".");
        else if (_grid.Rows.Count == 0)
            ShowHint(_result.Rows.Count == 0 ? "Both sides are empty." : "✓  Everything is in sync. Nothing to do.");
        else
            _hint.Visible = false;
        UpdateSummary();
        UpdateButtons();
    }

    /// <summary>Size the columns to their contents once (the longest Action text is included, so ticks fit).</summary>
    private void FitColumns()
    {
        foreach (DataGridViewColumn c in _grid.Columns)
        {
            if (c.AutoSizeMode == DataGridViewAutoSizeColumnMode.Fill) continue;
            _grid.AutoResizeColumn(c.Index, DataGridViewAutoSizeColumnMode.AllCells);
            if (c.Name == "action")
                c.Width = Math.Max(c.Width, TextRenderer.MeasureText("⏳  ✕ Deleting on this PC…", c.DefaultCellStyle.Font ?? Font).Width + S(16));
        }
    }

    private void ShowHint(string text)
    {
        _hint.Text = text;
        _hint.Visible = true;
        _hint.BringToFront();
    }

    private static void StyleRow(DataGridViewRow gr)
    {
        var row = (CompareRow)gr.Tag!;
        gr.Cells["action"].Value = row.IsConflict && row.Action == SyncAction.Skip
            ? "⚠  Choose…"
            : Fmt.Describe(row.Action);
        var back = row.Action switch
        {
            _ when row.IsConflict && row.Action == SyncAction.Skip => ConflictColor,
            SyncAction.Send => SendColor,
            SyncAction.Receive => ReceiveColor,
            SyncAction.DeleteHere or SyncAction.DeleteOnDrive => DeleteColor,
            _ => SystemColors.Window,
        };
        gr.DefaultCellStyle.BackColor = back;
        gr.DefaultCellStyle.ForeColor = row.Action is SyncAction.Skip or SyncAction.Nothing && !row.IsConflict
            ? Color.Gray : Color.Black;
        gr.Cells["action"].ToolTipText = row.IsConflict
            ? $"Changed on both sides. Click to choose. Suggested: {Fmt.Describe(row.Suggested)}"
            : "Click to change";
    }

    private void UpdateSummary()
    {
        if (_result is null) { _summary.Text = ""; return; }
        if (!TeamRules.CanSync(ActiveTeam, MyEmail))
        {
            _summary.Text = "🔒 You're not on this team yet. Ask the leader to add " + MyEmail;
            _summary.ForeColor = Color.Firebrick;
            return;
        }
        int send = _result.Count(SyncAction.Send), get = _result.Count(SyncAction.Receive);
        int del = _result.Count(SyncAction.DeleteHere) + _result.Count(SyncAction.DeleteOnDrive);
        int conflicts = _result.Conflicts;
        var parts = new List<string>();
        if (send > 0) parts.Add($"→ {send} send");
        if (get > 0) parts.Add($"← {get} get");
        if (del > 0) parts.Add($"✕ {del} delete");
        if (conflicts > 0) parts.Add($"⚠ {conflicts} to choose");
        if (parts.Count == 0) { _summary.Text = "✓ In sync"; _summary.ForeColor = Go; return; }
        var bytes = _result.BytesToCopy;
        int total = _result.Pending.Count();
        _summary.Text = (total > 0 ? $"{total} file{(total == 1 ? "" : "s")} to sync:   " : "")
            + string.Join("   ", parts) + (bytes > 0 ? $"   ({Fmt.Size(bytes)})" : "");
        _summary.ForeColor = conflicts > 0 ? Color.FromArgb(176, 96, 0) : Color.Black;
    }

    private void UpdateButtons()
    {
        _compareBtn.Enabled = !_busy;
        bool canSync = _result is not null && _result.Pending.Any() && TeamRules.CanSync(ActiveTeam, MyEmail);
        _syncBtn.Enabled = _busy ? _cts is not null : canSync;
        _syncBtn.BackColor = _syncBtn.Enabled ? (_cts is not null ? Color.FromArgb(200, 60, 60) : Go) : Color.Silver;
        _compareBtn.BackColor = _compareBtn.Enabled ? Accent : Color.Silver;
        _localBox.Enabled = _search.Enabled = _showSame.Enabled = !_busy;
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = busy;
        UseWaitCursor = busy && _cts is null;
        _progress.Visible = busy;
        _progress.Style = _cts is null ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        if (message is not null) _status.Text = message;
        UpdateButtons();
    }

    // ------------------------------------------------------------------ choosing actions

    private void ShowRowMenu(Point screen)
    {
        var selected = _grid.SelectedRows.Cast<DataGridViewRow>().Select(r => (CompareRow)r.Tag!).ToList();
        if (selected.Count == 0) return;
        _rowMenu.Items.Clear();
        var header = selected.Count == 1 ? Path.GetFileName(selected[0].RelativePath) : $"{selected.Count} files";
        _rowMenu.Items.Add(new ToolStripMenuItem(header) { Enabled = false });
        _rowMenu.Items.Add(new ToolStripSeparator());

        foreach (var action in new[] { SyncAction.Send, SyncAction.Receive, SyncAction.DeleteOnDrive, SyncAction.DeleteHere, SyncAction.Skip })
        {
            if (!TeamRules.Allowed(ActiveTeam, MyEmail, action)) continue;   // e.g. members can't delete on Drive
            var applicable = selected.Where(r => r.PossibleActions.Contains(action)).ToList();
            if (applicable.Count == 0) continue;
            var label = Fmt.Describe(action) + (applicable.Count < selected.Count ? $"  ({applicable.Count} of {selected.Count})" : "");
            _rowMenu.Items.Add(label, null, (_, _) => SetActions(applicable, _ => action));
        }
        _rowMenu.Items.Add(new ToolStripSeparator());
        if (selected.Any(r => r.IsConflict))
            _rowMenu.Items.Add("Keep the newer copy", null, (_, _) => SetActions(selected.Where(r => r.IsConflict), r => r.NewerSide()));
        _rowMenu.Items.Add("↺  Back to CADSync's choice", null, (_, _) =>
        {
            foreach (var r in selected) r.Action = r.IsConflict ? SyncAction.Skip : r.Suggested;
            TeamRules.Apply(ActiveTeam, MyEmail, selected);
            SetActions([], r => r.Action);
        });
        if (!TeamRules.CanDeleteOnDrive(ActiveTeam, MyEmail) && selected.Any(r => r.Suggested == SyncAction.DeleteOnDrive))
            _rowMenu.Items.Add(new ToolStripMenuItem("🔒 Only admins can delete files on Drive") { Enabled = false });
        _rowMenu.Items.Add(new ToolStripSeparator());
        if (selected.Count == 1)
        {
            _rowMenu.Items.Add("Show in Explorer (this PC)", null, (_, _) => RevealFile(selected[0]));
            _rowMenu.Items.Add(_settings.UsesGoogle ? "Open the Google Drive folder in the browser" : "Show in Explorer (team folder)",
                null, (_, _) => RevealFile(selected[0], drive: true));
        }
        _rowMenu.Show(screen);
    }

    private void SetActions(IEnumerable<CompareRow> rows, Func<CompareRow, SyncAction> pick)
    {
        foreach (var r in rows) r.Action = pick(r);
        foreach (DataGridViewRow gr in _grid.Rows) StyleRow(gr);
        UpdateSummary();
        UpdateButtons();
    }

    // ------------------------------------------------------------------ sync

    private async Task SyncOrStopAsync()
    {
        if (_cts is not null) { _cts.Cancel(); _status.Text = "Stopping…"; return; }
        if (_result is null || _busy) return;
        if (!TeamRules.CanSync(ActiveTeam, MyEmail)) return;
        var pending = _result.Pending.ToList();
        if (pending.Count == 0) return;

        // A teammate synced after you pressed Compare: the list is out of date.
        if (_othersLabel.Visible && _othersLabel.ForeColor == Accent)
        {
            if (MessageBox.Show(this,
                    $"{_finishedWho} synced after you pressed Compare, so this list may be out of date.\n\n" +
                    "Compare again now? (Recommended. Choose No to sync anyway: files they changed are skipped safely.)",
                    "Compare again?", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                await CompareAsync();
                return;
            }
            _othersLabel.Visible = false;
        }

        // Confirmations
        int conflicts = _result.Conflicts;
        if (conflicts > 0 && MessageBox.Show(this,
                $"{conflicts} file(s) were changed on BOTH this PC and the team copy and will be skipped.\n\n" +
                "To include them, click their Action and choose which copy to keep.\n\nSync the rest now?",
                "Conflicts", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

        int deletes = pending.Count(r => r.Action is SyncAction.DeleteHere or SyncAction.DeleteOnDrive);
        if (deletes >= 10 && deletes * 2 >= _result.Rows.Count && MessageBox.Show(this,
                $"This will delete {deletes} files. That's a lot. Did you pick the right folders?\n\n" +
                (_settings.UsesGoogle ? "(Files deleted on Google Drive go to its Bin for 30 days.)" : "(Deleted files are kept in .cadsync\\versions for a while.)") + "\n\nContinue?",
                "Many deletions", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        string? message = null;
        bool sendsToDrive = pending.Any(r => r.Action is SyncAction.Send or SyncAction.DeleteOnDrive);
        if (sendsToDrive && _settings.AskForMessage)
        {
            using var dlg = new TextPrompt("Sync",
                "What did you change? (optional: teammates see this in History)", multiline: true,
                okText: "Sync now", allowEmpty: true, placeholder: "e.g. Widened intake bracket for the new roller");
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            message = dlg.Value;
        }

        _cts = new CancellationTokenSource();
        _syncBtn.Text = "■  Stop";
        _syncRunning = true;
        SetBusy(true, "Syncing…");
        Taskbar.Set(this, Taskbar.State.Normal);
        bool offline = false;
        _progress.Maximum = 1000;
        _progressPanel.StartSync(pending.Count, pending.Sum(r => r.BytesToCopy));
        // Several files are in flight at once: tick each one off in the list as it finishes.
        var active = new List<CompareRow>();                                   // started, not finished (oldest first)
        var finished = new HashSet<CompareRow>();
        var inFlightBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var finishedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SyncPresence? presence = null;
        List<ActiveSync>? busyWith = null;
        var progress = new Progress<SyncProgress>(p =>
        {
            presence?.Report(p.Done, p.Total);
            if (p.Row is { } row)
            {
                switch (p.State)
                {
                    case RowState.Started when !finished.Contains(row):
                        active.Add(row);
                        MarkRow(row, "⏳  " + Verb(row.Action) + "…", failed: false, current: true);
                        break;
                    case RowState.Done or RowState.Failed:
                        finished.Add(row);
                        finishedPaths.Add(row.RelativePath);
                        active.Remove(row);
                        inFlightBytes.Remove(row.RelativePath);
                        MarkRow(row, p.State == RowState.Failed ? "✕  Failed" : "✓  Done", p.State == RowState.Failed);
                        break;
                }
            }
            string label = active.Count switch
            {
                0 => "",
                1 => $"{Verb(active[0].Action)}  {active[0].RelativePath}",
                _ => $"{Verb(active[0].Action)}  {active[0].RelativePath}   (+{active.Count - 1} more at the same time)",
            };
            _progressPanel.CurrentFileBytes = inFlightBytes.Values.Sum();
            _progressPanel.ShowProgress(p, label);
            _progress.Value = p.Total == 0 ? 1000 : Math.Min(1000, 1000 * p.Done / p.Total);
            Taskbar.Progress(this, _progress.Value, 1000);
            _status.Text = p.Done < p.Total ? $"Syncing… {p.Total - p.Done} file(s) left" : "Finishing…";
        });
        var bytesNow = new Progress<(string Path, long Bytes)>(b =>
        {
            if (finishedPaths.Contains(b.Path)) return;   // a late report for a file that's already done
            inFlightBytes[b.Path] = b.Bytes;
            _progressPanel.CurrentFileBytes = inFlightBytes.Values.Sum();
        });

        var paused = new Progress<SyncPause?>(p =>
        {
            if (!_syncRunning) return;   // a late report
            offline = p is { Offline: true };
            if (p is null) _progressPanel.SetPaused(null);
            else if (p.Offline)
                _progressPanel.SetPaused("Waiting for internet…", "Can't reach the team copy. The sync goes on by itself when the connection is back.");
            else
                _progressPanel.SetPaused("Waiting for a teammate…", $"{p.Others[0].Describe()}. They started while you were offline. Your sync goes on when they finish.");
            Taskbar.Set(this, p is null ? Taskbar.State.Normal : Taskbar.State.Paused);
            _status.Text = p is null ? "Syncing…" : offline ? "Paused: no internet." : "Paused: a teammate is syncing.";
        });

        var rows = _result.Rows;
        var token = _cts.Token;
        SyncReport? report = null;
        try
        {
            var remote = await RemoteAsync(token);
            if (remote is GoogleDriveRemote g) g.TransferProgress = bytesNow;

            // Only one person syncs a team copy at a time; everyone else sees who it is.
            _progressPanel.SetPhase("Checking that nobody else is syncing right now…");
            var p = PresenceFor(remote);
            try { busyWith = await Task.Run(() => p.TryStartAsync(pending.Count, token)); }
            catch (Exception e) when (!token.IsCancellationRequested && !SyncRunner.IsConnectionProblem(e))
            {
                // Can't leave the "syncing" note (e.g. view-only access): sync anyway, each file is still re-checked.
                busyWith = [];
            }
            if (busyWith.Count == 0)
            {
                presence = p;
                _progressPanel.SetPhase("");
                var runner = new SyncRunner(_settings.LocalFolder, remote,
                    SyncDatabase.Load(_settings.LocalFolder, remote.Identity), _settings.UserName, MyEmail)
                { KeepVersionsDays = _settings.KeepVersionsDays, Presence = p.IsSyncing ? p : null, PauseStatus = paused };
                report = await Task.Run(() => runner.RunAsync(rows, message, progress, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _status.Text = "Sync stopped."; }
        catch (Exception e)
        {
            MessageBox.Show(this, Explain(e), "Sync failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (presence is not null) await presence.StopAsync();
            _progressPanel.Finish();
            _cts.Dispose();
            _cts = null;
            _syncBtn.Text = "⇄  Sync";
            _syncRunning = false;
            SetBusy(false);
            Taskbar.Set(this, Taskbar.State.None);
        }
        if (_closeWhenDone) { Close(); return; }

        if (busyWith is { Count: > 0 })
        {
            _others = busyWith;
            _wantedToSync = true;
            ShowOthers();
            _status.Text = "Not synced: " + busyWith[0].Describe() + " right now.";
            MessageBox.Show(this,
                $"{busyWith[0].Describe()} right now.\n\n" +
                "To keep the team copy safe, only one person syncs at a time. When they finish " +
                "(the yellow strip under the buttons turns blue), click it to compare again, then Sync.\n\n" +
                "If their CADSync crashed or lost internet, this clears by itself about two minutes later.",
                "Someone else is syncing", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var took = ProgressPanel.Clock(_progressPanel.Elapsed);
        Taskbar.Flash(this);   // done, in case you were doing something else
        if (report is not null) ShowReport(report, took);
        if (offline)
        {
            // Stopped while there was no internet: comparing can't work now.
            _result = null;
            FillGrid();
            ShowHint(NoInternet);
        }
        else await CompareAsync();
        if (report is not null)
            _status.Text = $"✓ Synced {report.Done.Count} file(s) in {took} at {DateTime.Now:HH:mm}"
                + (report.Failed.Count > 0 ? $"   ·   ⚠ {report.Failed.Count} failed" : "")
                + (report.Cancelled ? "   ·   stopped early" : "")
                + (report.HistoryWaiting ? "   ·   the History entry is sent when you're back online" : "") + ".";
    }

    private static string Verb(SyncAction a) => a switch
    {
        SyncAction.Send => "→ Sending",
        SyncAction.Receive => "← Getting",
        SyncAction.DeleteOnDrive => "✕ Deleting on Drive",
        SyncAction.DeleteHere => "✕ Deleting on this PC",
        _ => "",
    };

    /// <summary>Show a file's progress in the list: ⏳ while working, ✓ when done.</summary>
    private void MarkRow(CompareRow row, string text, bool failed, bool current = false)
    {
        if (!_gridRows.TryGetValue(row, out var gr)) return;
        gr.Cells["action"].Value = text;
        if (current)
        {
            gr.DefaultCellStyle.BackColor = Color.FromArgb(255, 249, 219);
            try { _grid.FirstDisplayedScrollingRowIndex = Math.Max(0, gr.Index - 3); } catch (InvalidOperationException) { }
        }
        else
        {
            gr.DefaultCellStyle.BackColor = failed ? DeleteColor : Color.FromArgb(240, 240, 240);
            gr.DefaultCellStyle.ForeColor = failed ? Color.DarkRed : Color.Gray;
        }
    }

    /// <summary>Show what the team allows you to do (called when the team list changes).</summary>
    private void ApplyTeam()
    {
        bool canRestore = TeamRules.CanRestore(ActiveTeam, MyEmail);
        _restoreBtn.Text = canRestore ? "↺  Restore the version before this sync" : "🔒  Restore (admins only)";
        _tips.SetToolTip(_restoreBtn, canRestore
            ? "Put the selected file's older version back in your folder, then Sync sends it to everyone"
            : "Only team admins and leaders can restore old versions");
        var team = ActiveTeam;
        Text = team is null ? "CADSync" : $"CADSync  ·  {team.Name}  ·  {TeamRules.Describe(team.RoleOf(MyEmail))}";
        if (_result is not null && TeamRules.Apply(team, MyEmail, _result.Rows) > 0) FillGrid();
        else { UpdateSummary(); UpdateButtons(); }
    }

    private void ShowHelp()
    {
        var open = Application.OpenForms.OfType<HelpForm>().FirstOrDefault();
        if (open is not null) { open.Activate(); return; }
        new HelpForm().Show(this);
    }

    private void ShowReport(SyncReport report, string took)
    {
        var done = $"Synced {report.Done.Count} file(s) in {took}" + (report.Cancelled ? " (stopped early)" : "") + ".";
        if (report.Failed.Count == 0) return;
        var lines = report.Failed.Take(15).Select(f => $"• {f.Row.RelativePath}\n    {f.Error}");
        MessageBox.Show(this,
            $"{done}\n\n{report.Failed.Count} file(s) could not be synced:\n\n{string.Join("\n", lines)}" +
            (report.Failed.Count > 15 ? $"\n…and {report.Failed.Count - 15} more" : ""),
            "Some files were not synced", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // ------------------------------------------------------------------ history

    private List<HistoryEntry> _entries = [];

    private async void LoadHistory()
    {
        _history.Items.Clear();
        _historyFiles.Items.Clear();
        if (!_settings.RemoteChosen || _busy) return;
        _history.Items.Add(new ListViewItem(["", "", "Loading…", ""]) { ForeColor = Color.Gray });
        try
        {
            var remote = await RemoteAsync(CancellationToken.None);
            _entries = await Task.Run(() => remote.LoadHistoryAsync(300, CancellationToken.None));
        }
        catch (Exception e)
        {
            _history.Items.Clear();
            _history.Items.Add(new ListViewItem(["", "", "Couldn't load history: " + Explain(e), ""]) { ForeColor = Color.Firebrick });
            return;
        }
        _history.Items.Clear();
        foreach (var e in _entries)
        {
            var item = new ListViewItem([
                Fmt.Time(e.TimeUtc), e.User,
                e.Message.Length > 0 ? e.Message.ReplaceLineEndings(" ") : "(no message)",
                e.Files.Count.ToString(),
            ]) { Tag = e };
            if (e.Message.Length == 0) item.ForeColor = Color.Gray;
            _history.Items.Add(item);
        }
        if (_entries.Count == 0)
            _history.Items.Add(new ListViewItem(["", "", "Nobody has sent anything with CADSync yet.", ""]) { ForeColor = Color.Gray });
    }

    private void ShowHistoryEntry()
    {
        _historyFiles.Items.Clear();
        if (_history.SelectedItems.Count == 0 || _history.SelectedItems[0].Tag is not HistoryEntry e) return;
        foreach (var f in e.Files)
            _historyFiles.Items.Add(new ListViewItem([f.Change, f.Path, f.Change == "deleted" ? "" : Fmt.Size(f.Size)]) { Tag = f });
    }

    private (HistoryEntry, HistoryFile)? SelectedHistoryFile()
    {
        if (_history.SelectedItems.Count == 0 || _history.SelectedItems[0].Tag is not HistoryEntry e) return null;
        if (_historyFiles.SelectedItems.Count == 0 || _historyFiles.SelectedItems[0].Tag is not HistoryFile f)
        {
            MessageBox.Show(this, "Select a file in the list first.", "History");
            return null;
        }
        return (e, f);
    }

    private async void RestoreFromHistory()
    {
        if (!TeamRules.CanRestore(ActiveTeam, MyEmail))
        {
            MessageBox.Show(this, "Only team admins and leaders can restore old versions.\n\n" +
                "You can still use \"Save old version as…\" to look at it, or ask an admin to restore it.", "Restore",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (SelectedHistoryFile() is not var (entry, file)) return;
        if (file.PreviousRef is null)
        {
            MessageBox.Show(this, "This file was new in that sync, so there's no older version.", "History");
            return;
        }
        if (MessageBox.Show(this,
                $"Put the version of\n{file.Path}\nfrom before {entry.User}'s sync ({Fmt.Time(entry.TimeUtc)}) into your folder?\n\n" +
                "Your current copy is kept in .cadsync\\versions. Press Sync afterwards to send it to the team.",
                "Restore", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            var remote = await RemoteAsync(CancellationToken.None);
            UseWaitCursor = true;
            await Task.Run(() => HistoryLog.RestorePreviousAsync(_settings.LocalFolder, remote, file, CancellationToken.None));
            _status.Text = $"Restored {file.Path}. Press Sync to send it to the team.";
            _tabs.SelectedIndex = 0;
            UseWaitCursor = false;
            await CompareAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Explain(ex), "Couldn't restore", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { UseWaitCursor = false; }
    }

    private async void SaveOldVersion()
    {
        if (SelectedHistoryFile() is not var (entry, file)) return;
        if (file.PreviousRef is null)
        {
            MessageBox.Show(this, "No older version is kept for this file (it was new in that sync).", "History");
            return;
        }
        var name = Path.GetFileNameWithoutExtension(file.Path);
        var ext = Path.GetExtension(file.Path);
        using var dlg = new SaveFileDialog
        {
            Title = "Save the old version as…",
            FileName = $"{name} (before {entry.User} {entry.TimeUtc.ToLocalTime():yyyy-MM-dd HHmm}){ext}",
            Filter = ext.Length > 0 ? $"{ext} file|*{ext}|All files|*.*" : "All files|*.*",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var remote = await RemoteAsync(CancellationToken.None);
            UseWaitCursor = true;
            await Task.Run(() => remote.DownloadPreviousAsync(file.PreviousRef, dlg.FileName, CancellationToken.None));
            Process.Start("explorer.exe", $"/select,\"{dlg.FileName}\"");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Explain(ex), "Couldn't get the old version", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { UseWaitCursor = false; }
    }

    // ------------------------------------------------------------------ explorer helpers

    private void RevealFile(CompareRow row, bool drive = false)
    {
        if (drive || row.Local is null)
        {
            if (_settings.UsesGoogle) { OpenRemote(); return; }
            var d = Path.Combine(_settings.DriveFolder, row.RelativePath);
            if (File.Exists(d)) Process.Start("explorer.exe", $"/select,\"{d}\"");
            else OpenFolder(Path.GetDirectoryName(d)!);
            return;
        }
        var p = Path.Combine(_settings.LocalFolder, row.RelativePath);
        if (File.Exists(p)) Process.Start("explorer.exe", $"/select,\"{p}\"");
        else OpenFolder(Path.GetDirectoryName(p)!);
    }

    /// <summary>Open the team copy: the Drive folder in the browser, or the folder in Explorer.</summary>
    private void OpenRemote()
    {
        if (!_settings.UsesGoogle) { OpenFolder(_settings.DriveFolder); return; }
        if (_settings.GoogleFolderId.Length == 0) return;
        var id = _settings.GoogleFolderId == "root" ? "my-drive" : _settings.GoogleFolderId;
        GoogleDriveDialog.OpenUrl(id == "my-drive" ? "https://drive.google.com/drive/my-drive" : $"https://drive.google.com/drive/folders/{id}");
    }

    private static void OpenFolder(string path)
    {
        if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
    }
}
