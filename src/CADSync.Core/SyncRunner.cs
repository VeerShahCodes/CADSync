using System.Collections.Concurrent;
using System.Net;
using Google;

namespace CADSync.Core;

/// <summary>What just happened to <see cref="SyncProgress.Row"/>.</summary>
public enum RowState { None, Started, Done, Failed }

/// <summary>
/// Done = files finished so far (including failed ones); Failed = how many of those failed.
/// Row/State say which file just started or finished (several files can be in flight at once).
/// </summary>
public sealed record SyncProgress(int Done, int Total, long BytesDone, long BytesTotal, string CurrentFile, int Failed = 0,
    CompareRow? Row = null, RowState State = RowState.None);

public sealed class SyncReport
{
    public List<CompareRow> Done { get; } = [];
    public List<(CompareRow Row, string Error)> Failed { get; } = [];
    public bool Cancelled { get; set; }
    public HistoryEntry? History { get; set; }
}

/// <summary>
/// Carries out the actions chosen in the comparison. Safety rules:
///  * A file is only touched if both sides still look exactly as they did when you
///    pressed Compare. If someone changed it meanwhile, that file is skipped.
///  * Nothing is really deleted or overwritten. On this PC the old file is moved to
///    .cadsync\versions\; on Google Drive the old version stays in the file's
///    version history, and deleted files go to Drive's trash.
///  * Downloads go to a temp file first, so a half-copied file never appears.
/// </summary>
public sealed class SyncRunner(string localRoot, IRemoteStore remote, SyncDatabase db, string userName, string? userEmail = null)
{
    public int KeepVersionsDays { get; set; } = 30;
    private readonly string _stamp = DateTime.Now.ToString(FolderRemote.StampFormat);
    private string LocalVersions => Path.Combine(localRoot, ExcludeFilter.MetaFolder, "versions");
    private string LocalBackup => Path.Combine(LocalVersions, _stamp);

    /// <summary>Waits between retries of a file that hit a temporary problem (tests make these tiny).</summary>
    public TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    public async Task<SyncReport> RunAsync(IReadOnlyList<CompareRow> allRows, string? message,
        IProgress<SyncProgress>? progress = null, CancellationToken ct = default)
    {
        remote.BeginRun();
        var report = new SyncReport();
        var todo = allRows.Where(r => r.Action is not (SyncAction.Nothing or SyncAction.Skip)).ToList();
        long bytesTotal = todo.Sum(r => r.BytesToCopy), bytesDone = 0;
        var newStamps = new ConcurrentDictionary<CompareRow, (FileStamp Local, FileStamp Remote)>();
        var historyFiles = new List<(int Order, HistoryFile File)>();
        var order = new Dictionary<CompareRow, int>();
        for (int i = 0; i < todo.Count; i++) order[todo[i]] = i;
        var gate = new object();

        // Reports are made inside the lock so the counts only ever go up.
        void Report(CompareRow row, RowState state) =>
            progress?.Report(new SyncProgress(report.Done.Count + report.Failed.Count, todo.Count, bytesDone, bytesTotal,
                row.RelativePath, report.Failed.Count, row, state));

        async Task DoRowAsync(CompareRow row, CancellationToken token)
        {
            lock (gate) Report(row, RowState.Started);
            try
            {
                var hf = await ApplyWithRetriesAsync(row, newStamps, token);
                lock (gate)
                {
                    if (hf is not null) historyFiles.Add((order[row], hf));
                    report.Done.Add(row);
                    bytesDone += row.BytesToCopy;
                    Report(row, RowState.Done);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                // One bad file (open in Inventor, no permission, network hiccup) never stops the rest.
                lock (gate)
                {
                    report.Failed.Add((row, Explain(e)));
                    Report(row, RowState.Failed);
                }
            }
        }

        try
        {
            // Google Drive answers each request after a short delay, so several files go at once.
            // Deleting on this PC comes last, one by one: it can remove folders that became empty.
            var together = todo.Where(r => r.Action != SyncAction.DeleteHere).ToList();
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, remote.MaxParallelTransfers), CancellationToken = ct };
            await Parallel.ForEachAsync(together, parallel, async (row, token) => await DoRowAsync(row, token));
            foreach (var row in todo.Where(r => r.Action == SyncAction.DeleteHere))
            {
                ct.ThrowIfCancellationRequested();
                await DoRowAsync(row, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            report.Cancelled = true;
        }
        lock (gate)
            progress?.Report(new SyncProgress(report.Done.Count + report.Failed.Count, todo.Count, bytesDone, bytesTotal, "", report.Failed.Count));

        UpdateDatabase(allRows, report, newStamps);

        if (historyFiles.Count > 0)
        {
            report.History = new HistoryEntry(userName, Environment.MachineName, DateTime.UtcNow, (message ?? "").Trim(),
                historyFiles.OrderBy(h => h.Order).Select(h => h.File).ToList(),
                string.IsNullOrEmpty(userEmail) ? null : Team.Normalize(userEmail));
            try { await remote.WriteHistoryAsync(report.History, CancellationToken.None); }
            catch (Exception) { /* history is nice-to-have; never fail a sync over it */ }
        }
        try { await remote.FinishRunAsync(KeepVersionsDays, CancellationToken.None); } catch (Exception) { }
        FolderRemote.PruneVersions(LocalVersions, KeepVersionsDays);
        return report;
    }

    /// <summary>
    /// Try a file again after a temporary problem (Google busy, Wi-Fi dropped for a moment).
    /// Safe: every attempt first re-checks both sides, so if an earlier attempt actually got
    /// through, the file shows up as "changed after Compare" instead of being sent twice.
    /// </summary>
    private async Task<HistoryFile?> ApplyWithRetriesAsync(CompareRow row,
        ConcurrentDictionary<CompareRow, (FileStamp, FileStamp)> newStamps, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await ApplyAsync(row, newStamps, ct);
            }
            catch (Exception e) when (attempt < RetryDelays.Length && !ct.IsCancellationRequested && IsTemporary(e))
            {
                var wait = RetryDelays[attempt];
                await Task.Delay(wait + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250 + (int)wait.TotalMilliseconds / 4)), ct);
            }
        }
    }

    /// <summary>Problems that usually go away if you try again in a few seconds.</summary>
    public static bool IsTemporary(Exception e) => e switch
    {
        StaleFileException or SyncConflictException => false,
        GoogleApiException g => (int)g.HttpStatusCode is 408 or 429 or >= 500
                                || IsRateLimit(g),
        HttpRequestException => true,
        TaskCanceledException => true,   // a request timed out (our own Stop is checked separately)
        IOException io when io.Message.StartsWith("The download was incomplete", StringComparison.Ordinal) => true,
        IOException io when io.InnerException is HttpRequestException or System.Net.Sockets.SocketException => true,
        _ => false,
    };

    private static bool IsRateLimit(GoogleApiException g) =>
        g.HttpStatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
        && g.Error?.Errors?.Any(x => x.Reason is "rateLimitExceeded" or "userRateLimitExceeded") == true;

    private async Task<HistoryFile?> ApplyAsync(CompareRow row,
        ConcurrentDictionary<CompareRow, (FileStamp, FileStamp)> newStamps, CancellationToken ct)
    {
        var rel = row.RelativePath;
        var lp = Path.Combine(localRoot, rel);

        // Re-check both sides right before touching anything.
        if (!LocalMatches(lp, row.Local)) throw new StaleFileException();
        var remoteNow = await remote.StatAsync(rel, ct);
        if (remoteNow is null ? row.Remote is not null : !remoteNow.SameAs(row.Remote)) throw new StaleFileException();

        switch (row.Action)
        {
            case SyncAction.Send:
            {
                var up = await remote.UploadAsync(lp, rel, ct);
                // Remember the local file as it was when the upload started (checked above). If it
                // was saved again during the upload, the next Compare sees that and sends it again.
                newStamps[row] = (row.Local!, up.Stamp);
                return new HistoryFile(rel, row.Remote is null ? "added" : "updated", row.Local!.Size, up.PreviousRef);
            }
            case SyncAction.Receive:
            {
                Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                var tmp = FileOps.TempPathNextTo(lp);
                try
                {
                    await remote.DownloadAsync(rel, tmp, ct);
                    if (new FileInfo(tmp).Length != row.Remote!.Size)
                        throw new IOException("The download was incomplete. Try again.");
                    File.SetLastWriteTimeUtc(tmp, row.Remote.ModifiedUtc);
                    if (File.Exists(lp)) FileOps.MoveToBackup(lp, LocalBackup, rel);
                    FileOps.Retry(() => File.Move(tmp, lp));
                }
                finally
                {
                    FileOps.DeleteQuietly(tmp);
                }
                newStamps[row] = (FileStamp.Of(new FileInfo(lp)), row.Remote);
                return null;
            }
            case SyncAction.DeleteHere:
                FileOps.MoveToBackup(lp, LocalBackup, rel);
                FileOps.RemoveEmptyParents(lp, localRoot);
                return null;
            case SyncAction.DeleteOnDrive:
                return new HistoryFile(rel, "deleted", 0, await remote.DeleteAsync(rel, ct));
            default:
                return null;
        }
    }

    private static bool LocalMatches(string path, FileStamp? expected)
    {
        var f = new FileInfo(path);
        if (!f.Exists) return expected is null;
        return expected is not null && expected.SameAs(FileStamp.Of(f));
    }

    private void UpdateDatabase(IReadOnlyList<CompareRow> allRows, SyncReport report,
        ConcurrentDictionary<CompareRow, (FileStamp Local, FileStamp Remote)> newStamps)
    {
        var done = report.Done.ToHashSet();
        foreach (var row in allRows)
        {
            if (row.Action == SyncAction.Nothing && row.Local is not null && row.Remote is not null)
                db.Entries[row.RelativePath] = new(row.Local, row.Remote);
            else if (done.Contains(row) && newStamps.TryGetValue(row, out var s))
                db.Entries[row.RelativePath] = new(s.Local, s.Remote);
            else if (done.Contains(row))  // deleted on one side
                db.Entries.Remove(row.RelativePath);
        }
        // Forget files that no longer exist anywhere.
        var present = allRows.Select(r => r.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in db.Entries.Keys.Where(k => !present.Contains(k)).ToList())
            db.Entries.Remove(gone);
        db.Save();
    }

    /// <summary>Turn an exception into a sentence a teammate can act on.</summary>
    public static string Explain(Exception e)
    {
        switch (e)
        {
            case StaleFileException or SyncConflictException:
                return e.Message;
            case GoogleApiException g when IsRateLimit(g) || g.HttpStatusCode is HttpStatusCode.TooManyRequests:
                return "Google Drive is busy (too many requests right now). Wait a minute, then press Compare and Sync again.";
            case GoogleApiException g when (int)g.HttpStatusCode >= 500:
                return "Google Drive had a temporary problem. Press Compare and Sync again in a minute.";
            case GoogleApiException g when g.HttpStatusCode is HttpStatusCode.Forbidden:
                return g.Error?.Errors?.Any(x => x.Reason is "storageQuotaExceeded" or "teamDriveFileLimitExceeded") == true
                    ? "Google Drive is full."
                    : "You don't have permission to change this on Google Drive. Ask for Editor (or Content manager) access.";
            case GoogleApiException g when g.HttpStatusCode is HttpStatusCode.NotFound:
                return "Not found on Google Drive. Someone may have just moved or deleted it. Press Compare again.";
            case GoogleApiException g:
                return "Google Drive error: " + (g.Error?.Message ?? g.Message);
            case HttpRequestException:
                return "Couldn't reach Google Drive. Check your internet connection and try again.";
            case TaskCanceledException:
                return "Google Drive took too long to answer. Check your internet connection and try again.";
            case FileNotFoundException:
                return e.Message;
            case UnauthorizedAccessException:
                return "Windows denied access (read-only file or no permission).";
        }
        const int sharingViolation = 32, lockViolation = 33;
        if (e is IOException && (e.HResult & 0xFFFF) is sharingViolation or lockViolation)
            return "The file is open in another program (Inventor?). Close it and sync again.";
        return e.Message;
    }
}

public sealed class StaleFileException()
    : Exception("This file changed after you pressed Compare. Press Compare again.");

/// <summary>Two people changed the same thing at the same moment; the message says what to do.</summary>
public sealed class SyncConflictException(string message) : Exception(message);
