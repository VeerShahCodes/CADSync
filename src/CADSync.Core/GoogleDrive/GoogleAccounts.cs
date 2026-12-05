using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace CADSync.Core;

/// <summary>A drive the user can sync with: "My Drive" (Id null) or a shared drive.</summary>
public sealed record DriveChoice(string? Id, string Name)
{
    /// <summary>The id of the drive's top folder.</summary>
    public string RootFolderId => Id ?? "root";
    public override string ToString() => Name;
}

public sealed record FolderChoice(string Id, string Name);

/// <summary>
/// Google accounts connected to CADSync on this PC, like FreeFileSync's
/// "Connected user accounts". Signing in opens the browser; the sign-in is then
/// remembered in %APPDATA%\CADSync\google\ (only on this PC).
/// </summary>
public sealed class GoogleAccounts
{
    private static readonly string[] Scopes = [DriveService.Scope.Drive];
    private sealed record Account(string Email, string Key);

    private readonly string _listFile;
    private readonly FileDataStore _tokens;
    private readonly List<Account> _accounts;

    public GoogleAccounts(string? folder = null)
    {
        folder ??= Path.Combine(AppSettings.ConfigDir, "google");
        Directory.CreateDirectory(folder);
        _listFile = Path.Combine(folder, "accounts.json");
        _tokens = new FileDataStore(Path.Combine(folder, "tokens"), fullPath: true);
        _accounts = File.Exists(_listFile)
            ? JsonSerializer.Deserialize<List<Account>>(File.ReadAllText(_listFile)) ?? []
            : [];
    }

    public IReadOnlyList<string> Emails => _accounts.Select(a => a.Email).ToList();

    private void Save() => FileOps.WriteAllTextAtomic(_listFile, JsonSerializer.Serialize(_accounts));

    /// <summary>Open the browser so the user can sign in with Google. Returns the account's email.</summary>
    public async Task<string> AddAsync(CancellationToken ct)
    {
        var secrets = GoogleClient.Load();
        var key = Guid.NewGuid().ToString("N");
        var cred = await GoogleWebAuthorizationBroker.AuthorizeAsync(secrets, Scopes, key, ct, _tokens);
        using var svc = MakeService(cred);
        var about = svc.About.Get();
        about.Fields = "user(emailAddress)";
        var email = (await about.ExecuteAsync(ct)).User?.EmailAddress ?? "Google account";

        var old = _accounts.FirstOrDefault(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
        if (old is not null)
        {
            await _tokens.DeleteAsync<TokenResponse>(old.Key);
            _accounts.Remove(old);
        }
        _accounts.Add(new Account(email, key));
        Save();
        return email;
    }

    /// <summary>
    /// A ready-to-use Drive connection for an account. If the saved sign-in has expired
    /// or was revoked, the browser opens so the user can sign in again.
    /// </summary>
    public async Task<DriveService> ServiceAsync(string email, CancellationToken ct)
    {
        var acct = _accounts.FirstOrDefault(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"{email} isn't connected on this PC. Click \"Google Drive…\" and add the account.");
        var secrets = GoogleClient.Load();
        var cred = await GoogleWebAuthorizationBroker.AuthorizeAsync(secrets, Scopes, acct.Key, ct, _tokens);
        try
        {
            await cred.GetAccessTokenForRequestAsync(cancellationToken: ct);
        }
        catch (TokenResponseException)
        {
            // Saved sign-in no longer valid: forget it and sign in again.
            await _tokens.DeleteAsync<TokenResponse>(acct.Key);
            cred = await GoogleWebAuthorizationBroker.AuthorizeAsync(secrets, Scopes, acct.Key, ct, _tokens);
        }
        return MakeService(cred);
    }

    /// <summary>Sign out: revoke CADSync's access and forget the account on this PC.</summary>
    public async Task RemoveAsync(string email, CancellationToken ct)
    {
        var acct = _accounts.FirstOrDefault(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
        if (acct is null) return;
        try
        {
            var token = await _tokens.GetAsync<TokenResponse>(acct.Key);
            if (token is not null && GoogleClient.IsConfigured)
            {
                var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
                {
                    ClientSecrets = GoogleClient.Load(), Scopes = Scopes, DataStore = _tokens,
                });
                await flow.RevokeTokenAsync(acct.Key, token.RefreshToken ?? token.AccessToken, ct);
            }
        }
        catch (Exception) { /* offline or already revoked: still forget it locally */ }
        await _tokens.DeleteAsync<TokenResponse>(acct.Key);
        _accounts.Remove(acct);
        Save();
    }

    private static DriveService MakeService(UserCredential cred) => new(new BaseClientService.Initializer
    {
        HttpClientInitializer = cred,
        ApplicationName = "CADSync",
    });

    // ------------------------------------------------------------------ browsing

    /// <summary>"My Drive" plus every shared drive the account can see.</summary>
    public static async Task<List<DriveChoice>> ListDrivesAsync(DriveService svc, CancellationToken ct)
    {
        var list = new List<DriveChoice> { new(null, "My Drive") };
        string? page = null;
        do
        {
            var r = svc.Drives.List();
            r.PageSize = 100;
            r.PageToken = page;
            r.Fields = "nextPageToken, drives(id,name)";
            var res = await r.ExecuteAsync(ct);
            foreach (var d in res.Drives ?? []) list.Add(new DriveChoice(d.Id, d.Name));
            page = res.NextPageToken;
        } while (page is not null);
        return list;
    }

    /// <summary>Sub-folders of a folder, sorted by name.</summary>
    public static async Task<List<FolderChoice>> ListFoldersAsync(DriveService svc, DriveChoice drive, string parentId, CancellationToken ct)
    {
        var list = new List<FolderChoice>();
        string? page = null;
        do
        {
            var r = svc.Files.List();
            r.Q = $"'{parentId.Replace("'", "\\'")}' in parents and mimeType = '{GoogleDriveRemote.FolderMime}' and trashed = false";
            r.Fields = "nextPageToken, files(id,name)";
            r.OrderBy = "name";
            r.PageSize = 1000;
            r.PageToken = page;
            r.SupportsAllDrives = true;
            r.IncludeItemsFromAllDrives = true;
            if (drive.Id is not null) { r.Corpora = "drive"; r.DriveId = drive.Id; }
            var res = await r.ExecuteAsync(ct);
            foreach (var f in res.Files ?? [])
                if (f.Name != ExcludeFilter.MetaFolder) list.Add(new FolderChoice(f.Id, f.Name));
            page = res.NextPageToken;
        } while (page is not null);
        return list;
    }

    public static async Task<string> CreateFolderAsync(DriveService svc, string parentId, string name, CancellationToken ct)
    {
        var c = svc.Files.Create(new DriveFile { Name = name, MimeType = GoogleDriveRemote.FolderMime, Parents = [parentId] });
        c.SupportsAllDrives = true;
        c.Fields = "id";
        return (await c.ExecuteAsync(ct)).Id;
    }
}
