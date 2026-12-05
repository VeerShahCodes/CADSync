namespace CADSync.Core;

public sealed class CompareResult
{
    public required List<CompareRow> Rows { get; init; }
    public List<string> Errors { get; init; } = [];

    public IEnumerable<CompareRow> Pending => Rows.Where(r => r.Action is not (SyncAction.Nothing or SyncAction.Skip));
    public int Count(SyncAction a) => Rows.Count(r => r.Action == a);
    public int Conflicts => Rows.Count(r => r.IsConflict && r.Action == SyncAction.Skip);
    public long BytesToCopy => Rows.Sum(r => r.BytesToCopy);
}

/// <summary>
/// Compares your folder with the team copy (Google Drive) and decides, for each
/// file, whether to send it, get it, delete it, or ask you (conflict).
///
/// Two files are "the same" when they have the same size and modified time.
/// To decide the direction, CADSync checks each side against how it looked at the
/// last sync: whichever side changed wins. If both changed, it's a conflict.
/// </summary>
public static class Comparer
{
    public static async Task<CompareResult> CompareAsync(string localRoot, IRemoteStore remote,
        ExcludeFilter filter, SyncDatabase db, CancellationToken ct = default, IProgress<string>? status = null)
    {
        var errors = new List<string>();
        if (!Directory.Exists(localRoot)) throw new DirectoryNotFoundException($"Your folder doesn't exist: {localRoot}");
        status?.Report("Reading your folder on this PC…");
        var local = FolderScanner.Scan(localRoot, filter, errors);
        status?.Report($"Found {local.Count} files on this PC. Reading the team copy…");
        var remoteFiles = await remote.ScanAsync(filter, errors, ct);
        status?.Report("Comparing…");

        // Local names go in first, so a file keeps its spelling from this PC.
        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        paths.UnionWith(local.Keys);
        paths.UnionWith(remoteFiles.Keys);

        var rows = new List<CompareRow>(paths.Count);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            local.TryGetValue(path, out var l);
            remoteFiles.TryGetValue(path, out var rf);
            db.Entries.TryGetValue(path, out var last);
            var r = rf?.Stamp;

            // Never synced, both exist, same size, different dates (e.g. first run with an
            // existing copy): check the actual contents. Identical files are simply "same".
            bool sameContent = false;
            if (l is not null && r is not null && last is null && !l.SameAs(r) && l.Size == r.Size)
            {
                status?.Report($"Checking whether the contents match: {path}");
                try { sameContent = await remote.SameContentAsync(path, Path.Combine(localRoot, path), ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { errors.Add($"Couldn't compare contents of {path}: {e.Message}"); }
            }
            rows.Add(Decide(path, l, r, last, sameContent));
        }
        return new CompareResult { Rows = rows, Errors = errors };
    }

    internal static CompareRow Decide(string path, FileStamp? l, FileStamp? r, SyncDatabase.Entry? last, bool sameContent)
    {
        CompareRow Row(ChangeKind change, SyncAction action, SyncAction? suggested = null) => new()
        {
            RelativePath = path, Local = l, Remote = r, Change = change,
            Action = action, Suggested = suggested ?? action,
        };

        // --- exists on both sides -------------------------------------------------
        if (l is not null && r is not null)
        {
            if (l.SameAs(r)) return Row(ChangeKind.Same, SyncAction.Nothing);

            if (last is null)
            {
                if (sameContent) return Row(ChangeKind.Same, SyncAction.Nothing);
                return Row(ChangeKind.Conflict, SyncAction.Skip, NewerOf(l, r));
            }

            bool changedHere = !l.SameAs(last.Local);
            bool changedThere = !r.SameAs(last.Remote);
            // Neither side changed since they were last found identical (only the dates differ).
            if (!changedHere && !changedThere) return Row(ChangeKind.Same, SyncAction.Nothing);
            if (changedHere && !changedThere) return Row(ChangeKind.ChangedHere, SyncAction.Send);
            if (changedThere && !changedHere) return Row(ChangeKind.ChangedOnDrive, SyncAction.Receive);
            return Row(ChangeKind.Conflict, SyncAction.Skip, NewerOf(l, r));
        }

        // --- only on this PC -------------------------------------------------------
        if (l is not null)
        {
            if (last is null) return Row(ChangeKind.NewHere, SyncAction.Send);
            // It was synced before, so someone deleted it on Drive.
            if (l.SameAs(last.Local)) return Row(ChangeKind.DeletedOnDrive, SyncAction.DeleteHere);
            // ...but you changed it since. Don't throw your work away: suggest sending it back.
            return Row(ChangeKind.Conflict, SyncAction.Skip, SyncAction.Send);
        }

        // --- only on Drive ---------------------------------------------------------
        if (last is null) return Row(ChangeKind.NewOnDrive, SyncAction.Receive);
        if (r!.SameAs(last.Remote)) return Row(ChangeKind.DeletedHere, SyncAction.DeleteOnDrive);
        return Row(ChangeKind.Conflict, SyncAction.Skip, SyncAction.Receive);
    }

    private static SyncAction NewerOf(FileStamp l, FileStamp r) =>
        l.ModifiedUtc >= r.ModifiedUtc ? SyncAction.Send : SyncAction.Receive;
}
