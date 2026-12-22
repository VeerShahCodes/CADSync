using CADSync.Core;

namespace CADSync.Tests;

/// <summary>The real Google Drive code over real network connections that break in the middle of a sync.</summary>
public class DriveConnectionTests
{
    private sealed class Calls<T>(Action<T> f) : IProgress<T> { public void Report(T v) => f(v); }

    private static async Task<(SyncReport Report, List<SyncPause?> Pauses)> SyncAsync(string local, GoogleDriveRemote r, SyncPresence? presence = null,
        Action<SyncPause?>? onPause = null, IProgress<SyncProgress>? progress = null)
    {
        var db = SyncDatabase.Load(local, r.Identity);
        var res = await Comparer.CompareAsync(local, r, new ExcludeFilter(ExcludeFilter.Defaults), db, default);
        Assert.Empty(res.Errors);
        var pauses = new List<SyncPause?>();
        var report = await new SyncRunner(local, r, db, "Alex")
        {
            RetryDelays = [TimeSpan.FromMilliseconds(20)], PauseCheckEvery = TimeSpan.FromMilliseconds(100), Presence = presence,
            PauseStatus = new Calls<SyncPause?>(s => { lock (pauses) pauses.Add(s); onPause?.Invoke(s); }),
        }.RunAsync(res.Rows, "note", progress).WaitAsync(TimeSpan.FromSeconds(60));
        return (report, pauses);
    }

    private static string Folder() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "cadsync-net-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    [Fact]
    public async Task Upload_and_download_survive_a_cut_connection()
    {
        using var server = new DriveServer();
        string a = Folder(), b = Folder();
        try
        {
            var rnd = new Random(1);
            for (int i = 0; i < 25; i++)
            {
                var data = new byte[i < 2 ? 9_000_000 : 40_000];   // big ones are sent in several pieces
                rnd.NextBytes(data);
                var p = Path.Combine(a, "Intake" + i % 3, $"Part{i:00}.ipt");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, data);
            }

            // PC A sends; the connection breaks after a few files.
            int sent = 0;
            server.Uploaded = n => { if (n.EndsWith(".ipt") && Interlocked.Increment(ref sent) == 6) server.Disconnect(); };
            void Back(SyncPause? s) { if (s is { Offline: true }) server.Connect(); }   // comes back once the sync has paused
            var ra = server.NewRemote();
            var alex = new SyncPresence(ra, "Alex", null, "A") { SettleChecks = [] };
            Assert.Empty(await alex.TryStartAsync(25, default));
            var (up, pauses) = await SyncAsync(a, ra, alex, Back);
            await alex.StopAsync();
            Assert.True(pauses.Any(s => s is { Offline: true }), $"sent {sent} done {up.Done.Count} cancelled {up.Cancelled}: " + string.Join(" | ", up.Failed.Select(f => f.Row.RelativePath + " " + f.Error)));
            Assert.Null(pauses[^1]);
            Assert.Empty(up.Failed);          // also when only the "OK" of an upload was lost
            Assert.Equal(25, up.Done.Count);
            Assert.False(up.HistoryWaiting);

            // PC B downloads; the same happens.
            bool cut = false;
            var (down, pauses2) = await SyncAsync(b, server.NewRemote(), onPause: Back, progress: new Calls<SyncProgress>(p =>
            {
                if (p.Done >= 5 && !cut) { cut = true; server.Disconnect(); }
            }));
            Assert.Contains(pauses2, s => s is { Offline: true });
            Assert.Empty(down.Failed);
            var names = Directory.GetFiles(a, "*.ipt", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(a, f)).ToList();
            Assert.Equal(25, names.Count);
            foreach (var n in names)
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(a, n)), File.ReadAllBytes(Path.Combine(b, n)));
                Assert.Equal(1, server.FileCount(Path.GetFileName(n)));      // no duplicates on Drive
            }
            Assert.Empty(Directory.GetFiles(b, "*.tmp", SearchOption.AllDirectories));
            Assert.Empty(await server.NewRemote().ListActiveSyncsAsync(default));
            Assert.Single(await server.NewRemote().LoadHistoryAsync(10, default), h => h.Message == "note" && h.Files.Count >= 20);
        }
        finally { Directory.Delete(a, true); Directory.Delete(b, true); }
    }

    [Fact]
    public async Task Two_pcs_pressing_sync_together_over_http_lets_one_go()
    {
        using var server = new DriveServer();
        for (int i = 0; i < 5; i++)
        {
            var pcs = new[] { "Alex", "Sam" }.Select(u => new SyncPresence(server.NewRemote(), u, null, u + "-PC") { SettleChecks = [TimeSpan.FromMilliseconds(100)] }).ToList();
            var others = await Task.WhenAll(pcs.Select(p => Task.Run(() => p.TryStartAsync(1, default))));
            Assert.Equal(1, others.Count(o => o.Count == 0));
            foreach (var p in pcs) await p.StopAsync();
        }
    }
}
