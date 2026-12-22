using System.Text.Json;

namespace CADSync.Core;

/// <summary>
/// One file in a history entry. PreviousRef points at the version this sync replaced
/// or deleted (a Google Drive revision/trash item, or a copy in .cadsync\versions).
/// </summary>
public sealed record HistoryFile(string Path, string Change, long Size, string? PreviousRef = null);

/// <summary>One sync that changed something on the team copy: who, when, why, which files.</summary>
/// Email is the Google account that synced (empty for folder team copies and old entries).
public sealed record HistoryEntry(
    string User, string Machine, DateTime TimeUtc, string Message, List<HistoryFile> Files, string? Email = null);

/// <summary>
/// Shared activity log, stored next to the team files in .cadsync\history\ with ONE
/// file per sync, so two people syncing at once never write the same file.
/// </summary>
public static class HistoryLog
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>File name for an entry. Starts with the time so sorting by name = sorting by time.</summary>
    public static string FileName(HistoryEntry e)
    {
        var safeUser = string.Concat(e.User.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
        return $"{e.TimeUtc:yyyyMMdd-HHmmss-fff}_{safeUser}_{Guid.NewGuid().ToString("N")[..6]}.json";
    }

    /// <summary>Newest first. An entry that was sent twice (its reply got lost) is shown once.</summary>
    public static List<HistoryEntry> Newest(IEnumerable<HistoryEntry> entries) =>
        entries.DistinctBy(e => (e.TimeUtc, e.User, e.Machine)).OrderByDescending(e => e.TimeUtc).ToList();

    public static string Serialize(HistoryEntry e) => JsonSerializer.Serialize(e, Json);

    public static HistoryEntry? TryParse(string json)
    {
        try { return JsonSerializer.Deserialize<HistoryEntry>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Put the version that a sync replaced (or deleted) back into your local folder.
    /// Your current copy is kept in your local .cadsync\versions first. The next
    /// Compare then shows the file as "Changed on this PC", and Sync sends it to everyone.
    /// </summary>
    public static async Task RestorePreviousAsync(string localRoot, IRemoteStore remote, HistoryFile file, CancellationToken ct)
    {
        if (file.PreviousRef is null)
            throw new FileNotFoundException("No older version is kept for this file (it was new in that sync).");
        var dest = Path.Combine(localRoot, file.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var tmp = FileOps.TempPathNextTo(dest);
        try
        {
            await remote.DownloadPreviousAsync(file.PreviousRef, tmp, ct);
            if (File.Exists(dest))
                FileOps.MoveToBackup(dest, Path.Combine(localRoot, ExcludeFilter.MetaFolder, "versions",
                    DateTime.Now.ToString(FolderRemote.StampFormat)), file.Path);
            FileOps.Retry(() => File.Move(tmp, dest));
            // A fresh modified time makes it clearly "changed here", so Sync sends it.
            File.SetLastWriteTimeUtc(dest, DateTime.UtcNow);
        }
        finally
        {
            FileOps.DeleteQuietly(tmp);
        }
    }
}
