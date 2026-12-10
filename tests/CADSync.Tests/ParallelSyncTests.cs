using System.Net;
using CADSync.Core;
using Google;
using Google.Apis.Requests;

namespace CADSync.Tests;

/// <summary>
/// Several files sync at the same time on Google Drive, and temporary errors are retried.
/// These tests use the fake Drive with a small delay per request, so transfers really overlap.
/// </summary>
public class ParallelSyncTests
{
    private static readonly TimeSpan[] FastRetries = [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)];

    private static Pair ParallelPair(int parallel = 6)
    {
        var p = new Pair("drive");
        p.Fake!.MaxParallelTransfers = parallel;
        p.Fake.Latency = TimeSpan.FromMilliseconds(15);
        return p;
    }

    private static SyncReport Run(Pair p, CompareResult res, string? message = null, IProgress<SyncProgress>? progress = null,
        CancellationToken ct = default) =>
        new SyncRunner(p.Local, p.Remote, p.Db(), p.User) { RetryDelays = FastRetries }
            .RunAsync(res.Rows, message, progress, ct).GetAwaiter().GetResult();

    private static GoogleApiException ApiError(HttpStatusCode code, string reason) =>
        new("drive", "test error") { HttpStatusCode = code, Error = new RequestError { Code = (int)code, Errors = [new SingleError { Reason = reason }] } };

    [Fact]
    public void Many_files_in_both_directions_sync_correctly_in_parallel()
    {
        using var p = ParallelPair();
        for (int i = 0; i < 40; i++) p.WriteLocal($@"Robot\Sub{i % 5}\Part{i}.ipt", "local " + i);
        for (int i = 0; i < 30; i++) p.WriteRemote($@"Field\Area{i % 3}\Piece{i}.ipt", "remote " + i);
        p.SyncAll("first");
        p.AssertAllSame();

        // Second round: edits, new files and deletes on both sides, all in the same folders.
        for (int i = 0; i < 10; i++) p.WriteLocal($@"Robot\Sub{i % 5}\Part{i}.ipt", "edited here " + i);
        for (int i = 10; i < 20; i++) p.DeleteLocal($@"Robot\Sub{i % 5}\Part{i}.ipt");
        for (int i = 0; i < 10; i++) p.WriteRemote($@"Field\Area{i % 3}\Piece{i}.ipt", "edited on drive " + i);
        for (int i = 10; i < 20; i++) p.DeleteRemote($@"Field\Area{i % 3}\Piece{i}.ipt");
        for (int i = 0; i < 10; i++) p.WriteRemote($@"Robot\Sub{i % 5}\FromDrive{i}.ipt", "new on drive " + i);

        int uploadsBefore = p.Fake!.Uploads;
        var res = p.Compare();
        var report = Run(p, res, "second");
        Assert.Empty(report.Failed);
        Assert.Equal(50, report.Done.Count);
        Assert.Equal(10, p.Fake.Uploads - uploadsBefore);   // each changed file sent exactly once
        Assert.True(p.Fake.PeakConcurrency > 1, "transfers should overlap");
        p.AssertAllSame();
        Assert.Equal("edited here 3", p.ReadRemote(@"Robot\Sub3\Part3.ipt"));
        Assert.Equal("edited on drive 4", p.ReadLocal(@"Field\Area1\Piece4.ipt"));
        Assert.False(p.LocalExists(@"Field\Area1\Piece10.ipt"));
        Assert.False(p.RemoteExists(@"Robot\Sub0\Part10.ipt"));

        // History lists the files in path order, not in whatever order they finished.
        var entry = p.Remote.LoadHistoryAsync(1, default).GetAwaiter().GetResult()[0];
        Assert.Equal(20, entry.Files.Count);
        Assert.Equal(entry.Files.Select(f => f.Path).OrderBy(x => x, StringComparer.OrdinalIgnoreCase), entry.Files.Select(f => f.Path));

        // And nothing is left to do.
        Assert.Empty(p.Compare().Pending);
    }

    [Fact]
    public void Progress_reports_every_file_starting_and_finishing_and_counts_only_go_up()
    {
        using var p = ParallelPair();
        for (int i = 0; i < 25; i++) p.WriteLocal($@"A\f{i}.ipt", new string('x', 100 + i));
        var reports = new List<SyncProgress>();
        var progress = new SyncProgressRecorder(reports);
        var report = Run(p, p.Compare(), progress: progress);
        Assert.Equal(25, report.Done.Count);
        Assert.Equal(25, reports.Count(r => r.State == RowState.Started));
        Assert.Equal(25, reports.Count(r => r.State == RowState.Done));
        for (int i = 1; i < reports.Count; i++)
        {
            Assert.True(reports[i].Done >= reports[i - 1].Done);
            Assert.True(reports[i].BytesDone >= reports[i - 1].BytesDone);
        }
        Assert.Equal(25, reports[^1].Done);
        Assert.Equal(reports[^1].BytesTotal, reports[^1].BytesDone);
    }

    [Theory]
    [InlineData("network")]
    [InlineData("busy")]
    [InlineData("server")]
    [InlineData("timeout")]
    public void Temporary_errors_are_retried_and_the_file_still_syncs(string kind)
    {
        using var p = ParallelPair();
        p.WriteLocal(@"A\part.ipt", "v1");
        Exception error = kind switch
        {
            "network" => new HttpRequestException("connection reset"),
            "busy" => ApiError(HttpStatusCode.Forbidden, "userRateLimitExceeded"),
            "server" => ApiError(HttpStatusCode.ServiceUnavailable, "backendError"),
            _ => new TaskCanceledException("timed out"),
        };
        p.Fake!.FailBefore[@"A\part.ipt"] = new Queue<Exception>([error, error]);
        var report = Run(p, p.Compare());
        Assert.Empty(report.Failed);
        Assert.Equal(3, p.Fake.Attempts(@"A\part.ipt"));
        Assert.Equal(1, p.Fake.Uploads);
        p.AssertAllSame();
    }

    [Fact]
    public void Real_errors_are_not_retried()
    {
        using var p = ParallelPair();
        p.WriteLocal("part.ipt", "v1");
        p.Fake!.FailBefore["part.ipt"] = new Queue<Exception>([ApiError(HttpStatusCode.Forbidden, "insufficientFilePermissions")]);
        var report = Run(p, p.Compare());
        var failure = Assert.Single(report.Failed);
        Assert.Contains("permission", failure.Error);
        Assert.Equal(1, p.Fake.Attempts("part.ipt"));
        Assert.False(p.RemoteExists("part.ipt"));
    }

    [Fact]
    public void A_file_that_keeps_failing_gives_up_after_a_few_tries_and_the_rest_still_sync()
    {
        using var p = ParallelPair();
        p.WriteLocal("bad.ipt", "x");
        p.WriteLocal("good.ipt", "y");
        var err = new HttpRequestException("offline");
        p.Fake!.FailBefore["bad.ipt"] = new Queue<Exception>([err, err, err, err, err]);
        var report = Run(p, p.Compare());
        var failure = Assert.Single(report.Failed);
        Assert.Equal("bad.ipt", failure.Row.RelativePath);
        Assert.Contains("internet", failure.Error);
        Assert.Equal(4, p.Fake.Attempts("bad.ipt"));   // first try + 3 retries
        Assert.True(p.RemoteExists("good.ipt"));
        // Next time it works: the failed file is still pending, nothing else.
        var again = p.Compare();
        Assert.Equal("bad.ipt", Assert.Single(again.Pending).RelativePath);
    }

    [Fact]
    public void Upload_that_went_through_but_lost_its_reply_is_not_sent_twice()
    {
        using var p = ParallelPair();
        p.WriteLocal("part.ipt", "v1");
        p.Fake!.FailAfterUpload["part.ipt"] = new Queue<Exception>([new HttpRequestException("reply lost")]);
        var report = Run(p, p.Compare());
        // The retry notices the file is already there and stops instead of uploading again.
        var failure = Assert.Single(report.Failed);
        Assert.Contains("Compare again", failure.Error);
        Assert.Equal(1, p.Fake.Uploads);
        // Comparing again shows both copies are the same.
        Assert.Empty(p.Compare().Pending);
        p.AssertAllSame();
    }

    [Fact]
    public void Stopping_a_parallel_sync_keeps_everything_consistent()
    {
        using var p = ParallelPair(parallel: 3);
        p.Fake!.Latency = TimeSpan.FromMilliseconds(40);
        for (int i = 0; i < 40; i++) p.WriteLocal($@"A\f{i:00}.ipt", "data " + i);
        using var cts = new CancellationTokenSource();
        int finished = 0;
        var progress = new Inline<SyncProgress>(r =>
        {
            if (r.State == RowState.Done && Interlocked.Increment(ref finished) == 8) cts.Cancel();
        });
        var report = Run(p, p.Compare(), progress: progress, ct: cts.Token);
        Assert.True(report.Cancelled);
        Assert.InRange(report.Done.Count, 8, 39);
        Assert.Empty(report.Failed);
        // What was sent is remembered; the rest is still to send. Nothing is half-done.
        var again = p.Compare();
        Assert.Equal(40 - report.Done.Count, again.Pending.Count());
        Assert.All(again.Pending, r => Assert.Equal(SyncAction.Send, r.Action));
        Run(p, again);
        p.AssertAllSame();
        Assert.Equal(40, p.Fake.Uploads);
    }

    [Fact]
    public void Local_deletes_wait_until_downloads_into_the_same_folder_are_done()
    {
        using var p = ParallelPair();
        p.WriteRemote(@"Sub\old.ipt", "old");
        p.SyncAll();
        // A teammate deleted the only file in Sub and added another one there.
        p.DeleteRemote(@"Sub\old.ipt");
        p.WriteRemote(@"Sub\new.ipt", "new");
        var report = Run(p, p.Compare());
        Assert.Empty(report.Failed);
        Assert.False(p.LocalExists(@"Sub\old.ipt"));
        Assert.Equal("new", p.ReadLocal(@"Sub\new.ipt"));
    }

    [Fact]
    public void Which_errors_count_as_temporary()
    {
        Assert.True(SyncRunner.IsTemporary(ApiError(HttpStatusCode.Forbidden, "rateLimitExceeded")));
        Assert.True(SyncRunner.IsTemporary(ApiError(HttpStatusCode.TooManyRequests, "rateLimitExceeded")));
        Assert.True(SyncRunner.IsTemporary(ApiError(HttpStatusCode.InternalServerError, "backendError")));
        Assert.True(SyncRunner.IsTemporary(new HttpRequestException("x")));
        Assert.False(SyncRunner.IsTemporary(ApiError(HttpStatusCode.Forbidden, "insufficientFilePermissions")));
        Assert.False(SyncRunner.IsTemporary(ApiError(HttpStatusCode.NotFound, "notFound")));
        Assert.False(SyncRunner.IsTemporary(new StaleFileException()));
        Assert.False(SyncRunner.IsTemporary(new UnauthorizedAccessException()));
        Assert.False(SyncRunner.IsTemporary(new IOException("The process cannot access the file because it is being used by another process.")));

        Assert.Contains("busy", SyncRunner.Explain(ApiError(HttpStatusCode.Forbidden, "userRateLimitExceeded")));
        Assert.Contains("permission", SyncRunner.Explain(ApiError(HttpStatusCode.Forbidden, "insufficientFilePermissions")));
        Assert.Contains("full", SyncRunner.Explain(ApiError(HttpStatusCode.Forbidden, "storageQuotaExceeded")));
        Assert.Contains("too long", SyncRunner.Explain(new TaskCanceledException()));
    }

    /// <summary>Records progress reports as they happen (System.Progress would post them later).</summary>
    private sealed class SyncProgressRecorder(List<SyncProgress> list) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) { lock (list) list.Add(value); }
    }

    private sealed class Inline<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
