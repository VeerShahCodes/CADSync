using CADSync.Core;

namespace CADSync.App;

/// <summary>
/// The Team tab: who's on the team, their role, Drive access and recent activity.
/// Admins add and remove people; the leader changes roles and team rules.
/// Every change re-reads .cadsync\team.json first, so two admins editing at once
/// don't undo each other.
/// </summary>
internal sealed class TeamPanel : Panel
{
    private readonly Func<CancellationToken, Task<IRemoteStore>> _remote;
    private readonly AppSettings _settings;
    private readonly Action<Team?> _teamChanged;

    private readonly Label _title = new() { AutoSize = true, Font = new Font("Segoe UI Semibold", 13f), Margin = new Padding(0, 0, 0, 2) };
    private readonly Label _subtitle = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(0, 0, 0, 2) };
    private readonly Label _rules = new() { AutoSize = true, ForeColor = Color.DimGray };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false,
        MultiSelect = false, BorderStyle = BorderStyle.None,
    };
    private readonly FlowLayoutPanel _buttons = new() { Dock = DockStyle.Bottom, Padding = new Padding(4), WrapContents = false };
    private readonly Button _add = Btn("＋  Add person…");
    private readonly Button _role = Btn("Change role…");
    private readonly Button _remove = Btn("Remove…");
    private readonly Button _access = Btn("☁  Give Drive access");
    private readonly Button _teamSettings = Btn("⚙  Team rules…");
    private readonly Button _refresh = Btn("↻  Refresh");
    private readonly Panel _empty = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Label _emptyText = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Height = 230, TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font("Segoe UI", 11f), ForeColor = Color.FromArgb(60, 60, 60),
    };
    private readonly Button _create = new()
    {
        Text = "Set up a team (you'll be the leader)", AutoSize = true, MinimumSize = new Size(0, 44),
        FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(26, 69, 134), ForeColor = Color.White,
        Font = new Font("Segoe UI Semibold", 11f), FlatAppearance = { BorderSize = 0 }, Cursor = Cursors.Hand,
    };

    private Team? _team;
    private Dictionary<string, (string Id, string Role)>? _driveAccess;
    private string? _accessError;
    private bool _loading;

    public TeamPanel(AppSettings settings, Func<CancellationToken, Task<IRemoteStore>> remote, Action<Team?> teamChanged)
    {
        _settings = settings;
        _remote = remote;
        _teamChanged = teamChanged;
        Dock = DockStyle.Fill;

        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, Padding = new Padding(10, 10, 10, 8), WrapContents = false };
        header.Controls.AddRange([_title, _subtitle, _rules]);

        _list.Columns.Add("Name", 170);
        _list.Columns.Add("Google account", 240);
        _list.Columns.Add("Role", 90);
        _list.Columns.Add("Google Drive access", 150);
        _list.Columns.Add("Last sync", 140);
        _list.Columns.Add("Syncs (7 days)", 110, HorizontalAlignment.Right);
        _list.Columns.Add("Files (7 days)", 100, HorizontalAlignment.Right);
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.DoubleClick += (_, _) => { if (_role.Enabled) ChangeRole(); };

        _buttons.Controls.AddRange([_add, _role, _remove, _access, _teamSettings, _refresh]);
        _buttons.Height = LogicalToDeviceUnits(52);
        _add.Click += (_, _) => AddPerson();
        _role.Click += (_, _) => ChangeRole();
        _remove.Click += (_, _) => RemovePerson();
        _access.Click += (_, _) => GiveAccess();
        _teamSettings.Click += (_, _) => EditRules();
        _refresh.Click += async (_, _) => await LoadAsync();

        var tip = new ToolTip();
        tip.SetToolTip(_access, "Share the team's Google Drive folder with this person, with the access their role should have");
        tip.SetToolTip(_teamSettings, "Leader only: team name, and whether members can delete files on Drive or restore old versions");

        _create.Click += (_, _) => CreateTeam();
        var createRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        createRow.Padding = new Padding(0, 0, 0, 0);
        createRow.Controls.Add(_create);
        createRow.Resize += (_, _) => _create.Margin = new Padding(Math.Max(0, (createRow.ClientSize.Width - _create.Width) / 2), 0, 0, 0);
        _empty.Controls.Add(createRow);
        _empty.Controls.Add(_emptyText);

        Controls.Add(_list);
        Controls.Add(_empty);
        Controls.Add(_buttons);
        Controls.Add(header);
        UpdateButtons();
    }

    private static Button Btn(string text) => new() { Text = text, AutoSize = true, MinimumSize = new Size(0, 34), Margin = new Padding(4) };

    private string? Me => _settings.UsesGoogle && _settings.GoogleAccount.Length > 0 ? Team.Normalize(_settings.GoogleAccount) : null;
    private TeamMember? Selected => _list.SelectedItems.Count == 1 ? _list.SelectedItems[0].Tag as TeamMember : null;

    // ------------------------------------------------------------------ loading

    public async Task LoadAsync()
    {
        if (_loading) return;
        _list.Items.Clear();
        if (!_settings.UsesGoogle || !_settings.RemoteChosen)
        {
            ShowEmpty(_settings.UsesGoogle
                ? "Connect to the team's Google Drive folder first (Google Drive… at the top)."
                : "Teams need Google Drive sign-in, so CADSync knows who each person is.\n\nClick \"Google Drive…\" at the top to use the team's Drive folder directly.",
                showCreate: false);
            SetHeader("Team", "", "");
            return;
        }
        _loading = true;
        SetHeader("Team", "Loading…", "");
        try
        {
            var remote = await _remote(CancellationToken.None);
            var json = await Task.Run(() => remote.ReadTeamFileAsync(CancellationToken.None));
            _team = Team.TryParse(json);
            _teamChanged(_team);
            List<HistoryEntry> history = [];
            try { history = await Task.Run(() => remote.LoadHistoryAsync(500, CancellationToken.None)); } catch (Exception) { }
            _driveAccess = null;
            _accessError = null;
            if (remote is GoogleDriveRemote g)
            {
                try { _driveAccess = await Task.Run(() => g.ListAccessAsync(CancellationToken.None)); }
                catch (Exception e) { _accessError = Explain(e); }
            }
            Fill(history);
        }
        catch (Exception e)
        {
            SetHeader("Team", "Couldn't load the team: " + Explain(e), "");
        }
        finally { _loading = false; }
    }

    private void Fill(List<HistoryEntry> history)
    {
        _list.Items.Clear();
        if (_team is null)
        {
            SetHeader("No team yet", "", "");
            ShowEmpty(
                "Set up a team to choose who can use CADSync with this Drive folder.\n\n" +
                "• You become the leader.\n• Add each teammate's Google account, as a member or an admin.\n" +
                "• Only admins can restore old versions, and you can choose whether members may delete files on Drive.\n" +
                "• See when everyone last synced.",
                showCreate: true);
            return;
        }
        _empty.Visible = false;
        _list.Visible = true;
        _buttons.Visible = true;
        _list.BringToFront();   // fill the space between the header and the buttons
        var myRole = _team.RoleOf(Me);
        SetHeader(_team.Name.Length > 0 ? _team.Name : "Team",
            $"You: {TeamRules.Describe(myRole)}   ({Me})   ·   {_team.Members.Count} {(_team.Members.Count == 1 ? "person" : "people")}",
            $"Members {(_team.MembersCanDelete ? "can" : "can't")} delete files on Drive   ·   " +
            $"Members {(_team.MembersCanRestore ? "can" : "can't")} restore old versions" +
            (_accessError is not null ? "   ·   Couldn't read Drive access: " + _accessError : ""));
        _subtitle.ForeColor = myRole is null ? Color.Firebrick : Color.DimGray;
        if (myRole is null)
            _subtitle.Text = $"You ({Me}) aren't on this team, so you can't sync. Ask a leader or admin to add you.";

        var (activity, others) = TeamActivity.Summarize(_team, history, DateTime.UtcNow);
        bool shared = _settings.GoogleDriveId.Length > 0;
        foreach (var m in _team.Members.OrderByDescending(m => m.Role).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            activity.TryGetValue(m.Email, out var a);
            string access = _driveAccess is null ? "?" : TeamRules.DescribeDriveRole(_driveAccess.TryGetValue(m.Email, out var p) ? p.Role : null, shared);
            var item = new ListViewItem([
                m.Name + (m.Email == Me ? "  (you)" : ""), m.Email, TeamRules.Describe(m.Role), access,
                a?.LastSyncUtc is { } t ? Fmt.Time(t) : "never", (a?.SyncsLast7Days ?? 0).ToString(), (a?.FilesLast7Days ?? 0).ToString(),
            ]) { Tag = m };
            if (m.Role == TeamRole.Leader) item.Font = new Font(_list.Font, FontStyle.Bold);
            if (access == "No access") item.SubItems[3].ForeColor = Color.Firebrick;
            item.UseItemStyleForSubItems = false;
            _list.Items.Add(item);
        }
        foreach (var o in others)
        {
            _list.Items.Add(new ListViewItem([
                o.Name, o.Key.Contains('@') ? o.Key : "", "Not on the team", "", o.LastSyncUtc is { } t ? Fmt.Time(t) : "",
                o.SyncsLast7Days.ToString(), o.FilesLast7Days.ToString(),
            ]) { ForeColor = Color.Gray, Tag = o });
        }
        foreach (ColumnHeader c in _list.Columns) c.Width = -2;
        UpdateButtons();
    }

    private void SetHeader(string title, string subtitle, string rules)
    {
        _title.Text = title;
        _subtitle.Text = subtitle;
        _subtitle.ForeColor = Color.DimGray;
        _rules.Text = rules;
        _rules.Visible = rules.Length > 0;
    }

    private void ShowEmpty(string text, bool showCreate)
    {
        _emptyText.Text = text;
        _create.Visible = showCreate;
        _empty.Visible = true;
        _list.Visible = false;
        _buttons.Visible = false;
        _empty.BringToFront();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var sel = Selected;
        bool admin = TeamRules.CanManageMembers(_team, Me);
        bool leader = TeamRules.IsLeader(_team, Me);
        _add.Enabled = admin;
        _role.Enabled = leader && sel is not null;
        _remove.Enabled = admin && sel is not null && (leader || sel.Role == TeamRole.Member);
        _access.Enabled = admin && sel is not null && _remote is not null;
        _teamSettings.Enabled = leader;
        // "Not on the team" rows can be added with one click.
        if (admin && _list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is MemberActivity)
            _add.Text = "＋  Add this person…";
        else _add.Text = "＋  Add person…";
    }

    private static string Explain(Exception e) =>
        e is TeamPermissionException or ArgumentException or InvalidOperationException ? e.Message : SyncRunner.Explain(e);

    // ------------------------------------------------------------------ changes

    /// <summary>Re-read the team file, apply the change, save. Shows errors.</summary>
    private async Task<bool> ChangeAsync(Action<Team> change)
    {
        UseWaitCursor = true;
        try
        {
            var remote = await _remote(CancellationToken.None);
            var team = Team.TryParse(await Task.Run(() => remote.ReadTeamFileAsync(CancellationToken.None)))
                ?? throw new InvalidOperationException("The team list is gone from the Drive folder. Press Refresh.");
            change(team);
            await Task.Run(() => remote.WriteTeamFileAsync(team.Serialize(), CancellationToken.None));
            _team = team;
            _teamChanged(team);
            return true;
        }
        catch (Exception e)
        {
            MessageBox.Show(FindForm(), Explain(e), "Team", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        finally { UseWaitCursor = false; }
    }

    private async void CreateTeam()
    {
        if (Me is null) return;
        using var dlg = new TextPrompt("Set up a team", "Team name (shown at the top of the Team tab):",
            _settings.GoogleDriveName.Length > 0 ? _settings.GoogleDriveName : "Robot CAD", okText: "Create team");
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        UseWaitCursor = true;
        try
        {
            var remote = await _remote(CancellationToken.None);
            if (Team.TryParse(await Task.Run(() => remote.ReadTeamFileAsync(CancellationToken.None))) is not null)
            {
                MessageBox.Show(FindForm(), "Someone else just set up a team for this folder. Showing it now.", "Team");
            }
            else
            {
                var team = Team.Create(dlg.Value, Me, _settings.UserName.Length > 0 ? _settings.UserName : Me);
                await Task.Run(() => remote.WriteTeamFileAsync(team.Serialize(), CancellationToken.None));
            }
        }
        catch (Exception e)
        {
            MessageBox.Show(FindForm(), Explain(e), "Couldn't set up the team", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { UseWaitCursor = false; }
        await LoadAsync();
    }

    private async void AddPerson()
    {
        if (_team is null || Me is null) return;
        string email = "", name = "";
        if (_list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is MemberActivity o)
        {
            name = o.Name;
            if (o.Key.Contains('@')) email = o.Key;
        }
        using var dlg = new MemberDialog(name, email, canChooseAdmin: TeamRules.IsLeader(_team, Me), offerDrive: true);
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        if (!await ChangeAsync(t => t.Add(Me, dlg.Email, dlg.PersonName, dlg.Role))) return;
        if (dlg.ShareDrive) await ShareAsync(dlg.Email, dlg.Role, quietIfOk: false);
        await LoadAsync();
    }

    private async void ChangeRole()
    {
        if (_team is null || Me is null || Selected is not { } m) return;
        using var dlg = new MemberDialog(m.Name, m.Email, canChooseAdmin: true, offerDrive: false, role: m.Role, editing: true);
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        if (!await ChangeAsync(t =>
            {
                if (dlg.PersonName != m.Name) t.Rename(Me, m.Email, dlg.PersonName);
                if (dlg.Role != m.Role) t.SetRole(Me, m.Email, dlg.Role);
            })) return;
        // Keep their Drive access in step with the new role (only if they already have access).
        if (dlg.Role != m.Role && _driveAccess is not null && _driveAccess.ContainsKey(m.Email))
            await ShareAsync(m.Email, dlg.Role, quietIfOk: true);
        await LoadAsync();
    }

    private async void RemovePerson()
    {
        if (_team is null || Me is null || Selected is not { } m) return;
        bool hasAccess = _driveAccess?.TryGetValue(m.Email, out var a) == true && a.Role is not ("owner" or "organizer");
        var answer = MessageBox.Show(FindForm(),
            $"Remove {m.Name} ({m.Email}) from the team?\n\nThey won't be able to sync with CADSync any more." +
            (hasAccess ? "\n\nAlso take away their access to the Google Drive folder?\n  Yes = remove from team AND Drive\n  No = remove from team only" : ""),
            "Remove from team", hasAccess ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer is DialogResult.Cancel) return;
        if (!await ChangeAsync(t => t.Remove(Me, m.Email))) return;
        if (hasAccess && answer == DialogResult.Yes)
        {
            try
            {
                var remote = (GoogleDriveRemote)await _remote(CancellationToken.None);
                await Task.Run(() => remote.UnshareAsync(m.Email, CancellationToken.None));
            }
            catch (Exception e)
            {
                MessageBox.Show(FindForm(), "Removed from the team, but couldn't remove their Drive access:\n\n" + Explain(e),
                    "Team", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        await LoadAsync();
    }

    private async void GiveAccess()
    {
        if (_team is null || Selected is not { } m) return;
        await ShareAsync(m.Email, m.Role, quietIfOk: false);
        await LoadAsync();
    }

    private async Task ShareAsync(string email, TeamRole role, bool quietIfOk)
    {
        if (_team is null) return;
        bool shared = _settings.GoogleDriveId.Length > 0;
        var driveRole = TeamRules.DriveRoleFor(_team, role, shared);
        try
        {
            UseWaitCursor = true;
            if (await _remote(CancellationToken.None) is not GoogleDriveRemote remote) return;
            await Task.Run(() => remote.ShareAsync(email, driveRole,
                $"You've been added to {(_team.Name.Length > 0 ? _team.Name : "the team")} in CADSync. Download CADSync: https://cadsync-website.vercel.app",
                CancellationToken.None));
            if (!quietIfOk)
                MessageBox.Show(FindForm(),
                    $"{email} now has {TeamRules.DescribeDriveRole(driveRole, shared)} access to " +
                    (shared ? $"the shared drive \"{_settings.GoogleDriveName}\"." : "the team's Drive folder.") +
                    "\n\nGoogle emails them a link." + (shared ? "" : "\n\n(The folder is in someone's My Drive, so everyone with access can edit and delete. Use a shared drive for Contributor/Content manager roles.)"),
                    "Drive access", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e)
        {
            MessageBox.Show(FindForm(),
                $"Couldn't give {email} access to the Drive folder:\n\n{Explain(e)}\n\n" +
                "Only a Manager of the shared drive (or the folder's owner) can share it. You can also share it yourself in Google Drive.",
                "Drive access", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { UseWaitCursor = false; }
    }

    private async void EditRules()
    {
        if (_team is null || Me is null) return;
        using var dlg = new TeamRulesDialog(_team);
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        bool deleteChanged = dlg.MembersCanDelete != _team.MembersCanDelete;
        if (!await ChangeAsync(t => t.ChangeSettings(Me, dlg.TeamName, dlg.MembersCanDelete, dlg.MembersCanRestore))) return;

        // On a shared drive, "can't delete" is enforced by Google too: members become Contributors.
        if (deleteChanged && _settings.GoogleDriveId.Length > 0 && _driveAccess is not null)
        {
            var members = _team.Members.Where(m => m.Role == TeamRole.Member && _driveAccess.ContainsKey(m.Email)).ToList();
            if (members.Count > 0 && MessageBox.Show(FindForm(),
                    $"Also change Google Drive access for {members.Count} member(s) to " +
                    $"{TeamRules.DescribeDriveRole(TeamRules.DriveRoleFor(_team, TeamRole.Member, true), true)}?\n\n" +
                    (dlg.MembersCanDelete ? "Content managers can delete files on the drive." : "Contributors can add and edit files but Google won't let them delete any, even outside CADSync."),
                    "Drive access", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                foreach (var m in members) await ShareAsync(m.Email, m.Role, quietIfOk: true);
            }
        }
        await LoadAsync();
    }
}

/// <summary>Add a person or change their name/role.</summary>
internal sealed class MemberDialog : Form
{
    private readonly TextBox _name = new() { Dock = DockStyle.Fill };
    private readonly TextBox _email = new() { Dock = DockStyle.Fill, PlaceholderText = "name@gmail.com" };
    private readonly ComboBox _role = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _drive = new() { Text = "Also give them access to the team's Google Drive folder (Google emails them)", AutoSize = true, Checked = true };
    private readonly Label _roleHelp = new() { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(470, 0) };

    public string PersonName => _name.Text.Trim();
    public string Email => _email.Text.Trim();
    public TeamRole Role => (TeamRole)_role.SelectedItem!;
    public bool ShareDrive => _drive.Visible && _drive.Checked;

    public MemberDialog(string name, string email, bool canChooseAdmin, bool offerDrive, TeamRole role = TeamRole.Member, bool editing = false)
    {
        Text = editing ? "Change name or role" : "Add a person to the team";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);

        _name.Text = name;
        _email.Text = email;
        _email.ReadOnly = editing;
        foreach (var r in canChooseAdmin ? new[] { TeamRole.Member, TeamRole.Admin, TeamRole.Leader } : [TeamRole.Member])
            _role.Items.Add(r);
        _role.SelectedItem = _role.Items.Contains(role) ? role : TeamRole.Member;
        _role.Format += (_, e) => e.Value = TeamRules.Describe((TeamRole)e.ListItem!);
        void RoleHelp() => _roleHelp.Text = Role switch
        {
            TeamRole.Leader => "Leader: everything an admin can do, plus changing roles and team rules.",
            TeamRole.Admin => "Admin: syncs, restores old versions, deletes files on Drive, adds and removes members.",
            _ => "Member: compares and syncs. Can't restore old versions (unless the team rules allow it).",
        };
        _role.SelectedIndexChanged += (_, _) => RoleHelp();
        RoleHelp();
        _drive.Visible = offerDrive;

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Width = 500 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340));
        Label L(string t) => new() { Text = t, AutoSize = true, Margin = new Padding(0, 7, 10, 0) };
        grid.Controls.Add(L("Name"), 0, 0); grid.Controls.Add(_name, 1, 0);
        grid.Controls.Add(L("Google account"), 0, 1); grid.Controls.Add(_email, 1, 1);
        grid.Controls.Add(L("Role"), 0, 2); grid.Controls.Add(_role, 1, 2);
        grid.Controls.Add(_roleHelp, 1, 3);
        grid.Controls.Add(_drive, 0, 4); grid.SetColumnSpan(_drive, 2);

        var ok = new Button { Text = editing ? "Save" : "Add", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(100, 34) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 34) };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 0) };
        buttons.Controls.AddRange([cancel, ok]);
        grid.Controls.Add(buttons, 0, 5); grid.SetColumnSpan(buttons, 2);
        Controls.Add(grid);
        AcceptButton = ok;
        CancelButton = cancel;

        void Validate() => ok.Enabled = Team.LooksLikeEmail(Team.Normalize(Email));
        _email.TextChanged += (_, _) => Validate();
        Validate();
        ok.Click += (_, _) => { if (PersonName.Length == 0) _name.Text = Email; };
    }
}

/// <summary>Leader-only team settings.</summary>
internal sealed class TeamRulesDialog : Form
{
    private readonly TextBox _name = new() { Width = 320 };
    private readonly CheckBox _delete = new() { AutoSize = true, Text = "Members can delete files on Google Drive" };
    private readonly CheckBox _restore = new() { AutoSize = true, Text = "Members can restore old versions from History" };

    public string TeamName => _name.Text.Trim();
    public bool MembersCanDelete => _delete.Checked;
    public bool MembersCanRestore => _restore.Checked;

    public TeamRulesDialog(Team team)
    {
        Text = "Team rules";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);
        _name.Text = team.Name;
        _delete.Checked = team.MembersCanDelete;
        _restore.Checked = team.MembersCanRestore;

        Label Note(string t) => new() { Text = t, AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(480, 0), Margin = new Padding(22, 0, 0, 10) };
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        flow.Controls.Add(new Label { Text = "Team name", AutoSize = true });
        flow.Controls.Add(_name);
        flow.Controls.Add(new Label { Text = "", AutoSize = true });
        flow.Controls.Add(_delete);
        flow.Controls.Add(Note("If off, a member's deletes are skipped in CADSync, and on a shared drive members can be made Contributors so Google blocks deletes too. Admins and leaders can always delete."));
        flow.Controls.Add(_restore);
        flow.Controls.Add(Note("If off, only admins and leaders can use \"Restore the version before this sync\". Anyone can still save an old version as a separate copy to look at."));
        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(100, 34) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 34) };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Anchor = AnchorStyles.Right };
        buttons.Controls.AddRange([cancel, ok]);
        flow.Controls.Add(buttons);
        Controls.Add(flow);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
