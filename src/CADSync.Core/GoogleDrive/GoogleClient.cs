using System.Text.Json;
using Google.Apis.Auth.OAuth2;

namespace CADSync.Core;

/// <summary>
/// Google only lets an app sign people in if the app has an "OAuth client ID"
/// (FreeFileSync has its own). CADSync's comes from a file called
/// google-client.json, looked for in this order:
///   1. next to CADSync.exe
///   2. %APPDATA%\CADSync\google-client.json   (Settings → Import)
///   3. built into CADSync.exe (if it was present in src\CADSync.App when it was built)
/// See the README section "One-time: create CADSync's Google sign-in ID".
/// </summary>
public static class GoogleClient
{
    public const string FileName = "google-client.json";

    /// <summary>Set by the app at startup if a client file was built into the exe.</summary>
    public static byte[]? Embedded { get; set; }

    public static string UserFile => Path.Combine(AppSettings.ConfigDir, FileName);
    private static string ExeFile => Path.Combine(AppContext.BaseDirectory, FileName);

    public static bool IsConfigured => File.Exists(ExeFile) || File.Exists(UserFile) || Embedded is not null;

    public static ClientSecrets Load()
    {
        byte[]? bytes = File.Exists(ExeFile) ? File.ReadAllBytes(ExeFile)
            : File.Exists(UserFile) ? File.ReadAllBytes(UserFile)
            : Embedded;
        if (bytes is null) throw new GoogleClientMissingException();
        Validate(bytes);
        using var ms = new MemoryStream(bytes);
        return GoogleClientSecrets.FromStream(ms).Secrets;
    }

    /// <summary>Check a client file and copy it to %APPDATA%\CADSync.</summary>
    public static void Import(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Validate(bytes);
        Directory.CreateDirectory(AppSettings.ConfigDir);
        File.WriteAllBytes(UserFile, bytes);
    }

    private static void Validate(byte[] bytes)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(bytes); }
        catch (JsonException) { throw new InvalidDataException("That isn't a Google client file (it's not valid JSON)."); }
        using (doc)
        {
            if (doc.RootElement.TryGetProperty("web", out _))
                throw new InvalidDataException(
                    "That client ID is a \"Web application\". Create one of type \"Desktop app\" instead.");
            if (!doc.RootElement.TryGetProperty("installed", out var installed)
                || !installed.TryGetProperty("client_id", out _))
                throw new InvalidDataException("That file doesn't look like a Google OAuth client file (no \"installed\" client).");
        }
    }
}

public sealed class GoogleClientMissingException() : Exception(
    "CADSync doesn't have a Google sign-in ID yet, so it can't connect to Google Drive.\n\n" +
    "One person on the team creates it once (about 5 minutes, free) and shares the file " +
    "\"google-client.json\". See the README: \"One-time: create CADSync's Google sign-in ID\".\n\n" +
    "Then put google-client.json next to CADSync.exe, or use \"Import google-client.json…\".");
