namespace CADSync.Core;

/// <summary>
/// The team copy is a folder on this PC or network: a Google Drive for Desktop
/// folder (G:\...), a network share, a USB stick...
/// Replaced and deleted files are moved into &lt;folder&gt;\.cadsync\versions\&lt;date time&gt;\.
/// </summary>
public sealed class FolderRemote : IRemoteStore
{
    public const string StampFormat = "yyyy-MM-dd HHmmss-fff";

    public string Root { get; }
    private string _stamp = NewStamp();

    public FolderRemote(string root)
    {
        Root = Path.GetFullPath(root).TrimEnd('\\');
    }

    public string Identity => Root;
    public string DisplayName => Root;

    private static string NewStamp() => DateTime.Now.ToString(StampFormat);
    private string Abs(string rel) => Path.Combine(Root, rel);
    private string VersionsRoot => Path.Combine(Root, ExcludeFilter.MetaFolder, "versions");
    private string HistoryDir => Path.Combine(Root, ExcludeFilter.MetaFolder, "history");

    public void BeginRun() => _stamp = NewStamp();

    public Task<Dictionary<string, RemoteFile>> ScanAsync(ExcludeFilter filter, List<string> errors, CancellationToken ct)
    {
        if (!Directory.Exists(Root))
            throw new DirectoryNotFoundException($"The team folder isn't available: {Root}");
        var files = FolderScanner.Scan(Root, filter, errors);
        var result = new Dictionary<string, RemoteFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, stamp) in files) result[rel] = new RemoteFile(rel, stamp);
        return Task.FromResult(result);
    }

    public Task<bool> SameContentAsync(string rel, string localPath, CancellationToken ct) =>
        Task.FromResult(FileOps.SameContent(localPath, Abs(rel)));

    public Task<FileStamp?> StatAsync(string rel, CancellationToken ct)
    {
        var f = new FileInfo(Abs(rel));
        if (!f.Exists) PingAsync(ct);   // "the whole folder is gone" isn't the same as "this file was deleted"
        return Task.FromResult(f.Exists ? FileStamp.Of(f) : null);
    }

    public Task PingAsync(CancellationToken ct) => Directory.Exists(Root)
        ? Task.CompletedTask
        : throw new DirectoryNotFoundException($"The team folder isn't available: {Root}");

    public Task DownloadAsync(string rel, string destPath, CancellationToken ct)
    {
        File.Copy(Abs(rel), destPath, overwrite: true);
        return Task.CompletedTask;
    }

    public Task<UploadResult> UploadAsync(string localPath, string rel, CancellationToken ct)
    {
        PingAsync(ct);   // never create a new, empty team folder while the real one is away
        var dest = Abs(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var tmp = FileOps.TempPathNextTo(dest);
        string? previous = null;
        try
        {
            File.Copy(localPath, tmp, overwrite: true);
            File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(localPath));
            if (File.Exists(dest))
                previous = Path.GetRelativePath(VersionsRoot, FileOps.MoveToBackup(dest, Path.Combine(VersionsRoot, _stamp), rel));
            FileOps.Retry(() => File.Move(tmp, dest));
        }
        finally
        {
            FileOps.DeleteQuietly(tmp);
        }
        return Task.FromResult(new UploadResult(FileStamp.Of(new FileInfo(dest)), previous));
    }

    public Task<string?> DeleteAsync(string rel, CancellationToken ct)
    {
        var p = Abs(rel);
        var backup = FileOps.MoveToBackup(p, Path.Combine(VersionsRoot, _stamp), rel);
        FileOps.RemoveEmptyParents(p, Root);
        return Task.FromResult<string?>(Path.GetRelativePath(VersionsRoot, backup));
    }

    private string TeamPath => Path.Combine(Root, ExcludeFilter.MetaFolder, Team.FileName);

    public Task<string?> ReadTeamFileAsync(CancellationToken ct) =>
        Task.FromResult(File.Exists(TeamPath) ? File.ReadAllText(TeamPath) : null);

    public Task WriteTeamFileAsync(string json, CancellationToken ct)
    {
        PingAsync(ct);   // never create a new, empty team folder while the real one is away
        FileOps.EnsureHiddenFolder(Path.Combine(Root, ExcludeFilter.MetaFolder));
        FileOps.WriteAllTextAtomic(TeamPath, json);
        return Task.CompletedTask;
    }

    private string ActiveDir => Path.Combine(Root, ExcludeFilter.MetaFolder, "active");

    public Task<List<ActiveSync>> ListActiveSyncsAsync(CancellationToken ct)
    {
        PingAsync(ct);   // never create a new, empty team folder while the real one is away
        var list = new List<ActiveSync>();
        if (Directory.Exists(ActiveDir))
        {
            foreach (var f in Directory.EnumerateFiles(ActiveDir, "*.json"))
            {
                try
                {
                    if (ActiveSync.TryParse(File.ReadAllText(f)) is { } a)
                        list.Add(a with { Handle = f, WrittenUtc = File.GetLastWriteTimeUtc(f) });
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return Task.FromResult(list);
    }

    public Task<ActiveSync> SaveActiveSyncAsync(string? handle, ActiveSync note, CancellationToken ct)
    {
        PingAsync(ct);   // never create a new, empty team folder while the real one is away
        FileOps.EnsureHiddenFolder(Path.Combine(Root, ExcludeFilter.MetaFolder));
        Directory.CreateDirectory(ActiveDir);
        var path = handle ?? Path.Combine(ActiveDir, note.Id + ".json");
        FileOps.WriteAllTextAtomic(path, note.Serialize());
        return Task.FromResult(note with { Handle = path, WrittenUtc = File.GetLastWriteTimeUtc(path) });
    }

    public Task RemoveActiveSyncAsync(string handle, CancellationToken ct)
    {
        if (File.Exists(handle)) File.Delete(handle);
        return Task.CompletedTask;
    }

    public Task WriteHistoryAsync(HistoryEntry entry, CancellationToken ct)
    {
        PingAsync(ct);   // never create a new, empty team folder while the real one is away
        FileOps.EnsureHiddenFolder(Path.Combine(Root, ExcludeFilter.MetaFolder));
        FileOps.WriteAllTextAtomic(Path.Combine(HistoryDir, HistoryLog.FileName(entry)), HistoryLog.Serialize(entry));
        return Task.CompletedTask;
    }

    public Task<List<HistoryEntry>> LoadHistoryAsync(int max, CancellationToken ct)
    {
        var list = new List<HistoryEntry>();
        if (Directory.Exists(HistoryDir))
        {
            foreach (var f in Directory.EnumerateFiles(HistoryDir, "*.json").OrderByDescending(Path.GetFileName).Take(max))
            {
                try
                {
                    if (HistoryLog.TryParse(File.ReadAllText(f)) is { } e) list.Add(e);
                }
                catch (IOException) { }
            }
        }
        return Task.FromResult(HistoryLog.Newest(list));
    }

    /// <summary>Full path of a kept old version, or null if it was cleaned up.</summary>
    public string? PreviousPath(string previousRef)
    {
        var p = Path.Combine(VersionsRoot, previousRef);
        return File.Exists(p) ? p : null;
    }

    public Task DownloadPreviousAsync(string previousRef, string destPath, CancellationToken ct)
    {
        var src = PreviousPath(previousRef)
            ?? throw new FileNotFoundException("That old version is no longer kept (old versions are cleaned up after a while).");
        File.Copy(src, destPath, overwrite: true);
        return Task.CompletedTask;
    }

    public Task FinishRunAsync(int keepVersionsDays, CancellationToken ct)
    {
        PruneVersions(VersionsRoot, keepVersionsDays);
        return Task.CompletedTask;
    }

    /// <summary>Delete .cadsync\versions\&lt;date time&gt; folders older than the given number of days.</summary>
    public static void PruneVersions(string versionsRoot, int keepDays)
    {
        if (keepDays <= 0 || !Directory.Exists(versionsRoot)) return;
        var cutoff = DateTime.Now.AddDays(-keepDays);
        foreach (var sub in Directory.GetDirectories(versionsRoot))
        {
            if (DateTime.TryParseExact(Path.GetFileName(sub), StampFormat, null,
                    System.Globalization.DateTimeStyles.None, out var when) && when < cutoff)
            {
                try { Directory.Delete(sub, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
