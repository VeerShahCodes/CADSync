using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Google;
using Google.Apis.Download;
using Google.Apis.Drive.v3;
using Google.Apis.Upload;
using DriveFile = Google.Apis.Drive.v3.Data.File;
using Permission = Google.Apis.Drive.v3.Data.Permission;

namespace CADSync.Core;

/// <summary>
/// The team copy is a folder on Google Drive, reached directly over the internet
/// with the Google Drive API (no Google Drive app needed). Works with "My Drive"
/// and with shared drives.
///
/// Old versions: when CADSync replaces a file, Google Drive keeps the previous
/// content in the file's version history (about 30 days). Deleted files go to
/// Drive's trash. History entries point at those, so they can be restored.
/// </summary>
public sealed class GoogleDriveRemote : IRemoteStore
{
    public const string FolderMime = "application/vnd.google-apps.folder";
    private const string FileFields = "id,name,mimeType,parents,size,modifiedTime,md5Checksum,headRevisionId";
    private const int ParentsPerQuery = 40;

    private readonly DriveService _svc;
    private readonly string? _driveId;     // null = My Drive
    private string _rootId;                // "root" is resolved to the real id on first scan

    private sealed record Item(string Id, FileStamp Stamp, string? Md5, string? HeadRevision);

    // Filled by ScanAsync, kept up to date by uploads/deletes (several files sync at once, so thread-safe).
    private readonly ConcurrentDictionary<string, Item> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);  // rel folder -> id
    private readonly SemaphoreSlim _folderLock = new(1, 1);   // one folder created at a time, so no duplicates
    private string? _metaId, _historyId, _activeId;

    public GoogleDriveRemote(DriveService service, string? sharedDriveId, string folderId, string displayName)
    {
        _svc = service;
        _driveId = string.IsNullOrEmpty(sharedDriveId) ? null : sharedDriveId;
        _rootId = folderId;
        DisplayName = displayName;
        Identity = $"gdrive:{_driveId ?? "my-drive"}:{folderId}";
    }

    public string Identity { get; }
    public string DisplayName { get; }

    /// <summary>"Reading Google Drive… 12 folders, 340 files" while scanning.</summary>
    public IProgress<string>? ScanStatus { get; set; }

    /// <summary>Bytes sent/received so far of each file being uploaded or downloaded.</summary>
    public IProgress<(string Path, long Bytes)>? TransferProgress { get; set; }

    /// <summary>
    /// Each Drive request takes a fraction of a second however small the file, so several
    /// files go at once. More than this risks Google's "too many requests" limit.
    /// </summary>
    public int MaxParallelTransfers => 6;

    private const int ChunkSize = 1024 * 1024;          // downloads report progress about every 1 MB
    private const int UploadChunkSize = 4 * 1024 * 1024; // uploads every 4 MB (each chunk is a request)

    public void BeginRun() { }
    public Task FinishRunAsync(int keepVersionsDays, CancellationToken ct) => Task.CompletedTask;

    // ------------------------------------------------------------------ listing

    private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'");

    private FilesResource.ListRequest NewList(string query, string fileFields)
    {
        var r = _svc.Files.List();
        r.Q = query;
        r.Fields = $"nextPageToken, files({fileFields})";
        r.PageSize = 1000;
        r.SupportsAllDrives = true;
        r.IncludeItemsFromAllDrives = true;
        if (_driveId is not null) { r.Corpora = "drive"; r.DriveId = _driveId; }
        else r.Corpora = "user";
        return r;
    }

    private async Task<List<DriveFile>> ListAllAsync(string query, string fields, CancellationToken ct,
        string? orderBy = null, int max = int.MaxValue)
    {
        var all = new List<DriveFile>();
        string? page = null;
        do
        {
            var r = NewList(query, fields);
            r.PageToken = page;
            if (orderBy is not null) r.OrderBy = orderBy;
            var res = await r.ExecuteAsync(ct);
            if (res.Files is not null) all.AddRange(res.Files);
            page = res.NextPageToken;
        } while (page is not null && all.Count < max);
        return all.Count > max ? all.GetRange(0, max) : all;
    }

    private static bool ValidWindowsName(string name) =>
        name.Length > 0 && name != "." && name != ".."
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !name.EndsWith(' ') && !name.EndsWith('.');

    public async Task<Dictionary<string, RemoteFile>> ScanAsync(ExcludeFilter filter, List<string> errors, CancellationToken ct)
    {
        // Files list their parent by real id, never by the "root" alias.
        if (_rootId == "root") await ScanRootIdAsync(ct);

        _files.Clear();
        _folders.Clear();
        _folders[""] = _rootId;
        _metaId = _historyId = _activeId = null;
        var result = new Dictionary<string, RemoteFile>(StringComparer.OrdinalIgnoreCase);
        var idToRel = new Dictionary<string, string> { [_rootId] = "" };
        var pending = new List<string> { _rootId };

        // Breadth-first, asking for the children of up to 40 folders per request.
        while (pending.Count > 0)
        {
            ScanStatus?.Report($"Reading Google Drive… {_folders.Count} folders, {result.Count} files so far");
            var batch = pending.Take(ParentsPerQuery).ToList();
            pending.RemoveRange(0, batch.Count);
            var q = "(" + string.Join(" or ", batch.Select(id => $"'{Esc(id)}' in parents")) + ") and trashed = false";
            // Oldest first, so if a folder exists twice everyone uses the same (oldest) one.
            foreach (var f in await ListAllAsync(q, FileFields, ct, "createdTime"))
            {
                var parent = f.Parents?.FirstOrDefault(idToRel.ContainsKey);
                if (parent is null || f.Id is null) continue;
                var parentRel = idToRel[parent];
                var name = f.Name ?? "";
                var rel = parentRel.Length == 0 ? name : parentRel + "\\" + name;

                if (f.MimeType == FolderMime)
                {
                    if (parentRel.Length == 0 && name.Equals(ExcludeFilter.MetaFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        _metaId = f.Id;
                        continue;
                    }
                    if (!ValidWindowsName(name))
                    {
                        errors.Add($"Skipped folder \"{rel}\" on Google Drive: its name has characters Windows doesn't allow.");
                        continue;
                    }
                    if (filter.IsFolderExcluded(name, rel)) continue;
                    if (_folders.ContainsKey(rel))
                    {
                        errors.Add($"There are two folders called \"{rel}\" on Google Drive. Only one is synced; please merge them.");
                        continue;
                    }
                    _folders[rel] = f.Id;
                    idToRel[f.Id] = rel;
                    pending.Add(f.Id);
                }
                else if (f.MimeType?.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) == true)
                {
                    // Google Docs/Sheets/Slides and shortcuts aren't real files; they can't be copied to a PC.
                }
                else
                {
                    if (!ValidWindowsName(name))
                    {
                        errors.Add($"Skipped \"{rel}\" on Google Drive: its name has characters Windows doesn't allow.");
                        continue;
                    }
                    if (filter.IsFileExcluded(name, rel)) continue;
                    var stamp = new FileStamp(f.Size ?? 0, f.ModifiedTimeDateTimeOffset?.UtcDateTime ?? DateTime.MinValue);
                    if (_files.TryGetValue(rel, out var existing))
                    {
                        errors.Add($"There are two files called \"{rel}\" on Google Drive. Using the newer one; please delete the other.");
                        if (existing.Stamp.ModifiedUtc >= stamp.ModifiedUtc) continue;
                        result.Remove(rel);
                    }
                    _files[rel] = new Item(f.Id, stamp, f.Md5Checksum, f.HeadRevisionId);
                    result[rel] = new RemoteFile(rel, stamp, f.Md5Checksum);
                }
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ single files

    public async Task<bool> SameContentAsync(string rel, string localPath, CancellationToken ct)
    {
        if (!_files.TryGetValue(rel, out var item) || item.Md5 is null) return false;
        return string.Equals(await FileOps.Md5Async(localPath, ct), item.Md5, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<FileStamp?> StatAsync(string rel, CancellationToken ct)
    {
        if (_files.TryGetValue(rel, out var item))
        {
            try
            {
                var g = _svc.Files.Get(item.Id);
                g.SupportsAllDrives = true;
                g.Fields = "size,modifiedTime,trashed";
                var f = await g.ExecuteAsync(ct);
                return f.Trashed == true ? null : new FileStamp(f.Size ?? 0, f.ModifiedTimeDateTimeOffset?.UtcDateTime ?? DateTime.MinValue);
            }
            catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }
        // Not there when we scanned. Has someone created it since?
        var dir = Path.GetDirectoryName(rel) ?? "";
        if (!_folders.TryGetValue(dir, out var parentId)) return null;
        var found = await ListAllAsync(
            $"'{Esc(parentId)}' in parents and name = '{Esc(Path.GetFileName(rel))}' and mimeType != '{FolderMime}' and trashed = false",
            "id,size,modifiedTime", ct);
        var hit = found.FirstOrDefault();
        return hit is null ? null : new FileStamp(hit.Size ?? 0, hit.ModifiedTimeDateTimeOffset?.UtcDateTime ?? DateTime.MinValue);
    }

    public async Task PingAsync(CancellationToken ct)
    {
        var g = _svc.Files.Get(_rootId);
        g.SupportsAllDrives = true;
        g.Fields = "id";
        await g.ExecuteAsync(ct);
    }

    public async Task DownloadAsync(string rel, string destPath, CancellationToken ct)
    {
        if (!_files.TryGetValue(rel, out var item)) throw new FileNotFoundException($"{rel} is not on Google Drive.");
        var g = _svc.Files.Get(item.Id);
        g.SupportsAllDrives = true;
        g.MediaDownloader.ChunkSize = ChunkSize;
        g.MediaDownloader.ProgressChanged += p => TransferProgress?.Report((rel, p.BytesDownloaded));
        await DownloadTo(destPath, s => g.DownloadAsync(s, ct));
    }

    private static async Task DownloadTo(string destPath, Func<Stream, Task<IDownloadProgress>> download)
    {
        IDownloadProgress p;
        await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
            p = await download(fs);
        if (p.Status != DownloadStatus.Completed)
            throw p.Exception ?? new IOException("Download from Google Drive failed.");
    }

    public async Task<UploadResult> UploadAsync(string localPath, string rel, CancellationToken ct)
    {
        var modified = File.GetLastWriteTimeUtc(localPath);
        var mime = MimeFor(rel);
        DriveFile result;
        string? previous = null;
        await using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        {
            if (_files.TryGetValue(rel, out var item))
            {
                // New content becomes a new version of the same Drive file; the old content
                // stays in its version history.
                previous = item.HeadRevision is null ? null : $"rev:{item.Id}:{item.HeadRevision}";
                var req = _svc.Files.Update(new DriveFile { ModifiedTimeDateTimeOffset = new DateTimeOffset(modified) }, item.Id, fs, mime);
                req.SupportsAllDrives = true;
                req.ChunkSize = UploadChunkSize;
                req.ProgressChanged += p => TransferProgress?.Report((rel, p.BytesSent));
                req.Fields = FileFields;
                Check(await req.UploadAsync(ct));
                result = req.ResponseBody;
            }
            else
            {
                var parent = await EnsureFolderAsync(Path.GetDirectoryName(rel) ?? "", ct);
                var meta = new DriveFile
                {
                    Name = Path.GetFileName(rel), Parents = [parent],
                    ModifiedTimeDateTimeOffset = new DateTimeOffset(modified),
                };
                var req = _svc.Files.Create(meta, fs, mime);
                req.SupportsAllDrives = true;
                req.ChunkSize = UploadChunkSize;
                req.ProgressChanged += p => TransferProgress?.Report((rel, p.BytesSent));
                req.Fields = FileFields;
                Check(await req.UploadAsync(ct));
                result = req.ResponseBody;
                await CheckNoTwinAsync(parent, rel, result, ct);
            }
        }
        var stamp = new FileStamp(result.Size ?? new FileInfo(localPath).Length,
            result.ModifiedTimeDateTimeOffset?.UtcDateTime ?? modified);
        _files[rel] = new Item(result.Id, stamp, result.Md5Checksum, result.HeadRevisionId);
        return new UploadResult(stamp, previous);
    }

    /// <summary>
    /// Drive allows two files with the same name in a folder. If someone else sent a new file
    /// with the same name at the same moment, don't leave two copies behind silently.
    /// </summary>
    private async Task CheckNoTwinAsync(string parentId, string rel, DriveFile mine, CancellationToken ct)
    {
        var twins = (await ListAllAsync(
                $"'{Esc(parentId)}' in parents and name = '{Esc(Path.GetFileName(rel))}' and mimeType != '{FolderMime}' and trashed = false",
                "id,md5Checksum", ct))
            .Where(f => f.Id != mine.Id).ToList();
        if (twins.Count == 0) return;
        if (twins.Any(t => t.Md5Checksum is not null && t.Md5Checksum == mine.Md5Checksum))
        {
            // The exact same file: drop our extra copy.
            try
            {
                var t = _svc.Files.Update(new DriveFile { Trashed = true }, mine.Id);
                t.SupportsAllDrives = true;
                t.Fields = "id";
                await t.ExecuteAsync(ct);
                _files.TryRemove(rel, out _);
            }
            catch (GoogleApiException) { }
            return;
        }
        throw new SyncConflictException(
            $"Someone else sent a different \"{Path.GetFileName(rel)}\" at the same moment, so Google Drive now has two. " +
            "Press Compare: CADSync uses the newer one and lists the problem; delete the wrong copy on Google Drive.");
    }

    private static void Check(IUploadProgress p)
    {
        if (p.Status != UploadStatus.Completed)
            throw p.Exception ?? new IOException("Upload to Google Drive failed.");
    }

    public async Task<string?> DeleteAsync(string rel, CancellationToken ct)
    {
        if (!_files.TryGetValue(rel, out var item)) return null;
        var req = _svc.Files.Update(new DriveFile { Trashed = true }, item.Id);
        req.SupportsAllDrives = true;
        req.Fields = "id";
        await req.ExecuteAsync(ct);
        _files.TryRemove(rel, out _);
        return $"trash:{item.Id}";
    }

    private async Task<string> EnsureFolderAsync(string relDir, CancellationToken ct)
    {
        if (_folders.TryGetValue(relDir, out var id)) return id;
        // Two files in the same new folder must not both create it (Drive allows duplicate names).
        await _folderLock.WaitAsync(ct);
        try { return await EnsureFolderLockedAsync(relDir, ct); }
        finally { _folderLock.Release(); }
    }

    private async Task<string> EnsureFolderLockedAsync(string relDir, CancellationToken ct)
    {
        if (_folders.TryGetValue(relDir, out var id)) return id;
        var parent = await EnsureFolderLockedAsync(Path.GetDirectoryName(relDir) ?? "", ct);
        id = await FindOrCreateFolderAsync(parent, Path.GetFileName(relDir), ct);
        _folders[relDir] = id;
        return id;
    }

    private async Task<string> FindOrCreateFolderAsync(string parentId, string name, CancellationToken ct, bool create = true)
    {
        var q = $"'{Esc(parentId)}' in parents and name = '{Esc(name)}' and mimeType = '{FolderMime}' and trashed = false";
        // If there are several (two PCs created it at the same moment), everyone uses the oldest.
        var existing = await ListAllAsync(q, "id", ct, "createdTime");
        if (existing.Count > 0) return existing[0].Id;
        if (!create) return "";
        var mine = await GoogleAccounts.CreateFolderAsync(_svc, parentId, name, ct);

        // Did someone else create the same folder at the same moment? Then use theirs if it's older.
        var now = await ListAllAsync(q, "id", ct, "createdTime");
        var oldest = now.Count > 0 ? now[0].Id : mine;
        if (oldest != mine)
        {
            try
            {
                var t = _svc.Files.Update(new DriveFile { Trashed = true }, mine);
                t.SupportsAllDrives = true;
                t.Fields = "id";
                await t.ExecuteAsync(ct);
            }
            catch (GoogleApiException) { /* an empty extra folder; Compare ignores it (it uses the oldest) */ }
        }
        return oldest;
    }

    private static string MimeFor(string rel) => Path.GetExtension(rel).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".txt" => "text/plain",
        ".csv" => "text/csv",
        ".json" => "application/json",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/octet-stream",
    };

    // ------------------------------------------------------------------ history

    private async Task<string?> MetaFolderAsync(bool create, CancellationToken ct)
    {
        if (_metaId is not null) return _metaId;
        if (_rootId == "root") await ScanRootIdAsync(ct);
        _metaId = NullIfEmpty(await FindOrCreateFolderAsync(_rootId, ExcludeFilter.MetaFolder, ct, create));
        return _metaId;
    }

    private async Task<string?> HistoryFolderAsync(bool create, CancellationToken ct)
    {
        if (_historyId is not null) return _historyId;
        if (await MetaFolderAsync(create, ct) is null) return null;
        _historyId = NullIfEmpty(await FindOrCreateFolderAsync(_metaId, "history", ct, create));
        return _historyId;
    }

    private async Task ScanRootIdAsync(CancellationToken ct)
    {
        var g = _svc.Files.Get("root");
        g.Fields = "id";
        _rootId = (await g.ExecuteAsync(ct)).Id;
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    public async Task WriteHistoryAsync(HistoryEntry entry, CancellationToken ct)
    {
        var folder = await HistoryFolderAsync(create: true, ct);
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(HistoryLog.Serialize(entry)));
        var req = _svc.Files.Create(new DriveFile { Name = HistoryLog.FileName(entry), Parents = [folder!] }, ms, "application/json");
        req.SupportsAllDrives = true;
        req.Fields = "id";
        Check(await req.UploadAsync(ct));
    }

    public async Task<List<HistoryEntry>> LoadHistoryAsync(int max, CancellationToken ct)
    {
        var folder = await HistoryFolderAsync(create: false, ct);
        if (folder is null) return [];
        var files = await ListAllAsync($"'{Esc(folder)}' in parents and trashed = false", "id,name", ct, "name desc", max);

        // History files never change, so each one is downloaded once and cached on this PC.
        var cacheDir = Path.Combine(AppSettings.ConfigDir, "cache", "history");
        Directory.CreateDirectory(cacheDir);
        var entries = new System.Collections.Concurrent.ConcurrentBag<HistoryEntry>();
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (f, token) =>
            {
                var cached = Path.Combine(cacheDir, f.Id + ".json");
                string? json = File.Exists(cached) ? await File.ReadAllTextAsync(cached, token) : null;
                if (json is null)
                {
                    try
                    {
                        using var ms = new MemoryStream();
                        var g = _svc.Files.Get(f.Id);
                        g.SupportsAllDrives = true;
                        var p = await g.DownloadAsync(ms, token);
                        if (p.Status != DownloadStatus.Completed) return;
                        json = Encoding.UTF8.GetString(ms.ToArray());
                        await File.WriteAllTextAsync(cached, json, token);
                    }
                    catch (GoogleApiException) { return; }
                }
                if (HistoryLog.TryParse(json) is { } e) entries.Add(e);
            });
        return HistoryLog.Newest(entries);
    }

    // ------------------------------------------------------------------ team

    private async Task<DriveFile?> TeamFileAsync(CancellationToken ct)
    {
        var meta = await MetaFolderAsync(create: false, ct);
        if (meta is null) return null;
        var found = await ListAllAsync(
            $"'{Esc(meta)}' in parents and name = '{Team.FileName}' and trashed = false", "id,modifiedTime", ct, "modifiedTime desc");
        return found.Count > 0 ? found[0] : null;
    }

    public async Task<string?> ReadTeamFileAsync(CancellationToken ct)
    {
        var f = await TeamFileAsync(ct);
        if (f is null) return null;
        using var ms = new MemoryStream();
        var g = _svc.Files.Get(f.Id);
        g.SupportsAllDrives = true;
        var p = await g.DownloadAsync(ms, ct);
        if (p.Status != DownloadStatus.Completed) throw p.Exception ?? new IOException("Couldn't read the team list.");
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public async Task WriteTeamFileAsync(string json, CancellationToken ct)
    {
        var existing = await TeamFileAsync(ct);
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        if (existing is not null)
        {
            var u = _svc.Files.Update(new DriveFile(), existing.Id, ms, "application/json");
            u.SupportsAllDrives = true;
            Check(await u.UploadAsync(ct));
        }
        else
        {
            var meta = await MetaFolderAsync(create: true, ct);
            var c = _svc.Files.Create(new DriveFile { Name = Team.FileName, Parents = [meta!] }, ms, "application/json");
            c.SupportsAllDrives = true;
            c.Fields = "id";
            Check(await c.UploadAsync(ct));
        }
    }

    // ------------------------------------------------------------------ who is syncing right now

    private async Task<string?> ActiveFolderAsync(bool create, CancellationToken ct)
    {
        if (_activeId is not null) return _activeId;
        var meta = await MetaFolderAsync(create, ct);
        if (meta is null) return null;
        _activeId = NullIfEmpty(await FindOrCreateFolderAsync(meta, "active", ct, create));
        return _activeId;
    }

    public async Task<List<ActiveSync>> ListActiveSyncsAsync(CancellationToken ct)
    {
        var folder = await ActiveFolderAsync(create: false, ct);
        if (folder is null) return [];
        var files = await ListAllAsync($"'{Esc(folder)}' in parents and trashed = false", "id,modifiedTime", ct);
        var notes = new ConcurrentBag<ActiveSync>();
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (f, token) =>
            {
                try
                {
                    using var ms = new MemoryStream();
                    var g = _svc.Files.Get(f.Id);
                    g.SupportsAllDrives = true;
                    var p = await g.DownloadAsync(ms, token);
                    if (p.Status != DownloadStatus.Completed) return;
                    if (ActiveSync.TryParse(Encoding.UTF8.GetString(ms.ToArray())) is { } a)
                        notes.Add(a with { Handle = f.Id, WrittenUtc = f.ModifiedTimeDateTimeOffset?.UtcDateTime ?? default });
                }
                catch (GoogleApiException) { /* removed while we looked */ }
            });
        return notes.ToList();
    }

    public async Task<ActiveSync> SaveActiveSyncAsync(string? handle, ActiveSync note, CancellationToken ct)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(note.Serialize()));
        DriveFile saved;
        if (handle is not null)
        {
            var u = _svc.Files.Update(new DriveFile(), handle, ms, "application/json");
            u.SupportsAllDrives = true;
            u.Fields = "id,modifiedTime";
            Check(await u.UploadAsync(ct));
            saved = u.ResponseBody;
        }
        else
        {
            var folder = await ActiveFolderAsync(create: true, ct);
            var c = _svc.Files.Create(new DriveFile { Name = $"{note.Id}.json", Parents = [folder!] }, ms, "application/json");
            c.SupportsAllDrives = true;
            c.Fields = "id,modifiedTime";
            Check(await c.UploadAsync(ct));
            saved = c.ResponseBody;
        }
        return note with { Handle = saved.Id, WrittenUtc = saved.ModifiedTimeDateTimeOffset?.UtcDateTime ?? default };
    }

    public async Task RemoveActiveSyncAsync(string handle, CancellationToken ct)
    {
        try
        {
            var d = _svc.Files.Delete(handle);
            d.SupportsAllDrives = true;
            await d.ExecuteAsync(ct);
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound) { }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            // Not allowed to delete for good: the trash is fine too (throws if that isn't allowed either).
            var t = _svc.Files.Update(new DriveFile { Trashed = true }, handle);
            t.SupportsAllDrives = true;
            t.Fields = "id";
            await t.ExecuteAsync(ct);
        }
    }

    // ------------------------------------------------------------------ sharing (who can open the Drive folder)

    /// <summary>True if the team copy is on a shared drive (sharing is set on the whole drive).</summary>
    public bool IsSharedDrive => _driveId is not null;

    /// <summary>Shared drive: the drive. My Drive: the synced folder.</summary>
    private async Task<string> ShareTargetAsync(CancellationToken ct)
    {
        if (_driveId is not null) return _driveId;
        if (_rootId == "root") await ScanRootIdAsync(ct);
        return _rootId;
    }

    /// <summary>Email (lower case) -> Drive role ("organizer", "fileOrganizer", "writer", "reader"...).</summary>
    public async Task<Dictionary<string, (string Id, string Role)>> ListAccessAsync(CancellationToken ct)
    {
        var target = await ShareTargetAsync(ct);
        var result = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        string? page = null;
        do
        {
            var r = _svc.Permissions.List(target);
            r.SupportsAllDrives = true;
            r.Fields = "nextPageToken, permissions(id,emailAddress,role,type)";
            r.PageToken = page;
            var res = await r.ExecuteAsync(ct);
            foreach (var perm in res.Permissions ?? [])
                if (perm.Type is "user" or "group" && perm.EmailAddress is { Length: > 0 } e)
                    result[Team.Normalize(e)] = (perm.Id, perm.Role);
            page = res.NextPageToken;
        } while (page is not null);
        return result;
    }

    /// <summary>Give someone access, or change their access. Google emails them a link.</summary>
    public async Task ShareAsync(string email, string role, string? note, CancellationToken ct)
    {
        var target = await ShareTargetAsync(ct);
        var current = await ListAccessAsync(ct);
        if (current.TryGetValue(Team.Normalize(email), out var have))
        {
            if (have.Role is "owner" or "organizer" || have.Role == role) return;   // never lower a manager/owner
            var u = _svc.Permissions.Update(new Permission { Role = role }, target, have.Id);
            u.SupportsAllDrives = true;
            await u.ExecuteAsync(ct);
            return;
        }
        var c = _svc.Permissions.Create(new Permission { Type = "user", Role = role, EmailAddress = email.Trim() }, target);
        c.SupportsAllDrives = true;
        c.SendNotificationEmail = true;
        if (!string.IsNullOrWhiteSpace(note)) c.EmailMessage = note;
        await c.ExecuteAsync(ct);
    }

    /// <summary>Take away someone's access (never removes an owner or manager).</summary>
    public async Task<bool> UnshareAsync(string email, CancellationToken ct)
    {
        var target = await ShareTargetAsync(ct);
        var current = await ListAccessAsync(ct);
        if (!current.TryGetValue(Team.Normalize(email), out var have) || have.Role is "owner" or "organizer") return false;
        var d = _svc.Permissions.Delete(target, have.Id);
        d.SupportsAllDrives = true;
        await d.ExecuteAsync(ct);
        return true;
    }

    public async Task DownloadPreviousAsync(string previousRef, string destPath, CancellationToken ct)
    {
        var parts = previousRef.Split(':');
        try
        {
            if (parts is ["rev", var fileId, var revId])
            {
                var g = _svc.Revisions.Get(fileId, revId);
                await DownloadTo(destPath, s => g.DownloadAsync(s, ct));
            }
            else if (parts is ["trash", var trashedId])
            {
                var g = _svc.Files.Get(trashedId);
                g.SupportsAllDrives = true;
                await DownloadTo(destPath, s => g.DownloadAsync(s, ct));
            }
            else
            {
                throw new FileNotFoundException("This old version was saved somewhere CADSync can't reach from here.");
            }
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound)
        {
            throw new FileNotFoundException(
                "That old version is no longer on Google Drive. Drive keeps old versions for about 30 days, and emptying the trash removes deleted files.");
        }
    }
}
