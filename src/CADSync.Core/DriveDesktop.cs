namespace CADSync.Core;

/// <summary>Finds the Google Drive for Desktop app's drive letter (usually G:).</summary>
public static class DriveDesktop
{
    public static string? FindRoot()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && d.VolumeLabel.Contains("Google Drive", StringComparison.OrdinalIgnoreCase))
                    return d.RootDirectory.FullName;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>The usual starting points inside the Drive: "My Drive" and "Shared drives".</summary>
    public static string? BestStartFolder()
    {
        var root = FindRoot();
        if (root is null) return null;
        foreach (var sub in new[] { "Shared drives", "My Drive" })
        {
            var p = Path.Combine(root, sub);
            if (Directory.Exists(p)) return p;
        }
        return root;
    }
}
