namespace CADSync.Core;

/// <summary>Small, careful file helpers.</summary>
public static class FileOps
{
    /// <summary>
    /// Copy src over dest without ever leaving a half-written dest:
    /// copy to a temp file next to dest, then swap it in. Keeps the modified time.
    /// </summary>
    public static void CopyAtomic(string src, string dest)
    {
        var dir = Path.GetDirectoryName(dest)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, ExcludeFilter.TempPrefix + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(src, tmp, overwrite: true);
            File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(src));
            Retry(() => File.Move(tmp, dest, overwrite: true));
        }
        finally
        {
            if (File.Exists(tmp)) TryDelete(tmp);
        }
    }

    /// <summary>
    /// Move a file into a backup folder (keeping its relative path) instead of deleting it.
    /// Returns where it ended up.
    /// </summary>
    public static string MoveToBackup(string file, string backupRoot, string relativePath)
    {
        var target = Path.Combine(backupRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target)) target = Path.Combine(Path.GetDirectoryName(target)!,
            Path.GetFileNameWithoutExtension(target) + "_" + Guid.NewGuid().ToString("N")[..6] + Path.GetExtension(target));
        Retry(() => File.Move(file, target));
        return target;
    }

    /// <summary>Lower-case hex MD5 of a file (Google Drive reports md5Checksum for every binary file).</summary>
    public static async Task<string> Md5Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        using var md5 = System.Security.Cryptography.MD5.Create();
        return Convert.ToHexStringLower(await md5.ComputeHashAsync(fs, ct));
    }

    public static string TempPathNextTo(string dest) =>
        Path.Combine(Path.GetDirectoryName(dest)!, ExcludeFilter.TempPrefix + Guid.NewGuid().ToString("N") + ".tmp");

    public static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static void WriteAllTextAtomic(string path, string text)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, ExcludeFilter.TempPrefix + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(tmp, text);
        Retry(() => File.Move(tmp, path, overwrite: true));
    }

    /// <summary>Remove now-empty folders above a deleted file, up to (not including) root.</summary>
    public static void RemoveEmptyParents(string file, string root)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd('\\');
        var dir = Path.GetDirectoryName(Path.GetFullPath(file));
        while (dir is not null && dir.Length > rootFull.Length
               && dir.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any()) return;
                Directory.Delete(dir);
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            dir = Path.GetDirectoryName(dir);
        }
    }

    public static void EnsureHiddenFolder(string dir)
    {
        if (Directory.Exists(dir)) return;
        var info = Directory.CreateDirectory(dir);
        try { info.Attributes |= FileAttributes.Hidden; } catch (IOException) { }
    }

    /// <summary>Google Drive, antivirus or the indexer can hold a file for a moment; retry briefly.</summary>
    public static void Retry(Action action, int attempts = 5)
    {
        for (int i = 0; ; i++)
        {
            try { action(); return; }
            catch (IOException) when (i < attempts - 1) { Thread.Sleep(150 * (1 << i)); }
            catch (UnauthorizedAccessException) when (i < attempts - 1) { Thread.Sleep(150 * (1 << i)); }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>True if the two files have exactly the same bytes.</summary>
    public static bool SameContent(string a, string b)
    {
        using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        if (fa.Length != fb.Length) return false;
        var ba = new byte[1 << 16];
        var bb = new byte[1 << 16];
        while (true)
        {
            int na = fa.ReadAtLeast(ba, ba.Length, throwOnEndOfStream: false);
            int nb = fb.ReadAtLeast(bb, bb.Length, throwOnEndOfStream: false);
            if (na != nb) return false;
            if (na == 0) return true;
            if (!ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
        }
    }
}
