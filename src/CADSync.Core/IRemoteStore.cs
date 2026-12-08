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

    /// <summary>The team roster (.cadsync	eam.json), or null if no team was set up.</summary>
    Task<string?> ReadTeamFileAsync(CancellationToken ct);

    Task WriteTeamFileAsync(string json, CancellationToken ct);

    /// <summary>Called once before a sync starts.</summary>
    void BeginRun();

    /// <summary>Called once after a sync (e.g. clean up old versions).</summary>
    Task FinishRunAsync(int keepVersionsDays, CancellationToken ct);
}
