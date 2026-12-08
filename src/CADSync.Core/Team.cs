using System.Text.Json;
using System.Text.Json.Serialization;

namespace CADSync.Core;

/// <summary>
/// Leader: runs the team. Changes team settings, makes people admins, can do everything.
/// Admin: adds and removes members, restores old versions, deletes files on Drive.
/// Member: compares and syncs.
/// </summary>
public enum TeamRole { Member, Admin, Leader }

/// <summary>One person on the team, identified by the Google account they sign in with.</summary>
public sealed record TeamMember(string Email, string Name, TeamRole Role, DateTime AddedUtc, string AddedBy);

/// <summary>Thrown when someone tries something their role doesn't allow.</summary>
public sealed class TeamPermissionException(string message) : Exception(message);

/// <summary>
/// The team roster and its rules, stored on the team copy as .cadsync\team.json so
/// everyone who syncs that folder sees the same team.
///
/// CADSync enforces these rules in the app. Google Drive's own sharing roles are the
/// hard lock: CADSync can set those too (see TeamRules.DriveRoleFor).
/// </summary>
public sealed class Team
{
    public const string FileName = "team.json";

    public string Name { get; set; } = "";
    public List<TeamMember> Members { get; set; } = [];

    /// <summary>False = only admins can delete files on Drive. Members' deletes are skipped.</summary>
    public bool MembersCanDelete { get; set; } = true;

    /// <summary>False = only admins can restore old versions from History.</summary>
    public bool MembersCanRestore { get; set; }

    public DateTime UpdatedUtc { get; set; }
    public string UpdatedBy { get; set; } = "";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Team Create(string name, string leaderEmail, string leaderName)
    {
        var now = DateTime.UtcNow;
        return new Team
        {
            Name = name.Trim(),
            Members = [new TeamMember(Normalize(leaderEmail), leaderName.Trim(), TeamRole.Leader, now, Normalize(leaderEmail))],
            UpdatedUtc = now,
            UpdatedBy = Normalize(leaderEmail),
        };
    }

    public static string Normalize(string email) => email.Trim().ToLowerInvariant();

    public TeamMember? Find(string? email) =>
        email is null ? null : Members.FirstOrDefault(m => m.Email.Equals(Normalize(email), StringComparison.OrdinalIgnoreCase));

    /// <summary>The person's role, or null if they aren't on the team.</summary>
    public TeamRole? RoleOf(string? email) => Find(email)?.Role;

    public int Leaders => Members.Count(m => m.Role == TeamRole.Leader);

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    public static Team? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var t = JsonSerializer.Deserialize<Team>(json, Json);
            return t is null || t.Members.Count == 0 ? null : t;
        }
        catch (JsonException) { return null; }
    }

    // ------------------------------------------------------------------ changes (each checks the actor's role)

    public void Add(string actorEmail, string email, string name, TeamRole role)
    {
        var actor = RequireRole(actorEmail, TeamRole.Admin, "add people to the team");
        email = Normalize(email);
        if (!LooksLikeEmail(email)) throw new ArgumentException("That doesn't look like an email address.");
        if (Find(email) is not null) throw new ArgumentException($"{email} is already on the team.");
        if (role > TeamRole.Member && actor.Role != TeamRole.Leader)
            throw new TeamPermissionException("Only a leader can add admins or leaders.");
        Members.Add(new TeamMember(email, name.Trim().Length > 0 ? name.Trim() : email, role, DateTime.UtcNow, actor.Email));
        Touch(actor.Email);
    }

    public void Remove(string actorEmail, string email)
    {
        var actor = RequireRole(actorEmail, TeamRole.Admin, "remove people from the team");
        var target = Find(email) ?? throw new ArgumentException($"{email} isn't on the team.");
        if (target.Role > TeamRole.Member && actor.Role != TeamRole.Leader)
            throw new TeamPermissionException("Only a leader can remove an admin or leader.");
        if (target.Role == TeamRole.Leader && Leaders == 1)
            throw new TeamPermissionException("The team needs at least one leader. Make someone else a leader first.");
        Members.Remove(target);
        Touch(actor.Email);
    }

    public void SetRole(string actorEmail, string email, TeamRole role)
    {
        var actor = RequireRole(actorEmail, TeamRole.Leader, "change who is an admin or leader");
        var target = Find(email) ?? throw new ArgumentException($"{email} isn't on the team.");
        if (target.Role == TeamRole.Leader && role != TeamRole.Leader && Leaders == 1)
            throw new TeamPermissionException("The team needs at least one leader. Make someone else a leader first.");
        Members[Members.IndexOf(target)] = target with { Role = role };
        Touch(actor.Email);
    }

    public void Rename(string actorEmail, string email, string name)
    {
        var actor = Find(actorEmail) ?? throw new TeamPermissionException("You aren't on the team.");
        var target = Find(email) ?? throw new ArgumentException($"{email} isn't on the team.");
        if (actor != target && actor.Role < TeamRole.Admin)
            throw new TeamPermissionException("Only admins can change other people's names.");
        if (name.Trim().Length == 0) return;
        Members[Members.IndexOf(target)] = target with { Name = name.Trim() };
        Touch(actor.Email);
    }

    public void ChangeSettings(string actorEmail, string name, bool membersCanDelete, bool membersCanRestore)
    {
        var actor = RequireRole(actorEmail, TeamRole.Leader, "change team settings");
        if (name.Trim().Length > 0) Name = name.Trim();
        MembersCanDelete = membersCanDelete;
        MembersCanRestore = membersCanRestore;
        Touch(actor.Email);
    }

    private TeamMember RequireRole(string actorEmail, TeamRole min, string what)
    {
        var actor = Find(actorEmail) ?? throw new TeamPermissionException("You aren't on the team.");
        if (actor.Role < min)
            throw new TeamPermissionException($"Only {(min == TeamRole.Leader ? "a leader" : "admins and leaders")} can {what}.");
        return actor;
    }

    private void Touch(string by)
    {
        UpdatedUtc = DateTime.UtcNow;
        UpdatedBy = by;
    }

    public static bool LooksLikeEmail(string s) =>
        s.Length >= 5 && s.IndexOf('@') is > 0 and var at && s.IndexOf('.', at) > at + 1 && !s.Contains(' ') && !s.EndsWith('.');
}

/// <summary>What each role may do. No team at all = everyone can do everything (as before).</summary>
public static class TeamRules
{
    public static bool CanSync(Team? team, string? email) => team is null || team.RoleOf(email) is not null;

    public static bool CanRestore(Team? team, string? email) =>
        team is null || team.RoleOf(email) is { } r && (r >= TeamRole.Admin || team.MembersCanRestore);

    public static bool CanDeleteOnDrive(Team? team, string? email) =>
        team is null || team.RoleOf(email) is { } r && (r >= TeamRole.Admin || team.MembersCanDelete);

    public static bool CanManageMembers(Team? team, string? email) => team?.RoleOf(email) >= TeamRole.Admin;

    public static bool IsLeader(Team? team, string? email) => team?.RoleOf(email) == TeamRole.Leader;

    /// <summary>
    /// After a Compare: turn actions this person isn't allowed into Skip.
    /// Returns how many rows were changed.
    /// </summary>
    public static int Apply(Team? team, string? email, IEnumerable<CompareRow> rows)
    {
        if (CanDeleteOnDrive(team, email)) return 0;
        int n = 0;
        foreach (var r in rows.Where(r => r.Action == SyncAction.DeleteOnDrive))
        {
            r.Action = SyncAction.Skip;
            n++;
        }
        return n;
    }

    /// <summary>Is this action allowed for this person? (for the right-click menu)</summary>
    public static bool Allowed(Team? team, string? email, SyncAction action) =>
        action != SyncAction.DeleteOnDrive || CanDeleteOnDrive(team, email);

    /// <summary>
    /// The Google Drive sharing role that matches a team role. On a shared drive,
    /// "writer" (Contributor) can add and edit files but can't delete them, so
    /// members get it when the team doesn't allow members to delete.
    /// </summary>
    public static string DriveRoleFor(Team team, TeamRole role, bool sharedDrive) =>
        !sharedDrive ? "writer"
        : role >= TeamRole.Admin || team.MembersCanDelete ? "fileOrganizer" : "writer";

    public static string DescribeDriveRole(string? role, bool sharedDrive) => role switch
    {
        null => "No access",
        "owner" => "Owner",
        "organizer" => "Manager",
        "fileOrganizer" => "Content manager",
        "writer" => sharedDrive ? "Contributor" : "Editor",
        "commenter" => "Commenter",
        "reader" => "Viewer",
        _ => role,
    };

    public static string Describe(TeamRole? role) => role switch
    {
        TeamRole.Leader => "Leader",
        TeamRole.Admin => "Admin",
        TeamRole.Member => "Member",
        _ => "Not on the team",
    };
}

/// <summary>What each person has been doing, from History.</summary>
public sealed record MemberActivity(string Key, string Name, DateTime? LastSyncUtc, int SyncsLast7Days, int FilesLast7Days);

public static class TeamActivity
{
    /// <summary>
    /// Last sync and recent activity per team member (matched by email, or by name for
    /// history written before emails were recorded), plus anyone in History who isn't on the team.
    /// </summary>
    public static (Dictionary<string, MemberActivity> Members, List<MemberActivity> Others) Summarize(
        Team? team, IEnumerable<HistoryEntry> history, DateTime nowUtc)
    {
        var weekAgo = nowUtc.AddDays(-7);
        var members = new Dictionary<string, MemberActivity>(StringComparer.OrdinalIgnoreCase);
        var others = new Dictionary<string, MemberActivity>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in history.OrderByDescending(e => e.TimeUtc))
        {
            var member = team?.Find(e.Email) ?? team?.Members.FirstOrDefault(m =>
                e.Email is null && m.Name.Equals(e.User, StringComparison.OrdinalIgnoreCase));
            var key = member?.Email ?? (e.Email is { Length: > 0 } ? Team.Normalize(e.Email) : e.User);
            var map = member is not null ? members : others;
            var name = member?.Name ?? e.User;
            map.TryGetValue(key, out var a);
            a ??= new MemberActivity(key, name, e.TimeUtc, 0, 0);
            if (e.TimeUtc >= weekAgo)
                a = a with { SyncsLast7Days = a.SyncsLast7Days + 1, FilesLast7Days = a.FilesLast7Days + e.Files.Count };
            map[key] = a;
        }
        return (members, others.Values.OrderByDescending(o => o.LastSyncUtc).ToList());
    }
}
