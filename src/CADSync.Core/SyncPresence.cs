using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CADSync.Core;

/// <summary>
/// "Someone is syncing right now": a small note each CADSync keeps on the team copy
/// (.cadsync\active\) while it syncs, with who, which PC and how far along.
/// </summary>
public sealed record ActiveSync
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string User { get; init; } = "";
    public string? Email { get; init; }
    public string Machine { get; init; } = "";
    public int ProcessId { get; init; }
    /// <summary>The writer's clock (only for showing "started 2 min ago").</summary>
    public DateTime StartedUtc { get; init; }
    public DateTime HeartbeatUtc { get; init; }
    /// <summary>Goes up every few seconds while the sync is alive.</summary>
    public long Beat { get; init; }
    public int Done { get; init; }
    public int Total { get; init; }
    public bool Finished { get; init; }

    /// <summary>Where the note is stored (Drive file id or file path). Filled in when read.</summary>
    [JsonIgnore] public string Handle { get; init; } = "";
    /// <summary>When the note was last written, by the team copy's clock (the same clock for everyone).</summary>
    [JsonIgnore] public DateTime WrittenUtc { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this);

    public static ActiveSync? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ActiveSync>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>"Alex Kim (ALEX-LAPTOP)".</summary>
    public string Who => Machine.Length > 0 ? $"{User} ({Machine})" : User;

    /// <summary>"Alex Kim (ALEX-LAPTOP) is syncing: 40 of 120 files".</summary>
    public string Describe() =>
        $"{Who} is syncing" + (Total > 0 ? $": {Math.Min(Done, Total)} of {Total} files" : "");
}

/// <summary>
/// Makes sure two people never sync the same team copy at the same moment, and lets
/// everyone see who is syncing right now.
///
/// Before a sync, CADSync looks for other people's notes. If there are none, it writes its
/// own and looks again: if two people pressed Sync at the same instant, the note the team
/// copy received first wins, and the other person waits. While syncing, the note is
/// refreshed every few seconds. A note that stops being refreshed (PC crashed, laptop
/// closed, Wi-Fi gone) is ignored after a minute and a half.
///
/// PCs' clocks can disagree, so "still alive" is judged by watching the note change,
/// not by comparing times between PCs.
/// </summary>
public sealed class SyncPresence(IRemoteStore remote, string user, string? email, string machine)
{
    public TimeSpan HeartbeatEvery { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>A note that hasn't changed for this long is from a sync that died.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromSeconds(90);
    /// <summary>A note seen for the first time whose own clock says it's older than this is ignored right away.</summary>
    public TimeSpan FirstLookMaxAge { get; set; } = TimeSpan.FromMinutes(3);
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    /// <summary>This program's process id (tests pretend to be several programs).</summary>
    public int ProcessId { get; set; } = Environment.ProcessId;
    /// <summary>Is that CADSync still running on this PC? (A leftover note from a crash can be reused.)</summary>
    public Func<int, bool> ProcessRunning { get; set; } = IsRunning;
    /// <summary>
    /// Google Drive's folder listing can lag a moment behind a new file, so after writing our note
    /// we look again after each of these waits. If any look shows someone who started first, we wait.
    /// </summary>
    public TimeSpan[] SettleChecks { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2.5)];

    private readonly string? _email = email is null ? null : Team.Normalize(email);
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Beat, DateTime SeenAt, bool Alive)> _seen = [];
    private ActiveSync? _me;
    private CancellationTokenSource? _beatCts;
    private Task? _beatTask;
    private volatile int _done, _total;
    private readonly SemaphoreSlim _confirmLock = new(1, 1);
    private DateTime _confirmedAt;   // our note was certainly fresh on the team copy at this time

    /// <summary>
    /// If our note couldn't be refreshed for this long (no internet, laptop asleep), teammates may
    /// soon think we're gone and start syncing. Must be well below <see cref="StaleAfter"/>.
    /// </summary>
    public TimeSpan ReconfirmAfter { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>We've been out of touch: call <see cref="ReconfirmAsync"/> before changing anything.</summary>
    public bool NeedsReconfirm
    {
        get { lock (_gate) return _me is not null && Clock() - _confirmedAt > ReconfirmAfter; }
    }

    private void Confirmed(DateTime at) { lock (_gate) _confirmedAt = at; }

    public bool IsSyncing => _me is not null;

    /// <summary>Other people (or PCs) syncing this team copy right now, longest-running first.</summary>
    public async Task<List<ActiveSync>> OthersAsync(CancellationToken ct)
    {
        return Others(await remote.ListActiveSyncsAsync(ct));
    }

    /// <summary>
    /// Claim the team copy for a sync of <paramref name="total"/> files. Returns an empty
    /// list if you may go ahead, otherwise who you have to wait for.
    /// </summary>
    public async Task<List<ActiveSync>> TryStartAsync(int total, CancellationToken ct)
    {
        if (_me is not null) return [];
        var all = await remote.ListActiveSyncsAsync(ct);
        var others = all.Where(a => !IsMyLeftover(a) && IsAlive(a)).ToList();
        if (others.Count > 0) return others;

        // A note an earlier run of CADSync on this PC left behind (it crashed): reuse it, so
        // notes don't pile up when deleting isn't allowed (shared drive "Contributors").
        var leftovers = all.Where(IsMyLeftover).ToList();
        string? reuse = leftovers.FirstOrDefault()?.Handle;
        foreach (var extra in leftovers.Skip(1))
        {
            try { await remote.RemoveActiveSyncAsync(extra.Handle, ct); } catch (Exception e) when (e is not OperationCanceledException) { }
        }

        var now = Clock();
        _done = 0;
        _total = total;
        var me = new ActiveSync
        {
            User = user, Email = _email, Machine = machine, ProcessId = ProcessId,
            StartedUtc = now, HeartbeatUtc = now, Beat = 1, Total = total,
        };
        var saved = await remote.SaveActiveSyncAsync(reuse, me, ct);
        Confirmed(now);
        _me = saved;

        // Did someone else press Sync at the same moment? The note the team copy got first wins
        // (by the team copy's clock, the same for everyone), and a note that has already been
        // refreshed was there before ours.
        try
        {
            foreach (var wait in SettleChecks.DefaultIfEmpty(TimeSpan.Zero))
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                all = await remote.ListActiveSyncsAsync(ct);
                var first = all.Where(a => a.Id != me.Id && !IsMyLeftover(a) && IsAlive(a)
                                           && (a.Beat > 1 || a.WrittenUtc < saved.WrittenUtc
                                               || (a.WrittenUtc == saved.WrittenUtc && string.CompareOrdinal(a.Id, me.Id) < 0)))
                    .ToList();
                if (first.Count > 0)
                {
                    await StopAsync();
                    return first;
                }
            }
        }
        catch
        {
            await StopAsync();
            throw;
        }

        _beatCts = new CancellationTokenSource();
        var token = _beatCts.Token;
        _beatTask = Task.Run(() => HeartbeatLoopAsync(token));
        return [];
    }

    /// <summary>How far along this PC's sync is (shown to teammates at the next refresh).</summary>
    public void Report(int done, int total)
    {
        _done = done;
        _total = total;
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(HeartbeatEvery, ct); }
            catch (OperationCanceledException) { return; }
            if (_me is null) return;
            try
            {
                if (NeedsReconfirm) { await ReconfirmAsync(ct); continue; }
                await _confirmLock.WaitAsync(ct);
                try { await BeatAsync(ct); }
                finally { _confirmLock.Release(); }
            }
            catch (Exception) { /* offline for a moment: try again next beat */ }
        }
    }

    /// <summary>Refresh our note (or write it again if it's gone).</summary>
    private async Task BeatAsync(CancellationToken ct, bool noteIsGone = false)
    {
        var me = _me;
        if (me is null) return;
        var now = Clock();   // before sending: teammates start counting no earlier than this
        me = me with { Beat = me.Beat + 1, HeartbeatUtc = now, Done = _done, Total = _total };
        var saved = await remote.SaveActiveSyncAsync(noteIsGone ? null : me.Handle, me, ct);
        if (_me is null) return;
        _me = saved;
        Confirmed(now);
    }

    /// <summary>
    /// After being out of touch: did someone else start syncing meanwhile? Returns them (wait, then
    /// ask again), or an empty list if the team copy is still ours and the sync can go on.
    /// </summary>
    public async Task<List<ActiveSync>> ReconfirmAsync(CancellationToken ct)
    {
        await _confirmLock.WaitAsync(ct);
        try
        {
            if (!NeedsReconfirm) return [];
            var all = await remote.ListActiveSyncsAsync(ct);
            var others = Others(all);
            if (others.Count > 0) return others;

            await BeatAsync(ct, noteIsGone: _me is { } me && all.All(a => a.Id != me.Id));
            // Someone may have started in the same moment; look again like at the start of a sync.
            foreach (var wait in SettleChecks.DefaultIfEmpty(TimeSpan.Zero))
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                others = Others(await remote.ListActiveSyncsAsync(ct));
                if (others.Count == 0) continue;
                Confirmed(DateTime.MinValue);   // not ours after all
                return others;
            }
            return [];
        }
        catch
        {
            Confirmed(DateTime.MinValue);   // couldn't finish checking
            throw;
        }
        finally { _confirmLock.Release(); }
    }

    private List<ActiveSync> Others(List<ActiveSync> all) =>
        all.Where(a => !IsMine(a) && !IsMyLeftover(a) && IsAlive(a)).OrderBy(a => a.StartedUtc).ToList();

    /// <summary>Sync finished (or stopped): remove the note so others can sync.</summary>
    public async Task StopAsync()
    {
        var me = _me;
        _me = null;
        if (_beatCts is not null)
        {
            _beatCts.Cancel();
            try { if (_beatTask is not null) await _beatTask; } catch { }
            _beatCts.Dispose();
            _beatCts = null;
            _beatTask = null;
        }
        if (me is null) return;
        try { await remote.RemoveActiveSyncAsync(me.Handle, CancellationToken.None); }
        catch
        {
            // Not allowed to delete files there? Then mark it finished instead (it's reused next time).
            try { await remote.SaveActiveSyncAsync(me.Handle, me with { Finished = true, Beat = me.Beat + 1 }, CancellationToken.None); }
            catch { /* it goes stale by itself */ }
        }
    }

    private bool IsMine(ActiveSync a) => _me is not null && a.Id == _me.Id;

    /// <summary>
    /// An old note from this same person on this same PC: its CADSync isn't running any more, or it's
    /// from an earlier sync of this very CADSync that couldn't be removed (no internet).
    /// </summary>
    private bool IsMyLeftover(ActiveSync a) =>
        !IsMine(a)
        && string.Equals(a.Machine, machine, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.User, user, StringComparison.Ordinal)
        && string.Equals(a.Email ?? "", _email ?? "", StringComparison.OrdinalIgnoreCase)
        && (a.Finished || a.ProcessId == 0 || a.ProcessId == ProcessId || !ProcessRunning(a.ProcessId));

    private bool IsAlive(ActiveSync a)
    {
        if (a.Finished) return false;
        if (IsMine(a)) return true;
        var now = Clock();
        var key = a.Handle + "|" + a.Id;
        lock (_gate)
        {
            if (!_seen.TryGetValue(key, out var s))
            {
                // Recent by the writer's clock or by the team copy's: if either PC's clock is off,
                // err on the side of "someone is syncing".
                bool recent = (now - a.HeartbeatUtc).Duration() < FirstLookMaxAge
                              || (a.WrittenUtc != default && (now - a.WrittenUtc).Duration() < FirstLookMaxAge);
                _seen[key] = (a.Beat, now, recent);
                return recent;
            }
            if (s.Beat != a.Beat)
            {
                _seen[key] = (a.Beat, now, true);
                return true;
            }
            return s.Alive && now - s.SeenAt < StaleAfter;
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
