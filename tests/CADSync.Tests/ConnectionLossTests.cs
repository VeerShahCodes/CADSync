using CADSync.Core;

namespace CADSync.Tests;

/// <summary>The internet drops (or the laptop sleeps) in the middle of a sync.</summary>
public class ConnectionLossTests
{
    private sealed class Calls<T>(Action<T> f) : IProgress<T> { public void Report(T v) => f(v); }
    private sealed class TestClock { public DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc); }

    private static Pair NewPair(int files)
    {
        var p = new Pair("drive");
        p.Fake!.MaxParallelTransfers = 4;
        p.Fake.Latency = TimeSpan.FromMilliseconds(3);
        for (int i = 0; i < files; i++) p.WriteLocal($"Part{i:00}.ipt", "v " + i);
        return p;
    }

    private static SyncRunner Runner(Pair p, SyncPresence? presence = null) => new(p.Local, p.Remote, p.Db(), "Alex")
    {
        RetryDelays = [TimeSpan.FromMilliseconds(1)], PauseCheckEvery = TimeSpan.FromMilliseconds(10), Presence = presence,
    };

    private static SyncPresence Presence(Pair p, string user, TestClock clock) => new(p.Remote, user, null, user + "-PC")
    {
        Clock = () => clock.Now, HeartbeatEvery = TimeSpan.FromHours(1), SettleChecks = [], ProcessRunning = _ => true,
    };

    private static async Task Until(Func<bool> ready)
    {
        for (int i = 0; i < 500 && !ready(); i++) await Task.Delay(10);
        Assert.True(ready(), "timed out");
    }

    [Fact]
    public async Task Sync_pauses_without_internet_and_finishes_when_it_is_back()
    {
        using var p = NewPair(30);
        int sent = 0;
        p.Fake!.AfterUpload = _ => { if (Interlocked.Increment(ref sent) == 10) p.Fake.Offline = true; };
        var states = new List<SyncPause?>();
        var r = Runner(p);
        r.PauseStatus = new Calls<SyncPause?>(s => { lock (states) states.Add(s); });

        var run = r.RunAsync(p.Compare().Rows, "hi");
        await Until(() => { lock (states) return states.Count > 5; });
        Assert.False(run.IsCompleted);
        p.Fake.Offline = false;
        var report = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(report.Failed);           // much longer offline than the retries allow
        Assert.Equal(30, report.Done.Count);
        Assert.True(states[0]!.Offline);
        Assert.Null(states[^1]);
        Assert.Equal(30, p.Fake.Uploads);      // nothing sent twice
        p.AssertAllSame();
    }

    [Fact]
    public async Task Stopping_while_offline_keeps_the_history_entry_for_later()
    {
        using var p = NewPair(20);
        int sent = 0;
        p.Fake!.AfterUpload = _ => { if (Interlocked.Increment(ref sent) == 5) p.Fake.Offline = true; };
        using var stop = new CancellationTokenSource();
        var r = Runner(p);
        r.PauseStatus = new Calls<SyncPause?>(s => { if (s is not null) stop.Cancel(); });

        var report = await r.RunAsync(p.Compare().Rows, "intake", null, stop.Token).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(report.Cancelled);
        Assert.True(report.HistoryWaiting);
        var outbox = new HistoryOutbox(p.Local, p.Remote.Identity);
        Assert.Equal(1, outbox.Count);
        Assert.Equal(0, new HistoryOutbox(p.Local, "another team folder").Count);
        Assert.False(await outbox.SendAsync(p.Remote));   // still offline
        Assert.Equal(1, outbox.Count);

        p.Fake.Offline = false;
        Assert.True(await outbox.SendAsync(p.Remote));
        Assert.Equal(0, outbox.Count);
        var h = Assert.Single(await p.Remote.LoadHistoryAsync(10, default));
        Assert.Equal("intake", h.Message);
        Assert.Equal(report.Done.Count, h.Files.Count);

        Assert.Empty(p.SyncAll().Failed);                 // the rest goes next time
        p.AssertAllSame();
    }

    [Theory]
    [InlineData(true)]    // Wi-Fi cut
    [InlineData(false)]   // laptop slept: no request ever failed
    public async Task Coming_back_waits_if_someone_else_started_meanwhile(bool offline)
    {
        using var p = NewPair(20);
        var clock = new TestClock();
        var alex = Presence(p, "Alex", clock);
        var sam = Presence(p, "Sam", clock);
        Assert.Empty(await alex.TryStartAsync(20, default));
        Assert.NotEmpty(await sam.TryStartAsync(1, default));   // Sam sees Alex

        bool samIn = false;
        int sent = 0;
        p.Fake!.MaxParallelTransfers = 1;
        p.Fake.AfterUpload = _ =>
        {
            if (++sent != 5) return;
            clock.Now += TimeSpan.FromSeconds(100);             // out of touch for 100 s; Sam starts
            samIn = sam.TryStartAsync(1, default).Result.Count == 0;
            p.Fake.Offline = offline;
        };
        var states = new List<SyncPause?>();
        var r = Runner(p, alex);
        r.PauseStatus = new Calls<SyncPause?>(s => { lock (states) states.Add(s); });
        var run = r.RunAsync(p.Compare().Rows, null);

        if (offline)
        {
            await Until(() => { lock (states) return states.Any(s => s is { Offline: true }); });
            p.Fake.Offline = false;
        }
        await Until(() => { lock (states) return states.Any(s => s?.Others.Count == 1 && s.Others[0].User == "Sam"); });
        Assert.True(samIn);
        await Task.Delay(60);
        Assert.Equal(5, sent);                                   // nothing sent while Sam syncs

        await sam.StopAsync();
        var report = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(20, report.Done.Count);
        Assert.NotEmpty(await sam.TryStartAsync(1, default));    // Alex holds it again
        await alex.StopAsync();
        Assert.Equal(0, p.Fake.ActiveNoteCount);
    }

    [Fact]
    public async Task Your_own_note_that_could_not_be_removed_does_not_block_you()
    {
        using var p = NewPair(1);
        var alex = Presence(p, "Alex", new TestClock());
        Assert.Empty(await alex.TryStartAsync(1, default));
        p.Fake!.Offline = true;
        await alex.StopAsync();
        p.Fake.Offline = false;
        Assert.Equal(1, p.Fake.ActiveNoteCount);
        Assert.Empty(await alex.OthersAsync(default));
        Assert.Empty(await alex.TryStartAsync(1, default));
        Assert.Equal(1, p.Fake.ActiveNoteCount);                 // reused, not piled up
    }

    [Fact]
    public async Task Folder_team_copy_that_disappears_pauses_too()
    {
        using var p = new Pair("folder");
        for (int i = 0; i < 6; i++) p.WriteLocal($"P{i}.ipt", "v" + i);
        var rows = p.Compare().Rows;
        var away = p.RemoteDir + "-away";
        Directory.Move(p.RemoteDir, away);                       // network drive disconnected
        bool paused = false;
        var r = Runner(p);
        r.PauseStatus = new Calls<SyncPause?>(s => paused |= s is { Offline: true });
        var run = Task.Run(() => r.RunAsync(rows, null));
        await Until(() => paused);
        Directory.Move(away, p.RemoteDir);
        Assert.Empty((await run.WaitAsync(TimeSpan.FromSeconds(10))).Failed);
        p.AssertAllSame();
    }
}
