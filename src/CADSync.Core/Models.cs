namespace CADSync.Core;

/// <summary>Size and last-modified time of one file. Enough to tell whether it changed.</summary>
public sealed record FileStamp(long Size, DateTime ModifiedUtc)
{
    /// <summary>Google Drive and some file systems round times, so allow 2 seconds of slack.</summary>
    public static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    public bool SameAs(FileStamp? other) =>
        other is not null
        && Size == other.Size
        && (ModifiedUtc - other.ModifiedUtc).Duration() <= TimeTolerance;

    public static FileStamp Of(FileInfo f) => new(f.Length, f.LastWriteTimeUtc);
}

/// <summary>A file on the remote side (Google Drive or a folder). Md5 is known for Google Drive files.</summary>
public sealed record RemoteFile(string Path, FileStamp Stamp, string? Md5 = null);

/// <summary>
/// Result of sending a file. PreviousRef points at the version that was replaced
/// (a Drive revision, or a copy in .cadsync\versions) so History can restore it.
/// </summary>
public sealed record UploadResult(FileStamp Stamp, string? PreviousRef);

/// <summary>What happened to a file since the last sync. Shown in the "Why" column.</summary>
public enum ChangeKind
{
    Same,
    NewHere,          // only on this PC, never synced -> send
    NewOnDrive,       // only on Drive, never synced -> receive
    ChangedHere,      // changed on this PC since last sync -> send
    ChangedOnDrive,   // changed on Drive since last sync -> receive
    DeletedHere,      // you deleted it -> delete on Drive
    DeletedOnDrive,   // deleted on Drive -> delete here
    Conflict,         // changed on both sides (or first sync and they differ)
}

/// <summary>What the sync will do with a file. The user can change it per row.</summary>
public enum SyncAction
{
    Nothing,        // already the same
    Send,           // copy this PC -> Drive
    Receive,        // copy Drive -> this PC
    DeleteOnDrive,
    DeleteHere,
    Skip,           // user said leave it (default for conflicts)
}

/// <summary>One line of the comparison grid.</summary>
public sealed class CompareRow
{
    public required string RelativePath { get; init; }
    public FileStamp? Local { get; init; }
    public FileStamp? Remote { get; init; }
    public ChangeKind Change { get; init; }
    public SyncAction Action { get; set; }
    /// <summary>The action CADSync picked (or, for a conflict, the one it suggests).</summary>
    public SyncAction Suggested { get; init; }

    public bool IsConflict => Change == ChangeKind.Conflict;

    /// <summary>Which actions make sense for this row (for the right-click menu).</summary>
    public IReadOnlyList<SyncAction> PossibleActions
    {
        get
        {
            var list = new List<SyncAction>();
            if (Local is not null) list.Add(SyncAction.Send);
            if (Remote is not null) list.Add(SyncAction.Receive);
            if (Local is null && Remote is not null) list.Add(SyncAction.DeleteOnDrive);
            if (Remote is null && Local is not null) list.Add(SyncAction.DeleteHere);
            list.Add(SyncAction.Skip);
            return list;
        }
    }

    /// <summary>Bytes that will be copied for this row.</summary>
    public long BytesToCopy => Action switch
    {
        SyncAction.Send => Local?.Size ?? 0,
        SyncAction.Receive => Remote?.Size ?? 0,
        _ => 0,
    };

    /// <summary>The side with the newer modified time (used for "use newer" on conflicts).</summary>
    public SyncAction NewerSide()
    {
        if (Local is null) return Remote is null ? SyncAction.Skip : SyncAction.Receive;
        if (Remote is null) return SyncAction.Send;
        return Local.ModifiedUtc >= Remote.ModifiedUtc ? SyncAction.Send : SyncAction.Receive;
    }
}

public static class Fmt
{
    public static string Describe(SyncAction a) => a switch
    {
        SyncAction.Nothing => "=  Same",
        SyncAction.Send => "→  Send to Drive",
        SyncAction.Receive => "←  Get from Drive",
        SyncAction.DeleteOnDrive => "✕  Delete on Drive",
        SyncAction.DeleteHere => "✕  Delete on this PC",
        SyncAction.Skip => "–  Skip",
        _ => a.ToString(),
    };

    public static string Describe(ChangeKind c) => c switch
    {
        ChangeKind.Same => "Same on both",
        ChangeKind.NewHere => "New on this PC",
        ChangeKind.NewOnDrive => "New on Drive",
        ChangeKind.ChangedHere => "Changed on this PC",
        ChangeKind.ChangedOnDrive => "Changed on Drive",
        ChangeKind.DeletedHere => "Deleted on this PC",
        ChangeKind.DeletedOnDrive => "Deleted on Drive",
        ChangeKind.Conflict => "⚠ Changed on BOTH",
        _ => c.ToString(),
    };

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
    }

    public static string Time(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
