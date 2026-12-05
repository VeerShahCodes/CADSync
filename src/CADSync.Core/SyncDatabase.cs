using System.Text.Json;

namespace CADSync.Core;

/// <summary>
/// Remembers what both sides looked like after the last sync. This is how CADSync
/// knows WHICH side changed a file (and so whether to send or receive it), and
/// whether a missing file was deleted or is just new on the other side.
/// Stored in the local folder: .cadsync\last-sync.json
/// </summary>
public sealed class SyncDatabase
{
    public sealed record Entry(FileStamp Local, FileStamp Remote);

    private readonly string _path;
    public Dictionary<string, Entry> Entries { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Which remote (IRemoteStore.Identity) these entries belong to. A different remote means start fresh.</summary>
    public string Remote { get; private set; } = "";

    private SyncDatabase(string localRoot)
    {
        _path = Path.Combine(localRoot, ExcludeFilter.MetaFolder, "last-sync.json");
    }

    public static SyncDatabase Load(string localRoot, string remoteIdentity)
    {
        var db = new SyncDatabase(localRoot) { Remote = remoteIdentity };
        try
        {
            if (File.Exists(db._path))
            {
                var data = JsonSerializer.Deserialize<Stored>(File.ReadAllText(db._path));
                if (data?.Remote is not null && data.Files is not null
                    && string.Equals(data.Remote, remoteIdentity, StringComparison.OrdinalIgnoreCase))
                {
                    db.Entries = new Dictionary<string, Entry>(data.Files, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch (JsonException)
        {
            // Corrupt file: treat as first sync (conflicts are asked, nothing is lost).
        }
        return db;
    }

    public void Save()
    {
        FileOps.EnsureHiddenFolder(Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.Serialize(new Stored(Remote, Entries), new JsonSerializerOptions { WriteIndented = true });
        FileOps.WriteAllTextAtomic(_path, json);
    }

    private sealed record Stored(string? Remote, Dictionary<string, Entry>? Files);
}
