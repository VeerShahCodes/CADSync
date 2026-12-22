using System.Diagnostics;
using CADSync.Core;

namespace CADSync.App;

/// <summary>
/// The big "what's happening" box shown above the file list while comparing or syncing:
///   Syncing…   12 of 40 files done  ·  28 left  ·  1 failed
///   [██████████░░░░░░░░░░]
///   18.2 MB of 52.0 MB  ·  ⏱ 0:42 elapsed  ·  about 1:10 left  ·  1.2 MB/s
///   Now: ← Getting  Intake\Parts\Bracket.ipt
/// The timer ticks every half second, so it's obvious CADSync is still working.
/// </summary>
internal sealed class ProgressPanel : Panel
{
    private readonly Label _title = new() { AutoSize = true, Font = new Font("Segoe UI Semibold", 13f), Margin = new Padding(0) };
    private readonly Label _counts = new() { AutoSize = true, Font = new Font("Segoe UI", 12f), Margin = new Padding(14, 3, 0, 0) };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 22, Maximum = 1000, Margin = new Padding(0, 6, 0, 6) };
    private readonly Label _detail = new() { AutoSize = true, Font = new Font("Segoe UI", 10.5f), Margin = new Padding(0, 2, 0, 0) };
    private readonly Label _current = new() { AutoSize = false, Dock = DockStyle.Top, AutoEllipsis = true, ForeColor = Color.DimGray, Font = new Font("Segoe UI", 10f) };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 500 };
    private readonly Stopwatch _clock = new();

    private bool _syncing;
    private int _done, _total, _failed;
    private long _bytesDone, _bytesTotal;
    private string _currentLabel = "";
    private string _phase = "";
    private string? _paused;   // why the sync is paused, or null

    public ProgressPanel()
    {
        Dock = DockStyle.Top;
        Visible = false;
        BackColor = Normal;
        Padding = new Padding(16, 10, 16, 10);

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        top.Controls.AddRange([_title, _counts]);
        var detailRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0) };
        detailRow.Controls.Add(_detail);
        _current.Height = _current.Font.Height + 6;
        var spacer = new Panel { Dock = DockStyle.Top, Height = 6 };

        // Docked Top controls stack in reverse order of adding.
        Controls.Add(_current);
        Controls.Add(detailRow);
        Controls.Add(spacer);
        Controls.Add(_bar);
        Controls.Add(top);

        _tick.Tick += (_, _) => Render();
    }

    /// <summary>Height that fits the contents (call after the panel has a parent).</summary>
    private void FitHeight() =>
        Height = Padding.Vertical + _title.PreferredHeight + _bar.Height + 6 + _detail.PreferredHeight + _current.Height + 12;

    public TimeSpan Elapsed => _clock.Elapsed;

    public void StartCompare(string what)
    {
        _syncing = false;
        _phase = what;
        _title.Text = "🔍  Comparing…";
        _counts.Text = "";
        _bar.Style = ProgressBarStyle.Marquee;
        _bar.MarqueeAnimationSpeed = 30;
        Begin();
    }

    public void SetPhase(string text)
    {
        _phase = text;
        Render();
    }

    /// <summary>Show that the sync is waiting (null = it goes on). The clock stops meanwhile.</summary>
    public void SetPaused(string? title, string explanation = "")
    {
        if (!_syncing || !Visible) return;
        _paused = title is null ? null : explanation;
        _title.Text = title is null ? "⇄  Syncing…" : "⏸  " + title;
        BackColor = title is null ? Normal : Color.FromArgb(255, 246, 219);
        Taskbar.SetBarPaused(_bar, title is not null);
        if (title is null) _clock.Start(); else _clock.Stop();
        Render();
    }

    private static readonly Color Normal = Color.FromArgb(243, 247, 254);

    public void StartSync(int files, long bytes)
    {
        _syncing = true;
        _done = _failed = 0;
        _total = files;
        _bytesDone = 0;
        _bytesTotal = bytes;
        _currentLabel = _phase = "";
        _title.Text = "⇄  Syncing…";
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Value = 0;
        Begin();
    }

    /// <summary>Whole files finished so far, and the one being worked on.</summary>
    public void ShowProgress(SyncProgress p, string currentLabel)
    {
        _done = p.Done;
        _total = p.Total;
        _failed = p.Failed;
        _bytesDone = p.BytesDone;
        _bytesTotal = p.BytesTotal;
        _currentLabel = currentLabel;
        Render();
    }

    /// <summary>Bytes moved so far of the current file (Google Drive reports this as it goes).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public long CurrentFileBytes { get; set; }

    private void Begin()
    {
        CurrentFileBytes = 0;
        _paused = null;
        BackColor = Normal;
        Taskbar.SetBarPaused(_bar, false);
        _clock.Restart();
        Visible = true;
        FitHeight();
        SendToBack();   // docked before the file list, so it sits on top of it instead of under it
        _tick.Start();
        Render();
    }

    public void Finish()
    {
        _tick.Stop();
        _clock.Stop();
        Visible = false;
    }

    internal static string Clock(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void Render()
    {
        var elapsed = _clock.Elapsed;
        if (!_syncing)
        {
            _detail.Text = $"⏱ {Clock(elapsed)} elapsed";
            _current.Text = _phase;
            return;
        }

        int left = Math.Max(0, _total - _done);
        _counts.Text = $"{_done} of {_total} files done   ·   {left} left" + (_failed > 0 ? $"   ·   ⚠ {_failed} failed" : "");
        _counts.ForeColor = _failed > 0 ? Color.FromArgb(176, 60, 0) : Color.Black;

        long bytes = Math.Min(_bytesTotal, _bytesDone + CurrentFileBytes);
        // Each file costs some time however small it is, so with many files the estimate
        // counts files as well as bytes (bytes alone said "6 hours" for an hour-long first sync).
        double byFiles = _total == 0 ? 1 : (double)_done / _total;
        double byBytes = _bytesTotal > 0 ? (double)bytes / _bytesTotal : byFiles;
        double fraction = _total > 10 ? (byFiles + byBytes) / 2 : byBytes;
        _bar.Value = Math.Clamp((int)(fraction * 1000), 0, 1000);

        if (_paused is not null)
        {
            _detail.Text = _paused;
            _current.Text = "Files already done stay done. Press Stop to leave the rest for later.";
            return;
        }

        var parts = new List<string>();
        if (_bytesTotal > 0) parts.Add($"{Fmt.Size(bytes)} of {Fmt.Size(_bytesTotal)}");
        parts.Add($"⏱ {Clock(elapsed)} elapsed");
        if (fraction >= 1) parts.Add("finishing up…");
        else if (elapsed.TotalSeconds >= 3 && fraction > 0.01)
        {
            var remaining = TimeSpan.FromSeconds(elapsed.TotalSeconds * (1 - fraction) / fraction);
            parts.Add(remaining.TotalSeconds < 5 ? "almost done" : $"about {Clock(remaining)} left");
        }
        else parts.Add("estimating time left…");
        if (_bytesTotal > 0 && elapsed.TotalSeconds >= 2 && bytes > 0)
            parts.Add($"{Fmt.Size((long)(bytes / elapsed.TotalSeconds))}/s");
        _detail.Text = string.Join("   ·   ", parts);
        _current.Text = _currentLabel.Length > 0 ? "Now: " + _currentLabel : _phase;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tick.Dispose();
        base.Dispose(disposing);
    }
}
