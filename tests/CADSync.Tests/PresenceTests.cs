using CADSync.Core;

namespace CADSync.Tests;

/// <summary>
/// Two people syncing the same team copy: only one at a time, everyone sees who it is,
/// and a sync that died (crash, laptop closed) never blocks the team for long.
/// </summary>
public class PresenceTests
{
    /// <summary>A clock tests can move forward.</summary>
    private sealed class TestClock
    {
        public DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        public void Add(TimeSpan t) => Now += t;
    }

    private static SyncPresence Pc(FakeDrive drive, string user, string machine, TestClock clock, int pid = 100) =>
        new(drive, user, user.ToLowerInvariant() + "@team.org", machine)
        {
            Clock = () => clock.Now,
            ProcessId = pid,
            ProcessRunning = _ => true,
            HeartbeatEvery = TimeSpan.FromHours(1),   // tests beat by hand
            SettleChecks = [],
        };

    private static T Wait<T>(Task<T> t) => t.GetAwaiter().GetResult();

    [Fact]
    public void Second_person_waits_while_the_first_syncs_and_can_go_after()
    {
        var drive = new FakeDrive();
        var clock = new TestClock();
        var alex = Pc(drive, "Alex", "ALEX-PC", clock);
        var sam = Pc(drive, "Sam", "SAM-LAPTOP", clock);

        Assert.Empty(Wait(alex.TryStartAsync(120, default)));
        alex.Report(40, 120);

        var blocked = Wait(sam.TryStartAsync(10, default));
        Assert.Single(blocked);
        Assert.Equal("Alex (ALEX-PC) is syncing: 0 of 120 files", blocked[0].Describe());
        Assert.Single(Wait(sam.OthersAsync(default)));
        Assert.Empty(Wait(alex.OthersAsync(default)));   // you don't see yourself

        alex.StopAsync().GetAwaiter().GetResult();
        Assert.Equal(0, drive.ActiveNoteCount);
        Assert.Empty(Wait(sam.OthersAsync(default)));
        Assert.Empty(Wait(sam.TryStartAsync(10, default)));
        Assert.NotEmpty(Wait(alex.TryStartAsync(5, default)));
        sam.StopAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Teammates_see_progress_through_the_heartbeat()
    {
        var drive = new FakeDrive();
        var clock = new TestClock();
        var alex = Pc(drive, "Alex", "ALEX-PC", clock);
        alex.HeartbeatEvery = TimeSpan.FromMilliseconds(20);
        var sam = Pc(drive, "Sam", "SAM-LAPTOP", clock);

        Assert.Empty(await alex.TryStartAsync(120, default));
        alex.Report(75, 120);
        for (int i = 0; i < 100; i++)
        {
            await Task.Delay(20);
            var seen = await sam.OthersAsync(default);
            if (seen.Single().Done == 75) break;
        }
        Assert.Equal("Alex (ALEX-PC) is syncing: 75 of 120 files", (await sam.OthersAsync(default)).Single().Describe());
        await alex.StopAsync();
    }

    [Fact]
    public async Task Pressing_sync_at_the_same_moment_lets_exactly_one_go()
    {
        for (int round = 0; round < 20; round++)
        {
            var drive = new FakeDrive();
            var clock = new TestClock();
            // Both PCs look for notes at the same instant (both see nobody), then both write theirs.
            var bothLooked = new TaskCompletionSource();
            int looks = 0;
            drive.BeforeListActive = async () =>
            {
                if (Interlocked.Increment(ref looks) <= 2)
                {
                    if (looks == 2) bothLooked.TrySetResult();
                    await bothLooked.Task;
                }
            };
            var alex = Pc(drive, "Alex", "ALEX-PC", clock);
            var sam = Pc(drive, "Sam", "SAM-LAPTOP", clock);

            var results = await Task.WhenAll(
                Task.Run(() => alex.TryStartAsync(10, default)),
                Task.Run(() => sam.TryStartAsync(10, default)));

            Assert.Equal(1, results.Count(r => r.Count == 0));   // exactly one may sync
            Assert.Equal(1, results.Count(r => r.Count == 1));   // the other is told who
            Assert.Equal(1, drive.ActiveNoteCount);               // the loser removed its note
            await alex.StopAsync();
            await sam.StopAsync();
        }
    }

    [Fact]
    public void A_sync_that_died_stops_blocking_after_a_while()
    {
        var drive = new FakeDrive();
        var clock = new TestClock();
        var alex = Pc(drive, "Alex", "ALEX-PC", clock);
        var sam = Pc(drive, "Sam", "SAM-LAPTOP", clock);
        Assert.Empty(Wait(alex.TryStartAsync(10, default)));
        // Alex's laptop goes to sleep: no more heartbeats (we never StopAsync).

        Assert.NotEmpty(Wait(sam.TryStartAsync(10, default)));
        clock.Add(TimeSpan.FromSeconds(60));
        Assert.NotEmpty(Wait(sam.TryStartAsync(10, default)));   // still within the grace time
        clock.Add(TimeSpan.FromSeconds(40));
        Assert.Empty(Wait(sam.TryStartAsync(10, default)));      // 100 s without a sign of life
        Wait(Task.Run(async () => { await sam.StopAsync(); return 0; }));
    }

    [Fact]
    public void A_note_left_long_ago_is_ignored_right_away()
    {
        var drive = new FakeDrive();
        var clock = new TestClock();
        var old = new ActiveSync { User = "Alex", Machine = "ALEX-PC", ProcessId = 5, Beat = 7,
            StartedUtc = clock.Now.AddHours(-3), HeartbeatUtc = clock.Now.AddHours(-2) };
        drive.SaveActiveSyncAsync(null, old, default).GetAwaiter().GetResult();
        drive.ServerNow = clock.Now.AddHours(-2);   // and the server agrees it was written long ago
        drive.SaveActiveSyncAsync(drive.ListActiveSyncsAsync(default).Result[0].Handle, old, default).GetAwaiter().GetResult();

        var sam = Pc(drive, "Sam", "SAM-LAPTOP", clock);
        Assert.Empty(Wait(sam.OthersAsync(default)));
        Assert.Empty(Wait(sam.TryStartAsync(3, default)));
    }

    [Fact]
    public void A_slow_clock_on_the_other_pc_still_counts_as_syncing()
    {
        var drive = new FakeDrive();
        var clock = new TestClock();
        // Alex's PC clock is 10 minutes behind, but the team copy says the note was just written.
        var alexClock = new TestClock { Now = clock.Now.AddMinutes(-10) };
        drive.ServerNow = clock.Now;
        var alex = Pc(drive, "Alex", "ALEX-PC", alexClock);
        Assert.Empty(Wait(alex.TryStartAsync(10, default)));

        var sam = Pc(drive, "Sam", "SAM-LAPTOP", clock);
        Assert.NotEmpty(Wait(sam.TryStartAsync(10, default)));
    }

    [Fact]
    public void After_a_crash_your_own_old_note_does_not_block_you_or_pile_up()
    {
        var drive = new FakeDrive { ActiveDeleteForbidden = true };   // e.g. shared drive "Contributor"
        var clock = new TestClock();
        var crashed = Pc(drive, "Alex", "ALEX-PC", clock, pid: 111);
        Assert.Empty(Wait(crashed.TryStartAsync(10, default)));
        // CADSync crashed (process 111 is gone) and Alex starts it again: process 222.
        for (int run = 0; run < 3; run++)
        {
            var again = Pc(drive, "Alex", "ALEX-PC", clock, pid: 222 + run);
            again.ProcessRunning = pid => pid == 222 + run;
            Assert.Empty(Wait(again.TryStartAsync(10, default)));
            Wait(Task.Run(async () => { await again.StopAsync(); return 0; }));   // can't delete: marks it finished
            Assert.Equal(1, drive.ActiveNoteCount);
        }
        // Finished notes don't block anyone.
        var sam = Pc(drive, "Sam", "SAM-LAPTOP", clock);
        Assert.Empty(Wait(sam.OthersAsync(default)));
    }

    [Fact]
    public void Two_copies_of_cadsync_on_the_same_pc_do_not_sync_at_once()
    {
        var drive = new FakeDrive();
        var clock = new TestClock();
        var first = Pc(drive, "Alex", "ALEX-PC", clock, pid: 1);
        var second = Pc(drive, "Alex", "ALEX-PC", clock, pid: 2);   // both still running
        Assert.Empty(Wait(first.TryStartAsync(10, default)));
        Assert.NotEmpty(Wait(second.TryStartAsync(10, default)));
    }

    [Fact]
    public void Folder_team_copy_keeps_notes_in_cadsync_active()
    {
        using var p = new Pair("folder");
        var clock = new TestClock();
        var alex = new SyncPresence(p.Remote, "Alex", null, "ALEX-PC") { Clock = () => clock.Now, ProcessRunning = _ => true, SettleChecks = [] };
        var sam = new SyncPresence(p.Remote, "Sam", null, "SAM-PC") { Clock = () => clock.Now, ProcessRunning = _ => true, SettleChecks = [] };
        Assert.Empty(Wait(alex.TryStartAsync(4, default)));
        Assert.True(Directory.EnumerateFiles(Path.Combine(p.RemoteDir, ".cadsync", "active")).Any());
        Assert.NotEmpty(Wait(sam.TryStartAsync(4, default)));
        Wait(Task.Run(async () => { await alex.StopAsync(); return 0; }));
        Assert.Empty(Wait(sam.TryStartAsync(4, default)));
        Wait(Task.Run(async () => { await sam.StopAsync(); return 0; }));
        // The notes never show up as files to sync.
        p.WriteLocal("part.ipt", "x");
        Assert.DoesNotContain(p.Compare().Rows, r => r.RelativePath.Contains("active"));
    }

    [Fact]
    public void A_file_saved_again_during_its_upload_is_sent_again_next_time()
    {
        using var p = new Pair("drive");
        p.WriteLocal("arm.ipt", "v1");
        p.SyncAll();
        p.WriteLocal("arm.ipt", "v2");
        // Inventor saves v3 at the very moment v2 finishes uploading.
        p.Fake!.AfterUpload = rel => { p.Fake.AfterUpload = null; p.WriteLocal(rel, "v3 saved during upload"); };
        p.SyncAll();

        var next = p.Compare();
        Assert.Equal(SyncAction.Send, next.Rows.Single(r => r.RelativePath == "arm.ipt").Action);
        p.Sync(next);
        Assert.Equal("v3 saved during upload", p.ReadRemote("arm.ipt"));
        p.AssertAllSame();
    }
}
