using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CADSync.Core;
using Google.Apis.Drive.v3;
using Google.Apis.Services;

namespace CADSync.Tests;

/// <summary>
/// A tiny Google Drive on this PC that speaks the real HTTP API (list, get, download, resumable
/// upload, trash, delete), so the real <see cref="GoogleDriveRemote"/> can be tested without a
/// Google account, including with connections that really break.
/// </summary>
public sealed class DriveServer : IDisposable
{
    private sealed class Item
    {
        public string Id = "", Name = "", Mime = "", Parent = "", Rev = "";
        public byte[] Data = [];
        public DateTime Modified = DateTime.UtcNow, Created = DateTime.UtcNow;
        public bool Trashed;
    }
    private sealed record Session(string? Id, JsonElement Meta, MemoryStream Data);

    public const string RootId = "root-folder";
    private readonly string _url;
    private readonly object _gate = new();
    private readonly Dictionary<string, Item> _items = [];
    private readonly ConcurrentDictionary<string, Session> _sessions = [];
    private HttpListener? _listener;
    private int _next;

    /// <summary>Runs after each finished upload with the file's name.</summary>
    public Action<string>? Uploaded { get; set; }
    public TimeSpan Latency { get; set; } = TimeSpan.FromMilliseconds(5);

    public DriveServer()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        _url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        _items[RootId] = new Item { Id = RootId, Name = "Team", Mime = GoogleDriveRemote.FolderMime };
        Connect();
    }

    public GoogleDriveRemote NewRemote() => new(new DriveService(new BaseClientService.Initializer
    {
        BaseUri = _url + "drive/v3/", ApplicationName = "test", GZipEnabled = false,
    }), "drive", RootId, "Team");

    /// <summary>The internet is gone: open connections break and new ones are refused.</summary>
    public void Disconnect() { var l = Interlocked.Exchange(ref _listener, null); l?.Abort(); }

    public void Connect()
    {
        if (_listener is not null) return;
        var l = new HttpListener { Prefixes = { _url } };
        l.Start();
        _listener = l;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext c;
                try { c = await l.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(Latency); await HandleAsync(c); }
                    catch (Exception) { try { c.Response.Abort(); } catch { } }
                });
            }
        });
    }

    public void Dispose() => Disconnect();

    public int FileCount(string name) { lock (_gate) return _items.Values.Count(i => i.Name == name && !i.Trashed); }

    private async Task HandleAsync(HttpListenerContext c)
    {
        var path = c.Request.Url!.AbsolutePath;
        var q = c.Request.QueryString;
        var body = new MemoryStream();
        await c.Request.InputStream.CopyToAsync(body);

        if (path.StartsWith("/session/")) { Put(c, path[9..], body); return; }
        var id = Regex.Match(path, "/files/([^/]+)$") is { Success: true } m ? m.Groups[1].Value : null;
        if (path.StartsWith("/upload/"))
        {
            var sid = Guid.NewGuid().ToString("N");
            _sessions[sid] = new Session(id, Parse(body), new MemoryStream());
            c.Response.Headers["Location"] = _url + "session/" + sid;
            c.Response.Close();
            return;
        }
        Item? item;
        lock (_gate) item = id is null ? null : _items.GetValueOrDefault(id);
        if (id is not null && item is null) { Reply(c, 404, new { error = new { code = 404, message = "not found" } }); return; }
        switch (c.Request.HttpMethod)
        {
            case "GET" when id is null: Reply(c, 200, new { files = List(q["q"]!, q["orderBy"]) }); break;
            case "GET" when q["alt"] == "media":
                c.Response.ContentLength64 = item!.Data.Length;
                await c.Response.OutputStream.WriteAsync(item.Data);
                c.Response.Close();
                break;
            case "GET": Reply(c, 200, Json(item!)); break;
            case "DELETE":
                lock (_gate) _items.Remove(id!);
                c.Response.StatusCode = 204;
                c.Response.Close();
                break;
            default: Reply(c, 200, Save(id, Parse(body), null)); break;
        }
    }

    private void Put(HttpListenerContext c, string sid, MemoryStream body)
    {
        var s = _sessions[sid];
        s.Data.Write(body.ToArray());
        var total = c.Request.Headers["Content-Range"]!.Split('/')[1];
        if (total == "*" || long.Parse(total) > s.Data.Length)
        {
            c.Response.StatusCode = 308;
            if (s.Data.Length > 0) c.Response.Headers["Range"] = $"bytes=0-{s.Data.Length - 1}";
            c.Response.Close();
            return;
        }
        var saved = Save(s.Id, s.Meta, s.Data.ToArray());
        Reply(c, 200, saved);
        Uploaded?.Invoke((string)saved["name"]!);
    }

    private Dictionary<string, object?> Save(string? id, JsonElement meta, byte[]? data)
    {
        lock (_gate)
        {
            var i = id is null ? new Item { Id = "id" + ++_next } : _items[id];
            _items[i.Id] = i;
            if (meta.TryGetProperty("name", out var n)) i.Name = n.GetString()!;
            if (meta.TryGetProperty("mimeType", out var mt)) i.Mime = mt.GetString()!;
            if (meta.TryGetProperty("parents", out var ps)) i.Parent = ps[0].GetString()!;
            if (meta.TryGetProperty("trashed", out var t)) i.Trashed = t.GetBoolean();
            if (data is not null) { i.Data = data; i.Rev = "r" + ++_next; i.Modified = DateTime.UtcNow; }
            if (meta.TryGetProperty("modifiedTime", out var mod)) i.Modified = mod.GetDateTime().ToUniversalTime();
            return Json(i);
        }
    }

    private List<Dictionary<string, object?>> List(string query, string? orderBy)
    {
        var parents = Regex.Matches(query, "'([^']+)' in parents").Select(x => x.Groups[1].Value).ToHashSet();
        var name = Regex.Match(query, @"name = '((?:[^'\\]|\\.)*)'") is { Success: true } n ? Regex.Unescape(n.Groups[1].Value) : null;
        bool only = query.Contains("mimeType = "), not = query.Contains("mimeType != ");
        lock (_gate)
        {
            var hits = _items.Values.Where(i => !i.Trashed && parents.Contains(i.Parent) && (name is null || i.Name == name)
                && (!only || i.Mime == GoogleDriveRemote.FolderMime) && (!not || i.Mime != GoogleDriveRemote.FolderMime));
            return (orderBy == "name desc" ? hits.OrderByDescending(i => i.Name) : hits.OrderBy(i => i.Created)).Select(Json).ToList();
        }
    }

    private static Dictionary<string, object?> Json(Item i) => new()
    {
        ["id"] = i.Id, ["name"] = i.Name, ["mimeType"] = i.Mime, ["parents"] = new[] { i.Parent }, ["size"] = i.Data.Length.ToString(),
        ["modifiedTime"] = i.Modified.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ["trashed"] = i.Trashed,
        ["md5Checksum"] = Convert.ToHexStringLower(MD5.HashData(i.Data)), ["headRevisionId"] = i.Rev,
    };

    private static JsonElement Parse(MemoryStream s) =>
        JsonDocument.Parse(s.Length == 0 ? "{}" : Encoding.UTF8.GetString(s.ToArray())).RootElement;

    private static void Reply(HttpListenerContext c, int status, object body)
    {
        c.Response.StatusCode = status;
        c.Response.ContentType = "application/json";
        c.Response.Close(JsonSerializer.SerializeToUtf8Bytes(body), false);
    }
}
