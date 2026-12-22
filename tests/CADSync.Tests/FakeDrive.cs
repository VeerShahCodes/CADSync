using System.Security.Cryptography;
using CADSync.Core;

namespace CADSync.Tests;

/// <summary>
/// An in-memory stand-in for Google Drive that behaves like the real API:
/// millisecond timestamps, MD5 checksums, version history on every upload,
/// and a trash for deleted files.
/// </summary>
public sealed class FakeDrive : IRemoteStore
{
    private sealed class Node
    {
        public required string Id;
        public required byte[] Data;
        public required DateTime Modified;
        public List<(string RevId, byte[] Data)> Revisions = [];
    }

    private readonly Dictionary<string, Node> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _trash = [];
    private readonly List<HistoryEntry> _history = [];
    private int _nextId;

    public string Identity => "fake-drive";
    public string DisplayName => "Fake Google Drive";

    /// <summary>Number of API "uploads", to check that unchanged files aren't re-sent.</summary>
    public int Uploads { get; private set; }

    // --- parallel sync testing --------------------------------------------------

    public int MaxParallelTransfers { get; set; } = 1;

    /// <summary>Each transfer waits this long, like a real network request (lets transfers overlap).</summary>
    public TimeSpan Latency { get; set; }

    /// <summary>Most uploads/downloads/deletes seen running at the same moment.</summary>
    public int PeakConcurrency { get; private set; }
    private int _inFlight;

    /// <summary>path -> errors to throw before the next transfers of that file succeed.</summary>
    public Dictionary<string, Queue<Exception>> FailBefore { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>path -> errors to throw AFTER the upload went through (the reply got lost on the way back).</summary>
    public Dictionary<string, Queue<Exception>> FailAfterUpload { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int Attempts(string rel) => _attempts.GetValueOrDefault(rel);
    private readonly Dictionary<string, int> _attempts = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();

    private async Task<T> Transfer<T>(string rel, CancellationToken ct, Func<T> work)
    {
        lock (_gate)
        {
            _attempts[rel] = _attempts.GetValueOrDefault(rel) + 1;
            PeakConcurrency = Math.Max(PeakConcurrency, ++_inFlight);
        }
        try
        {
            if (Latency > TimeSpan.Zero) await Task.Delay(Latency, ct);
            Net();
            lock (_gate)
            {
                if (FailBefore.TryGetValue(rel, out var q) && q.Count > 0) throw q.Dequeue();
                return work();
            }
        }
        finally
        {
            lock (_gate) _inFlight--;
        }
    }

    private static DateTime Ms(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    private static string Md5(byte[] d) => Convert.ToHexStringLower(MD5.HashData(d));
    private string NewId() => "id" + ++_nextId;

    // --- test helpers ("a teammate did something on Drive") ---------------------

    public void Put(string rel, byte[] data, DateTime modifiedUtc)
    {
        if (_files.TryGetValue(rel, out var n))
        {
            n.Revisions.Add(("r" + ++_nextId, n.Data));
            n.Data = data;
            n.Modified = Ms(modifiedUtc);
        }
        else _files[rel] = new Node { Id = NewId(), Data = data, Modified = Ms(modifiedUtc) };
    }

    public void Remove(string rel) => _files.Remove(rel);
    public bool Has(string rel) => _files.ContainsKey(rel);
    public byte[] Get(string rel) => _files[rel].Data;
    public int RevisionCount(string rel) => _files.TryGetValue(rel, out var n) ? n.Revisions.Count : 0;
    public int TrashCount => _trash.Count;

    // --- IRemoteStore ---------------------------------------------------------

    public Task<Dictionary<string, RemoteFile>> ScanAsync(ExcludeFilter filter, List<string> errors, CancellationToken ct)
    {
        var result = new Dictionary<string, RemoteFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rel, n) in _files)
        {
            var parts = rel.Split('\\');
            bool excluded = false;
            for (int i = 0; i < parts.Length - 1 && !excluded; i++)
                excluded = filter.IsFolderExcluded(parts[i], string.Join('\\', parts[..(i + 1)]));
            if (excluded || filter.IsFileExcluded(parts[^1], rel)) continue;
            result[rel] = new RemoteFile(rel, new FileStamp(n.Data.Length, n.Modified), Md5(n.Data));
        }
        return Task.FromResult(result);
    }

    public Task<bool> SameContentAsync(string rel, string localPath, CancellationToken ct) =>
        Task.FromResult(_files.TryGetValue(rel, out var n) && Md5(File.ReadAllBytes(localPath)) == Md5(n.Data));

    /// <summary>The internet is gone: every request fails.</summary>
    public volatile bool Offline;
    private void Net() { if (Offline) throw new HttpRequestException("no internet"); }
    public Task PingAsync(CancellationToken ct) { Net(); return Task.CompletedTask; }

    public Task<FileStamp?> StatAsync(string rel, CancellationToken ct)
    {
        Net();
        lock (_gate)
            return Task.FromResult(_files.TryGetValue(rel, out var n) ? new FileStamp(n.Data.Length, n.Modified) : null);
    }

    public Task DownloadAsync(string rel, string destPath, CancellationToken ct) =>
        Transfer(rel, ct, () => { File.WriteAllBytes(destPath, _files[rel].Data); return 0; });

    public async Task<UploadResult> UploadAsync(string localPath, string rel, CancellationToken ct)
    {
        var result = await Transfer(rel, ct, () => UploadNow(localPath, rel));
        AfterUpload?.Invoke(rel);
        lock (_gate)
            if (FailAfterUpload.TryGetValue(rel, out var q) && q.Count > 0) throw q.Dequeue();
        return result;
    }

    private UploadResult UploadNow(string localPath, string rel)
    {
        Uploads++;
        byte[] data;
        using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var ms = new MemoryStream()) { fs.CopyTo(ms); data = ms.ToArray(); }
        var modified = File.GetLastWriteTimeUtc(localPath);
        string? previous = null;
        if (_files.TryGetValue(rel, out var n))
        {
            var revId = "r" + ++_nextId;
            n.Revisions.Add((revId, n.Data));
            previous = $"rev:{n.Id}:{revId}";
        }
        Put(rel, data, modified);
        if (previous is not null) _files[rel].Revisions.RemoveAt(_files[rel].Revisions.Count - 1);  // Put added one too
        var node = _files[rel];
        return new UploadResult(new FileStamp(node.Data.Length, node.Modified), previous);
    }

    public Task<string?> DeleteAsync(string rel, CancellationToken ct) => Transfer(rel, ct, () =>
    {
        var n = _files[rel];
        _files.Remove(rel);
        _trash[n.Id] = n.Data;
        return (string?)$"trash:{n.Id}";
    });

    public string? TeamJson { get; set; }
    public Task<string?> ReadTeamFileAsync(CancellationToken ct) => Task.FromResult(TeamJson);
    public Task WriteTeamFileAsync(string json, CancellationToken ct) { TeamJson = json; return Task.CompletedTask; }

    public Task WriteHistoryAsync(HistoryEntry entry, CancellationToken ct)
    {
        Net();
        lock (_gate) _history.Add(entry);
        return Task.CompletedTask;
    }

    public Task<List<HistoryEntry>> LoadHistoryAsync(int max, CancellationToken ct) =>
        Task.FromResult(_history.OrderByDescending(e => e.TimeUtc).Take(max).ToList());

    public Task DownloadPreviousAsync(string previousRef, string destPath, CancellationToken ct)
    {
        var parts = previousRef.Split(':');
        byte[]? data = parts switch
        {
            ["rev", var id, var rev] => _files.Values.FirstOrDefault(n => n.Id == id)?.Revisions.FirstOrDefault(r => r.RevId == rev).Data,
            ["trash", var id] => _trash.GetValueOrDefault(id),
            _ => null,
        };
        if (data is null) throw new FileNotFoundException("gone");
        File.WriteAllBytes(destPath, data);
        return Task.CompletedTask;
    }

    // --- "who is syncing" notes, with a server clock that tests can move --------

    private readonly Dictionary<string, (string Json, DateTime Written)> _active = [];
    public DateTime ServerNow { get; set; } = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    /// <summary>Each write moves the server clock on a little, like real time passing.</summary>
    private DateTime Tick() => ServerNow = ServerNow.AddMilliseconds(1);
    public bool ActiveDeleteForbidden { get; set; }
    public int ActiveNoteCount { get { lock (_gate) return _active.Count; } }

    /// <summary>Runs before each listing of notes (lets a test make two PCs look at the same moment).</summary>
    public Func<Task>? BeforeListActive { get; set; }

    /// <summary>Runs right after a file was uploaded (e.g. "Inventor saved it again just then").</summary>
    public Action<string>? AfterUpload { get; set; }

    public async Task<List<ActiveSync>> ListActiveSyncsAsync(CancellationToken ct)
    {
        Net();
        if (BeforeListActive is { } hook) await hook();
        lock (_gate)
            return _active
                .Select(kv => ActiveSync.TryParse(kv.Value.Json)! with { Handle = kv.Key, WrittenUtc = kv.Value.Written })
                .ToList();
    }

    public Task<ActiveSync> SaveActiveSyncAsync(string? handle, ActiveSync note, CancellationToken ct)
    {
        Net();
        lock (_gate)
        {
            handle ??= "note" + ++_nextId;
            var at = Tick();
            _active[handle] = (note.Serialize(), at);
            return Task.FromResult(note with { Handle = handle, WrittenUtc = at });
        }
    }

    public Task RemoveActiveSyncAsync(string handle, CancellationToken ct)
    {
        Net();
        lock (_gate)
        {
            if (ActiveDeleteForbidden) throw new UnauthorizedAccessException("no delete");
            _active.Remove(handle);
        }
        return Task.CompletedTask;
    }

    public void BeginRun() { }
    public Task FinishRunAsync(int keepVersionsDays, CancellationToken ct) => Task.CompletedTask;
}
