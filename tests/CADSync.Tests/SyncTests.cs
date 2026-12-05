using System.Text;
using CADSync.Core;

namespace CADSync.Tests;

/// <summary>
/// A temporary "this PC" folder plus a team copy, which is either a real folder
/// ("folder") or the fake Google Drive ("drive"). Most tests run against both.
/// </summary>
public sealed class Pair : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "cadsync-test-" + Guid.NewGuid().ToString("N")[..8]);
    public string Local => Path.Combine(Root, "pc");
    public string RemoteDir => Path.Combine(Root, "drive");
    public IRemoteStore Remote { get; }
    public FakeDrive? Fake => Remote as FakeDrive;
    public string User { get; set; } = "Alex";
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
    private int _tick;

    public Pair(string kind = "folder")
    {
        Directory.CreateDirectory(Local);
        Directory.CreateDirectory(RemoteDir);
        Remote = kind == "drive" ? new FakeDrive() : new FolderRemote(RemoteDir);
    }

    private DateTime NextTime() => T0.AddMinutes(++_tick);

    /// <summary>Save a file on this PC; each save gets a later modified time.</summary>
    public string WriteLocal(string rel, string content)
    {
        var p = Path.Combine(Local, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        File.SetLastWriteTimeUtc(p, NextTime());
        return p;
    }

    /// <summary>A teammate saves a file on the team copy.</summary>
    public void WriteRemote(string rel, string content)
    {
        if (Fake is not null) { Fake.Put(rel, Encoding.UTF8.GetBytes(content), NextTime()); return; }
        var p = Path.Combine(RemoteDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        File.SetLastWriteTimeUtc(p, NextTime());
    }

    public void DeleteLocal(string rel) => File.Delete(Path.Combine(Local, rel));

    public void DeleteRemote(string rel)
    {
        if (Fake is not null) Fake.Remove(rel);
        else File.Delete(Path.Combine(RemoteDir, rel));
    }

    public string ReadLocal(string rel) => File.ReadAllText(Path.Combine(Local, rel));
    public bool LocalExists(string rel) => File.Exists(Path.Combine(Local, rel));

    public string ReadRemote(string rel) => Fake is not null
        ? Encoding.UTF8.GetString(Fake.Get(rel))
        : File.ReadAllText(Path.Combine(RemoteDir, rel));

    public bool RemoteExists(string rel) => Fake?.Has(rel) ?? File.Exists(Path.Combine(RemoteDir, rel));

    public SyncDatabase Db() => SyncDatabase.Load(Local, Remote.Identity);

    public CompareResult Compare() =>
        Comparer.CompareAsync(Local, Remote, new ExcludeFilter(ExcludeFilter.Defaults), Db()).GetAwaiter().GetResult();

    public static CompareRow Row(CompareResult res, string rel) =>
        res.Rows.Single(r => string.Equals(r.RelativePath, rel, StringComparison.OrdinalIgnoreCase));

    public SyncReport Sync(CompareResult res, string? message = null) =>
        new SyncRunner(Local, Remote, Db(), User).RunAsync(res.Rows, message).GetAwaiter().GetResult();

    /// <summary>Compare and sync everything CADSync decides on its own.</summary>
    public SyncReport SyncAll(string? message = null) => Sync(Compare(), message);

    public void AssertAllSame() =>
        Assert.All(Compare().Rows, r => Assert.Equal(SyncAction.Nothing, r.Action));

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}

public class DirectionTests
{
    [Theory, InlineData("folder"), InlineData("drive")]
    public void New_file_here_is_sent(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal(@"Parts\Bracket.ipt", "v1");
        var res = p.Compare();
        var row = Pair.Row(res, @"Parts\Bracket.ipt");
        Assert.Equal(ChangeKind.NewHere, row.Change);
        Assert.Equal(SyncAction.Send, row.Action);

        var report = p.Sync(res);
        Assert.Single(report.Done);
        Assert.Equal("v1", p.ReadRemote(@"Parts\Bracket.ipt"));
        p.AssertAllSame();
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void New_file_on_drive_is_received(string kind)
    {
        using var p = new Pair(kind);
        p.WriteRemote(@"Arm\Arm.iam", "asm");
        var res = p.Compare();
        Assert.Equal(SyncAction.Receive, Pair.Row(res, @"Arm\Arm.iam").Action);
        p.Sync(res);
        Assert.Equal("asm", p.ReadLocal(@"Arm\Arm.iam"));
        p.AssertAllSame();
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Change_here_is_sent(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        p.WriteLocal("A.ipt", "v2 is longer");
        var res = p.Compare();
        Assert.Equal(ChangeKind.ChangedHere, Pair.Row(res, "A.ipt").Change);
        p.Sync(res);
        Assert.Equal("v2 is longer", p.ReadRemote("A.ipt"));
        p.AssertAllSame();
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Change_on_drive_is_received_and_old_local_copy_is_kept(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        p.WriteRemote("A.ipt", "teammate's v2");
        var res = p.Compare();
        Assert.Equal(ChangeKind.ChangedOnDrive, Pair.Row(res, "A.ipt").Change);
        p.Sync(res);
        Assert.Equal("teammate's v2", p.ReadLocal("A.ipt"));
        Assert.Single(Directory.GetFiles(Path.Combine(p.Local, ".cadsync", "versions"), "A.ipt", SearchOption.AllDirectories));
        p.AssertAllSame();
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Same_size_edit_is_still_detected_by_date(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "aaaa");
        p.SyncAll();
        p.WriteLocal("A.ipt", "bbbb");
        Assert.Equal(SyncAction.Send, Pair.Row(p.Compare(), "A.ipt").Action);
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Delete_here_deletes_on_drive(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal(@"Old\A.ipt", "v1");
        p.SyncAll();
        p.DeleteLocal(@"Old\A.ipt");
        var res = p.Compare();
        Assert.Equal(ChangeKind.DeletedHere, Pair.Row(res, @"Old\A.ipt").Change);
        Assert.Equal(SyncAction.DeleteOnDrive, Pair.Row(res, @"Old\A.ipt").Action);
        p.Sync(res);
        Assert.False(p.RemoteExists(@"Old\A.ipt"));
        Assert.Empty(p.Compare().Rows);
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Delete_on_drive_deletes_here(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        p.DeleteRemote("A.ipt");
        var res = p.Compare();
        Assert.Equal(SyncAction.DeleteHere, Pair.Row(res, "A.ipt").Action);
        p.Sync(res);
        Assert.False(p.LocalExists("A.ipt"));
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Any_file_type_is_synced(string kind)
    {
        using var p = new Pair(kind);
        var names = new[] { "Robot.ipj", "a.ipt", "b.iam", "c.idw", "d.ipn", "motor.step", "spec.pdf", "BOM.xlsx", "pic.png", "notes.txt", "noext" };
        foreach (var f in names) p.WriteLocal(f, f);
        p.SyncAll();
        Assert.All(names, n => Assert.True(p.RemoteExists(n)));
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Inventor_backups_and_temp_files_are_ignored(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal(@"OldVersions\A.0001.ipt", "backup");
        p.WriteLocal(@"Sub\OldVersions\B.0002.ipt", "backup");
        p.WriteLocal("~A.ipt", "temp");
        p.WriteLocal("Robot.ipj.lck", "lock");
        p.WriteLocal("desktop.ini", "x");
        p.WriteRemote(@"OldVersions\C.0001.ipt", "backup on drive");
        p.WriteLocal("A.ipt", "real");
        Assert.Equal(["A.ipt"], p.Compare().Rows.Select(r => r.RelativePath));
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Upper_and_lower_case_names_are_the_same_file(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal(@"Parts\Bracket.ipt", "same");
        p.WriteRemote(@"parts\bracket.IPT", "same");
        var row = Assert.Single(p.Compare().Rows);
        Assert.Equal(SyncAction.Nothing, row.Action);
    }

    [Fact]
    public void Unchanged_files_are_not_uploaded_again()
    {
        using var p = new Pair("drive");
        p.WriteLocal("A.ipt", "a");
        p.WriteLocal("B.ipt", "b");
        p.SyncAll();
        Assert.Equal(2, p.Fake!.Uploads);
        p.WriteLocal("A.ipt", "a2");
        p.SyncAll();
        Assert.Equal(3, p.Fake.Uploads);
    }
}

public class ConflictTests
{
    [Theory, InlineData("folder"), InlineData("drive")]
    public void Changed_on_both_sides_is_a_conflict_and_skipped_by_default(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        p.WriteLocal("A.ipt", "mine");
        p.WriteRemote("A.ipt", "theirs (newer)");
        var res = p.Compare();
        var row = Pair.Row(res, "A.ipt");
        Assert.True(row.IsConflict);
        Assert.Equal(SyncAction.Skip, row.Action);
        Assert.Equal(SyncAction.Receive, row.Suggested);
        Assert.Equal(1, res.Conflicts);

        p.Sync(res);
        Assert.Equal("mine", p.ReadLocal("A.ipt"));
        Assert.Equal("theirs (newer)", p.ReadRemote("A.ipt"));
        Assert.True(Pair.Row(p.Compare(), "A.ipt").IsConflict);
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void User_can_resolve_a_conflict_and_theirs_stays_restorable(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        p.WriteRemote("A.ipt", "theirs");
        p.WriteLocal("A.ipt", "mine (newest)");
        var res = p.Compare();
        Pair.Row(res, "A.ipt").Action = SyncAction.Send;
        var report = p.Sync(res, "keep mine");
        Assert.Equal("mine (newest)", p.ReadRemote("A.ipt"));
        p.AssertAllSame();

        // Their version can still be recovered from History.
        var file = Assert.Single(report.History!.Files);
        var dest = Path.Combine(p.Root, "theirs.ipt");
        p.Remote.DownloadPreviousAsync(file.PreviousRef!, dest, default).GetAwaiter().GetResult();
        Assert.Equal("theirs", File.ReadAllText(dest));
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void First_sync_identical_files_with_different_dates_are_same_and_stay_same(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "identical");
        p.WriteRemote("A.ipt", "identical");
        var res = p.Compare();
        Assert.Equal(SyncAction.Nothing, Pair.Row(res, "A.ipt").Action);
        p.Sync(res);
        Assert.Equal(SyncAction.Nothing, Pair.Row(p.Compare(), "A.ipt").Action);
        p.WriteLocal("A.ipt", "edited");
        Assert.Equal(SyncAction.Send, Pair.Row(p.Compare(), "A.ipt").Action);
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void First_sync_different_files_are_a_conflict(string kind)
    {
        using var p = new Pair(kind);
        p.WriteRemote("A.ipt", "drive copy");
        p.WriteLocal("A.ipt", "pc copy!");
        var row = Pair.Row(p.Compare(), "A.ipt");
        Assert.True(row.IsConflict);
        Assert.Equal(SyncAction.Send, row.Suggested);
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Deleted_on_drive_but_edited_here_is_a_conflict_not_a_delete(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        p.DeleteRemote("A.ipt");
        p.WriteLocal("A.ipt", "my new work");
        var row = Pair.Row(p.Compare(), "A.ipt");
        Assert.True(row.IsConflict);
        Assert.Equal(SyncAction.Skip, row.Action);
        Assert.Equal(SyncAction.Send, row.Suggested);
    }
}

public class SafetyTests
{
    [Theory, InlineData("folder"), InlineData("drive")]
    public void File_changed_on_drive_after_compare_is_not_overwritten(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        p.WriteLocal("A.ipt", "v2");
        var res = p.Compare();
        p.WriteRemote("A.ipt", "teammate saved meanwhile");
        var report = p.Sync(res);
        var (_, error) = Assert.Single(report.Failed);
        Assert.Contains("Compare again", error);
        Assert.Equal("teammate saved meanwhile", p.ReadRemote("A.ipt"));
    }

    [Fact]
    public void File_open_in_another_program_reports_a_clear_error()
    {
        using var p = new Pair();
        p.WriteRemote("A.ipt", "v1");
        p.WriteLocal("B.ipt", "b");
        p.SyncAll();
        p.WriteRemote("A.ipt", "v2!");
        var res = p.Compare();
        SyncReport report;
        using (new FileStream(Path.Combine(p.Local, "A.ipt"), FileMode.Open, FileAccess.Read, FileShare.None))
            report = p.Sync(res);
        var (_, error) = Assert.Single(report.Failed);
        Assert.Contains("open in another program", error);
        Assert.Equal("v1", p.ReadLocal("A.ipt"));
        Assert.Empty(Directory.GetFiles(p.Local, ExcludeFilter.TempPrefix + "*"));
    }

    [Fact]
    public void Switching_to_a_different_team_folder_starts_fresh()
    {
        using var p = new Pair();
        p.WriteLocal("A.ipt", "v1");
        p.SyncAll();
        var other = new FolderRemote(Path.Combine(p.Root, "other-drive"));
        Directory.CreateDirectory(other.Root);
        var res = Comparer.CompareAsync(p.Local, other, new ExcludeFilter([]), SyncDatabase.Load(p.Local, other.Identity))
            .GetAwaiter().GetResult();
        // Without the reset this would look like "deleted on Drive" and delete the local file.
        Assert.Equal(SyncAction.Send, Assert.Single(res.Rows).Action);
    }

    [Fact]
    public void Folder_remote_keeps_replaced_and_deleted_files_in_versions()
    {
        using var p = new Pair();
        p.WriteLocal("A.ipt", "v1");
        p.WriteLocal("B.ipt", "b");
        p.SyncAll();
        p.WriteLocal("A.ipt", "v2");
        p.DeleteLocal("B.ipt");
        p.SyncAll();
        var versions = Path.Combine(p.RemoteDir, ".cadsync", "versions");
        Assert.Equal("v1", File.ReadAllText(Assert.Single(Directory.GetFiles(versions, "A.ipt", SearchOption.AllDirectories))));
        Assert.Equal("b", File.ReadAllText(Assert.Single(Directory.GetFiles(versions, "B.ipt", SearchOption.AllDirectories))));
    }

    [Fact]
    public void Drive_keeps_replaced_versions_and_trashes_deleted_files()
    {
        using var p = new Pair("drive");
        p.WriteLocal("A.ipt", "v1");
        p.WriteLocal("B.ipt", "b");
        p.SyncAll();
        p.WriteLocal("A.ipt", "v2");
        p.DeleteLocal("B.ipt");
        p.SyncAll();
        Assert.Equal(1, p.Fake!.RevisionCount("A.ipt"));
        Assert.Equal(1, p.Fake.TrashCount);
    }
}

public class HistoryTests
{
    [Theory, InlineData("folder"), InlineData("drive")]
    public void Sending_writes_a_history_entry_with_name_and_message(string kind)
    {
        using var p = new Pair(kind) { User = "Priya" };
        p.WriteLocal(@"Intake\Plate.ipt", "plate");
        p.WriteLocal(@"Intake\Old.ipt", "old");
        p.SyncAll("first");
        p.DeleteLocal(@"Intake\Old.ipt");
        p.WriteLocal(@"Intake\Plate.ipt", "lighter plate");
        p.SyncAll("Lighten intake plate");

        var log = p.Remote.LoadHistoryAsync(100, default).GetAwaiter().GetResult();
        Assert.Equal(2, log.Count);
        var latest = log[0];
        Assert.Equal("Priya", latest.User);
        Assert.Equal("Lighten intake plate", latest.Message);
        Assert.Contains(latest.Files, f => f.Path == @"Intake\Plate.ipt" && f.Change == "updated");
        Assert.Contains(latest.Files, f => f.Path == @"Intake\Old.ipt" && f.Change == "deleted");
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Restoring_an_old_version_then_syncing_sends_it_back(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "good");
        p.SyncAll("v1");
        p.WriteLocal("A.ipt", "broken");
        p.SyncAll("oops");
        var oops = p.Remote.LoadHistoryAsync(10, default).GetAwaiter().GetResult()[0];
        HistoryLog.RestorePreviousAsync(p.Local, p.Remote, oops.Files.Single(), default).GetAwaiter().GetResult();
        Assert.Equal("good", p.ReadLocal("A.ipt"));
        var res = p.Compare();
        Assert.Equal(SyncAction.Send, Pair.Row(res, "A.ipt").Action);
        p.Sync(res, "Restore A");
        Assert.Equal("good", p.ReadRemote("A.ipt"));
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Restoring_a_deleted_file(string kind)
    {
        using var p = new Pair(kind);
        p.WriteLocal("A.ipt", "keep me");
        p.SyncAll();
        p.DeleteLocal("A.ipt");
        var report = p.SyncAll("delete");
        HistoryLog.RestorePreviousAsync(p.Local, p.Remote, report.History!.Files.Single(), default).GetAwaiter().GetResult();
        Assert.Equal("keep me", p.ReadLocal("A.ipt"));
        Assert.Equal(SyncAction.Send, Pair.Row(p.Compare(), "A.ipt").Action);
    }

    [Theory, InlineData("folder"), InlineData("drive")]
    public void Receiving_only_writes_no_history(string kind)
    {
        using var p = new Pair(kind);
        p.WriteRemote("A.ipt", "a");
        p.SyncAll();
        Assert.Empty(p.Remote.LoadHistoryAsync(10, default).GetAwaiter().GetResult());
    }
}

public class FilterAndSettingsTests
{
    [Theory]
    [InlineData(@"Renders\shot.png", true)]
    [InlineData(@"A\Renders\shot.png", true)]
    [InlineData(@"Archive\old.ipt", true)]
    [InlineData(@"Archive\old.iam", false)]
    [InlineData(@"Vendor\motor.stp", true)]
    [InlineData(@"Parts\Bracket.ipt", false)]
    public void Custom_patterns(string path, bool excluded)
    {
        var f = new ExcludeFilter(["Renders\\", @"Archive\*.ipt", "*.stp"]);
        var parts = path.Split('\\');
        bool folderHit = false;
        for (int i = 0; i < parts.Length - 1; i++)
            folderHit |= f.IsFolderExcluded(parts[i], string.Join('\\', parts[..(i + 1)]));
        Assert.Equal(excluded, folderHit || f.IsFileExcluded(parts[^1], path));
    }

    [Fact]
    public void Settings_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var s = new AppSettings
            {
                UserName = "Sam", LocalFolder = @"C:\CAD", GoogleAccount = "sam@example.com",
                GoogleDriveId = "0AB", GoogleDriveName = "FRC Team Shared Drive", GoogleFolderId = "fid", GoogleFolderPath = @"\2027",
            };
            s.Save(path);
            var t = AppSettings.Load(path);
            Assert.Equal("Sam", t.UserName);
            Assert.True(t.UsesGoogle);
            Assert.True(t.RemoteChosen);
            Assert.Contains("FRC Team Shared Drive", t.RemoteDescription);
            Assert.Contains(@"OldVersions\", t.Excludes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Old_settings_with_only_a_folder_keep_using_the_folder()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, """{"UserName":"Sam","LocalFolder":"C:\\CAD","DriveFolder":"G:\\My Drive\\TeamCAD"}""");
            var s = AppSettings.Load(path);
            Assert.False(s.UsesGoogle);
            Assert.Equal(@"G:\My Drive\TeamCAD", s.RemoteDescription);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FreeFileSync_files_are_ignored_and_added_to_old_settings_once()
    {
        var f = new ExcludeFilter(ExcludeFilter.Defaults);
        Assert.True(f.IsFileExcluded("sync.ffs_db", "sync.ffs_db"));
        Assert.True(f.IsFileExcluded("sync.ffs_lock", @"Robot\sync.ffs_lock"));
        Assert.False(f.IsFileExcluded("Robot.ipt", "Robot.ipt"));

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, """{"UserName":"Sam","Excludes":["OldVersions\\","~*"]}""");
            var s = AppSettings.Load(path);
            Assert.Contains("*.ffs_*", s.Excludes);
            s.Excludes.Remove("*.ffs_*");   // user deliberately removes it
            s.Save(path);
            Assert.DoesNotContain("*.ffs_*", AppSettings.Load(path).Excludes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Google_client_file_must_be_a_desktop_app()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var web = Path.Combine(dir, "web.json");
            File.WriteAllText(web, """{"web":{"client_id":"x","client_secret":"y"}}""");
            Assert.Throws<InvalidDataException>(() => GoogleClient.Import(web));
            var junk = Path.Combine(dir, "junk.json");
            File.WriteAllText(junk, "not json");
            Assert.Throws<InvalidDataException>(() => GoogleClient.Import(junk));
        }
        finally { Directory.Delete(dir, true); }
    }
}
