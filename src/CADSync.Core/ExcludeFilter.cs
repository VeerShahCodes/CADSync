using System.Text.RegularExpressions;

namespace CADSync.Core;

/// <summary>
/// Decides which files are left out of the sync. One pattern per entry:
///   OldVersions\      a folder with this name, anywhere
///   ~*  *.lck         file names (wildcards * and ?)
///   Renders\*.png     a pattern with a backslash matches the whole relative path
/// Matching ignores upper/lower case, like Windows.
/// </summary>
public sealed class ExcludeFilter
{
    /// <summary>Always skipped: CADSync's own folder and temp files.</summary>
    public const string MetaFolder = ".cadsync";
    public const string TempPrefix = "~cadsync-";

    public static readonly string[] Defaults =
    [
        @"OldVersions\",   // Inventor's automatic backups
        "~*",              // temp files (Inventor, Office)
        "*.lck",           // Inventor lock files
        "*.tmp",
        "desktop.ini",
        "Thumbs.db",
        @".tmp.drivedownload\",
        @".tmp.driveupload\",
        "*.ffs_*",         // FreeFileSync's database, lock and temp files (sync.ffs_db, sync.ffs_lock…)
    ];

    /// <summary>Default patterns added after the first release, so existing settings pick them up once.</summary>
    public static readonly (int Version, string Pattern)[] AddedLater = [(1, "*.ffs_*")];

    private readonly HashSet<string> _folderNames = new(StringComparer.OrdinalIgnoreCase) { MetaFolder };
    private readonly List<Regex> _folderPatterns = [];
    private readonly List<Regex> _namePatterns = [];
    private readonly List<Regex> _pathPatterns = [];

    public ExcludeFilter(IEnumerable<string> patterns)
    {
        foreach (var raw in patterns)
        {
            var p = raw.Trim().Replace('/', '\\').TrimStart('\\');
            if (p.Length == 0 || p.StartsWith('#')) continue;
            if (p.EndsWith('\\'))
            {
                var name = p.TrimEnd('\\');
                if (name.Contains('\\')) _pathPatterns.Add(Wild(name + @"\*"));
                else if (name.IndexOfAny(['*', '?']) >= 0) _folderPatterns.Add(Wild(name));
                else _folderNames.Add(name);
            }
            else if (p.Contains('\\')) _pathPatterns.Add(Wild(p));
            else _namePatterns.Add(Wild(p));
        }
    }

    private static Regex Wild(string pattern) => new(
        "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public bool IsFolderExcluded(string folderName, string relativePath) =>
        _folderNames.Contains(folderName)
        || _folderPatterns.Any(r => r.IsMatch(folderName))
        || _pathPatterns.Any(r => r.IsMatch(relativePath + @"\"));

    public bool IsFileExcluded(string fileName, string relativePath) =>
        fileName.StartsWith(TempPrefix, StringComparison.OrdinalIgnoreCase)
        || _namePatterns.Any(r => r.IsMatch(fileName))
        || _pathPatterns.Any(r => r.IsMatch(relativePath));
}
