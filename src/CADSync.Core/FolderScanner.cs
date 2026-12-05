namespace CADSync.Core;

/// <summary>Lists every file in a folder (all types), skipping excluded ones.</summary>
public static class FolderScanner
{
    /// <summary>Relative path (case-insensitive) -> size and modified time.</summary>
    public static Dictionary<string, FileStamp> Scan(string root, ExcludeFilter filter, List<string>? errors = null)
    {
        var result = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        var rootDir = new DirectoryInfo(root);
        if (!rootDir.Exists) throw new DirectoryNotFoundException($"Folder not found: {root}");
        Walk(rootDir, "", filter, result, errors);
        return result;
    }

    private static void Walk(DirectoryInfo dir, string rel, ExcludeFilter filter,
        Dictionary<string, FileStamp> result, List<string>? errors)
    {
        FileSystemInfo[] entries;
        try
        {
            entries = dir.GetFileSystemInfos();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            errors?.Add($"Can't read folder {dir.FullName}: {e.Message}");
            return;
        }

        foreach (var entry in entries)
        {
            var childRel = rel.Length == 0 ? entry.Name : rel + "\\" + entry.Name;
            if (entry is DirectoryInfo sub)
            {
                // Don't follow junctions/symlinks (avoids loops).
                if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && sub.LinkTarget is not null) continue;
                if (!filter.IsFolderExcluded(sub.Name, childRel))
                    Walk(sub, childRel, filter, result, errors);
            }
            else if (entry is FileInfo file && !filter.IsFileExcluded(file.Name, childRel))
            {
                result[childRel] = FileStamp.Of(file);
            }
        }
    }
}
