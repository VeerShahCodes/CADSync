namespace CADSync.Core;

/// <summary>
/// The "team copy" side of a sync. Two kinds exist:
///   * <see cref="GoogleDriveRemote"/> talks to Google Drive directly over the internet
///     (sign in with Google, like FreeFileSync). No Google Drive app needed.
///   * <see cref="FolderRemote"/> is any folder: a Google Drive for Desktop folder,
///     a network share, a USB drive...
/// The sync engine only ever talks to this interface.
/// </summary>
public interface IRemoteStore
{
    /// <summary>Uniquely identifies the remote folder (used to match the "last sync" record).</summary>
    string Identity { get; }

    /// <summary>Human-readable location, for the window and messages.</summary>
    string DisplayName { get; }

    /// <summary>List every (non-excluded) file, relative path with backslashes -> info.</summary>
    Task<Dictionary<string, RemoteFile>> ScanAsync(ExcludeFilter filter, List<string> errors, CancellationToken ct);

    /// <summary>True if the remote file has exactly the same contents as the local file.</summary>
    Task<bool> SameContentAsync(string rel, string localPath, CancellationToken ct);

    /// <summary>Fresh size/date of one file right now (null if it doesn't exist).</summary>
    Task<FileStamp?> StatAsync(string rel, CancellationToken ct);

    Task DownloadAsync(string rel, string destPath, CancellationToken ct);

    /// <summary>Create or replace the remote file. Keeps the local modified time.</summary>
    Task<UploadResult> UploadAsync(string localPath, string rel, CancellationToken ct);

    /// <summary>Delete (recoverably). Returns a reference History can restore from.</summary>
    Task<string?> DeleteAsync(string rel, CancellationToken ct);

    Task WriteHistoryAsync(HistoryEntry entry, CancellationToken ct);

    /// <summary>Most recent history entries, newest first.</summary>
    Task<List<HistoryEntry>> LoadHistoryAsync(int max, CancellationToken ct);

    /// <summary>Save an old version (from a HistoryFile.PreviousRef) to a local file.</summary>
    Task DownloadPreviousAsync(string previousRef, string destPath, CancellationToken ct);

    /// <summary>How many files may be sent/received at the same time (1 = one after another).</summary>
    int MaxParallelTransfers => 1;

    /// <summary>The team roster (.cadsync\team.json), or null if no team was set up.</summary>
    Task<string?> ReadTeamFileAsync(CancellationToken ct);

    Task WriteTeamFileAsync(string json, CancellationToken ct);

    /// <summary>A quick "can we reach the team copy?". Throws a network/IO error if not.</summary>
    Task PingAsync(CancellationToken ct);

    // --- "who is syncing right now" notes (.cadsync\active\), see SyncPresence -----------

    /// <summary>Every note in .cadsync\active\ with Handle and WrittenUtc (the team copy's clock) filled in.</summary>
    Task<List<ActiveSync>> ListActiveSyncsAsync(CancellationToken ct);

    /// <summary>Create a note (handle null) or replace one. Returns it with Handle and WrittenUtc filled in.</summary>
    Task<ActiveSync> SaveActiveSyncAsync(string? handle, ActiveSync note, CancellationToken ct);

    Task RemoveActiveSyncAsync(string handle, CancellationToken ct);

    /// <summary>Called once before a sync starts.</summary>
    void BeginRun();

    /// <summary>Called once after a sync (e.g. clean up old versions).</summary>
    Task FinishRunAsync(int keepVersionsDays, CancellationToken ct);
}
