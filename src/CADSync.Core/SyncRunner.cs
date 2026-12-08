using System.Net;
using Google;

namespace CADSync.Core;

/// <summary>Done = files finished so far (including failed ones); Failed = how many of those failed.</summary>
public sealed record SyncProgress(int Done, int Total, long BytesDone, long BytesTotal, string CurrentFile, int Failed = 0);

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

    public async Task<SyncReport> RunAsync(IReadOnlyList<CompareRow> allRows, string? message,
        IProgress<SyncProgress>? progress = null, CancellationToken ct = default)
    {
        remote.BeginRun();
        var report = new SyncReport();
        var todo = allRows.Where(r => r.Action is not (SyncAction.Nothing or SyncAction.Skip)).ToList();
        long bytesTotal = todo.Sum(r => r.BytesToCopy), bytesDone = 0;
        var newStamps = new Dictionary<CompareRow, (FileStamp Local, FileStamp Remote)>();
        var historyFiles = new List<HistoryFile>();

        for (int i = 0; i < todo.Count; i++)
        {
            var row = todo[i];
            if (ct.IsCancellationRequested) { report.Cancelled = true; break; }
            progress?.Report(new SyncProgress(i, todo.Count, bytesDone, bytesTotal, row.RelativePath, report.Failed.Count));
            try
            {
                var hf = await ApplyAsync(row, newStamps, ct);
                if (hf is not null) historyFiles.Add(hf);
                report.Done.Add(row);
                bytesDone += row.BytesToCopy;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                report.Cancelled = true;
                break;
            }
            catch (Exception e)
            {
                // One bad file (open in Inventor, no permission, network hiccup) never stops the rest.
                report.Failed.Add((row, Explain(e)));
            }
        }
        progress?.Report(new SyncProgress(report.Done.Count + report.Failed.Count, todo.Count, bytesDone, bytesTotal, "", report.Failed.Count));

        UpdateDatabase(allRows, report, newStamps);

        if (historyFiles.Count > 0)
        {
            report.History = new HistoryEntry(userName, Environment.MachineName, DateTime.UtcNow, (message ?? "").Trim(), historyFiles,
                string.IsNullOrEmpty(userEmail) ? null : Team.Normalize(userEmail));
            try { await remote.WriteHistoryAsync(report.History, CancellationToken.None); }
            catch (Exception) { /* history is nice-to-have; never fail a sync over it */ }
        }
        try { await remote.FinishRunAsync(KeepVersionsDays, CancellationToken.None); } catch (Exception) { }
        FolderRemote.PruneVersions(LocalVersions, KeepVersionsDays);
        return report;
    }

    private async Task<HistoryFile?> ApplyAsync(CompareRow row,
        Dictionary<CompareRow, (FileStamp, FileStamp)> newStamps, CancellationToken ct)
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
                newStamps[row] = (FileStamp.Of(new FileInfo(lp)), up.Stamp);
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
        Dictionary<CompareRow, (FileStamp Local, FileStamp Remote)> newStamps)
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
            case StaleFileException:
                return e.Message;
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
