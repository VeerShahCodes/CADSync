using CADSync.Core;

namespace CADSync.Tests;

public class TeamTests
{
    private const string Lead = "lead@example.com", Adm = "admin@example.com", Mem = "member@example.com";

    private static Team NewTeam()
    {
        var t = Team.Create("Robot CAD", Lead, "Lee");
        t.Add(Lead, Adm, "Ada", TeamRole.Admin);
        t.Add(Lead, Mem, "Max", TeamRole.Member);
        return t;
    }

    [Fact]
    public void Creator_is_the_leader_and_emails_are_case_insensitive()
    {
        var t = Team.Create("Robot CAD", "  Lead@Example.COM ", "Lee");
        Assert.Equal(TeamRole.Leader, t.RoleOf("lead@example.com"));
        Assert.Equal(TeamRole.Leader, t.RoleOf("LEAD@example.com"));
        Assert.Null(t.RoleOf("someone@example.com"));
        Assert.Null(t.RoleOf(null));
    }

    [Fact]
    public void Roles_limit_who_can_change_the_team()
    {
        var t = NewTeam();
        // Members can't add anyone.
        Assert.Throws<TeamPermissionException>(() => t.Add(Mem, "x@example.com", "X", TeamRole.Member));
        // Admins can add members but not admins.
        t.Add(Adm, "new@example.com", "New", TeamRole.Member);
        Assert.Throws<TeamPermissionException>(() => t.Add(Adm, "boss@example.com", "Boss", TeamRole.Admin));
        // Admins can't remove other admins or change roles; leaders can.
        Assert.Throws<TeamPermissionException>(() => t.Remove(Adm, Lead));
        Assert.Throws<TeamPermissionException>(() => t.SetRole(Adm, Mem, TeamRole.Admin));
        t.SetRole(Lead, Mem, TeamRole.Admin);
        Assert.Equal(TeamRole.Admin, t.RoleOf(Mem));
        // Someone not on the team can't do anything.
        Assert.Throws<TeamPermissionException>(() => t.Add("stranger@example.com", "y@example.com", "Y", TeamRole.Member));
        // Duplicates and bad emails are refused.
        Assert.Throws<ArgumentException>(() => t.Add(Lead, Mem.ToUpperInvariant(), "Again", TeamRole.Member));
        Assert.Throws<ArgumentException>(() => t.Add(Lead, "not an email", "Bad", TeamRole.Member));
    }

    [Fact]
    public void The_last_leader_cant_be_removed_or_demoted()
    {
        var t = NewTeam();
        Assert.Throws<TeamPermissionException>(() => t.SetRole(Lead, Lead, TeamRole.Admin));
        Assert.Throws<TeamPermissionException>(() => t.Remove(Lead, Lead));
        t.SetRole(Lead, Adm, TeamRole.Leader);
        t.SetRole(Lead, Lead, TeamRole.Member);   // fine now: Ada is a leader too
        Assert.Equal(TeamRole.Member, t.RoleOf(Lead));
    }

    [Fact]
    public void Restore_and_delete_rules_follow_roles_and_settings()
    {
        var t = NewTeam();
        Assert.True(TeamRules.CanRestore(t, Adm));
        Assert.False(TeamRules.CanRestore(t, Mem));            // default: only admins restore
        Assert.True(TeamRules.CanDeleteOnDrive(t, Mem));       // default: members may delete
        Assert.False(TeamRules.CanSync(t, "stranger@example.com"));

        Assert.Throws<TeamPermissionException>(() => t.ChangeSettings(Adm, "x", false, true));
        t.ChangeSettings(Lead, "Robot CAD", membersCanDelete: false, membersCanRestore: true);
        Assert.True(TeamRules.CanRestore(t, Mem));
        Assert.False(TeamRules.CanDeleteOnDrive(t, Mem));
        Assert.True(TeamRules.CanDeleteOnDrive(t, Adm));

        // No team at all: everything allowed, like before teams existed.
        Assert.True(TeamRules.CanSync(null, null));
        Assert.True(TeamRules.CanRestore(null, null));
        Assert.True(TeamRules.CanDeleteOnDrive(null, null));
    }

    [Fact]
    public void Members_deletes_on_Drive_are_skipped_when_not_allowed()
    {
        var t = NewTeam();
        t.ChangeSettings(Lead, "Robot CAD", membersCanDelete: false, membersCanRestore: false);
        var rows = new List<CompareRow>
        {
            new() { RelativePath = "a.ipt", Remote = new FileStamp(1, DateTime.UtcNow), Change = ChangeKind.DeletedHere, Action = SyncAction.DeleteOnDrive, Suggested = SyncAction.DeleteOnDrive },
            new() { RelativePath = "b.ipt", Local = new FileStamp(1, DateTime.UtcNow), Change = ChangeKind.NewHere, Action = SyncAction.Send, Suggested = SyncAction.Send },
        };
        Assert.Equal(0, TeamRules.Apply(t, Adm, rows));
        Assert.Equal(SyncAction.DeleteOnDrive, rows[0].Action);
        Assert.Equal(1, TeamRules.Apply(t, Mem, rows));
        Assert.Equal(SyncAction.Skip, rows[0].Action);
        Assert.Equal(SyncAction.Send, rows[1].Action);
        Assert.False(TeamRules.Allowed(t, Mem, SyncAction.DeleteOnDrive));
        Assert.True(TeamRules.Allowed(t, Mem, SyncAction.Send));
    }

    [Fact]
    public void Drive_roles_match_team_roles()
    {
        var t = NewTeam();
        Assert.Equal("fileOrganizer", TeamRules.DriveRoleFor(t, TeamRole.Member, sharedDrive: true));
        t.ChangeSettings(Lead, "", membersCanDelete: false, membersCanRestore: false);
        Assert.Equal("writer", TeamRules.DriveRoleFor(t, TeamRole.Member, sharedDrive: true));   // Contributor: can't delete
        Assert.Equal("fileOrganizer", TeamRules.DriveRoleFor(t, TeamRole.Admin, sharedDrive: true));
        Assert.Equal("writer", TeamRules.DriveRoleFor(t, TeamRole.Admin, sharedDrive: false));
        Assert.Equal("Contributor", TeamRules.DescribeDriveRole("writer", sharedDrive: true));
        Assert.Equal("No access", TeamRules.DescribeDriveRole(null, sharedDrive: true));
    }

    [Fact]
    public void Team_round_trips_through_json_and_bad_json_is_no_team()
    {
        var t = NewTeam();
        var back = Team.TryParse(t.Serialize())!;
        Assert.Equal("Robot CAD", back.Name);
        Assert.Equal(3, back.Members.Count);
        Assert.Equal(TeamRole.Admin, back.RoleOf(Adm));
        Assert.Contains("\"Leader\"", t.Serialize());   // roles are readable words in the file
        Assert.Null(Team.TryParse("{ not json"));
        Assert.Null(Team.TryParse(""));
        Assert.Null(Team.TryParse("{\"Name\":\"x\",\"Members\":[]}"));
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("drive")]
    public async Task Team_file_is_stored_on_the_team_copy_and_hidden_from_sync(string kind)
    {
        using var p = new Pair(kind);
        Assert.Null(await p.Remote.ReadTeamFileAsync(default));
        var t = NewTeam();
        await p.Remote.WriteTeamFileAsync(t.Serialize(), default);
        t.Add(Lead, "late@example.com", "Late", TeamRole.Member);
        await p.Remote.WriteTeamFileAsync(t.Serialize(), default);   // overwrite, not a second file
        var back = Team.TryParse(await p.Remote.ReadTeamFileAsync(default))!;
        Assert.Equal(4, back.Members.Count);

        var result = p.Compare();
        Assert.DoesNotContain(result.Rows, r => r.RelativePath.Contains("team.json"));
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("drive")]
    public async Task Sync_records_the_email_in_history(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("part.ipt", "v1");
        var result = p.Compare();
        var runner = new SyncRunner(p.Local, p.Remote, SyncDatabase.Load(p.Local, p.Remote.Identity), "Max", "Member@Example.com");
        await runner.RunAsync(result.Rows, "first");
        var e = Assert.Single(await p.Remote.LoadHistoryAsync(10, default));
        Assert.Equal("member@example.com", e.Email);
    }

    [Fact]
    public void Activity_is_grouped_per_member_with_others_listed_separately()
    {
        var t = NewTeam();
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        List<HistoryFile> files(int n) => Enumerable.Range(0, n).Select(i => new HistoryFile($"f{i}.ipt", "changed", 1)).ToList();
        var history = new List<HistoryEntry>
        {
            new("Max", "PC1", now.AddHours(-1), "", files(2), Mem),
            new("Max", "PC1", now.AddDays(-2), "", files(3), Mem),
            new("Max", "PC1", now.AddDays(-20), "", files(9), Mem),   // older than a week
            new("Lee", "PC2", now.AddDays(-3), "", files(1)),          // old entry without email: matched by name
            new("Guest", "PC3", now.AddDays(-1), "", files(4), "guest@example.com"),
        };
        var (members, others) = TeamActivity.Summarize(t, history, now);
        Assert.Equal(now.AddHours(-1), members[Mem].LastSyncUtc);
        Assert.Equal(2, members[Mem].SyncsLast7Days);
        Assert.Equal(5, members[Mem].FilesLast7Days);
        Assert.Equal(1, members[Lead].SyncsLast7Days);
        Assert.False(members.ContainsKey(Adm));
        var guest = Assert.Single(others);
        Assert.Equal("guest@example.com", guest.Key);
    }
}
