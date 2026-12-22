using System.Text.Json;

namespace CADSync.Core;

/// <summary>
/// History entries that haven't reached the team copy yet. An entry is saved on this PC first
/// (.cadsync\unsent-history\) and removed once it was sent, so it isn't lost if the internet
/// is gone, or CADSync is closed, right at the end of a sync. It's sent at the next chance.
/// </summary>
public sealed class HistoryOutbox(string localRoot, string remoteIdentity)
{
    private sealed record Unsent(string Remote, HistoryEntry Entry);

    private string Dir => Path.Combine(localRoot, ExcludeFilter.MetaFolder, "unsent-history");

    /// <summary>Entries waiting to be sent to this team copy.</summary>
    public int Count => Files().Count();

    public void Add(HistoryEntry entry)
    {
        FileOps.EnsureHiddenFolder(Path.Combine(localRoot, ExcludeFilter.MetaFolder));
        FileOps.WriteAllTextAtomic(Path.Combine(Dir, HistoryLog.FileName(entry)),
            JsonSerializer.Serialize(new Unsent(remoteIdentity, entry)));
    }

    /// <summary>Send everything that's waiting. Returns false if something still couldn't be sent.</summary>
    public async Task<bool> SendAsync(IRemoteStore remote, CancellationToken ct = default)
    {
        foreach (var (path, entry) in Files().ToList())
        {
            try { await remote.WriteHistoryAsync(entry, ct); }
            catch (Exception) { return false; }   // still offline: keep it for next time
            FileOps.DeleteQuietly(path);
        }
        return true;
    }

    private IEnumerable<(string Path, HistoryEntry Entry)> Files()
    {
        if (!Directory.Exists(Dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(Dir, "*.json").Order())
        {
            Unsent? u = null;
            try { u = JsonSerializer.Deserialize<Unsent>(File.ReadAllText(f)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            // Entries for another team folder wait until that one is synced again.
            if (u?.Entry is not null && string.Equals(u.Remote, remoteIdentity, StringComparison.OrdinalIgnoreCase))
                yield return (f, u.Entry);
        }
    }
}
