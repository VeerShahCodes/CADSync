using System.Text.Json;

namespace CADSync.Core;

/// <summary>Per-user settings, stored in %APPDATA%\CADSync\settings.json.</summary>
public sealed class AppSettings
{
    public string UserName { get; set; } = "";
    public string LocalFolder { get; set; } = "";

    /// <summary>"google" = Google Drive over the internet; "folder" = a folder on this PC/network.</summary>
    public string RemoteType { get; set; } = "google";

    // RemoteType == "folder"
    public string DriveFolder { get; set; } = "";

    // RemoteType == "google"
    public string GoogleAccount { get; set; } = "";
    public string GoogleDriveId { get; set; } = "";     // "" = My Drive, else a shared drive id
    public string GoogleDriveName { get; set; } = "";
    public string GoogleFolderId { get; set; } = "";    // folder to sync ("root" or the drive id = top level)
    public string GoogleFolderPath { get; set; } = "";  // for display, e.g. \2027 CAD

    public List<string> Excludes { get; set; } = [.. ExcludeFilter.Defaults];

    /// <summary>Which of ExcludeFilter.AddedLater have been merged into Excludes.</summary>
    public int ExcludesVersion { get; set; }
    public int KeepVersionsDays { get; set; } = 30;
    public bool AskForMessage { get; set; } = true;

    // Window size when it was last closed (0 = not saved yet).
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    public bool UsesGoogle => RemoteType == "google";

    public bool RemoteChosen => UsesGoogle
        ? GoogleAccount.Length > 0 && GoogleFolderId.Length > 0
        : DriveFolder.Length > 0;

    public string RemoteDescription => UsesGoogle
        ? (RemoteChosen ? $"{GoogleDriveName} › {GoogleFolderPath}    ({GoogleAccount})" : "")
        : DriveFolder;

    public static string ConfigDir =>
        Environment.GetEnvironmentVariable("CADSYNC_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CADSync");

    public static string DefaultPath => Path.Combine(ConfigDir, "settings.json");

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
                // Settings from before Google Drive sign-in existed only had a folder.
                if (s.GoogleFolderId.Length == 0 && s.DriveFolder.Length > 0 && !File.ReadAllText(path).Contains("RemoteType"))
                    s.RemoteType = "folder";
                s.AddNewDefaultExcludes();
                return s;
            }
        }
        catch (JsonException) { }
        return new AppSettings();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        FileOps.WriteAllTextAtomic(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public ExcludeFilter Filter() => new(Excludes);

    /// <summary>Add default ignore rules that are newer than these settings (each only once, so removing one sticks).</summary>
    public void AddNewDefaultExcludes()
    {
        foreach (var (version, pattern) in ExcludeFilter.AddedLater)
        {
            if (version <= ExcludesVersion) continue;
            if (!Excludes.Contains(pattern, StringComparer.OrdinalIgnoreCase)) Excludes.Add(pattern);
            ExcludesVersion = version;
        }
    }
}
