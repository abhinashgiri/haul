using System.Globalization;

namespace Haul.Core.App;

/// <summary>What a synchronization check decided.</summary>
public enum SyncVerdict
{
    /// <summary>Same version as the downloaded one.</summary>
    Unchanged,
    /// <summary>A newer version (or the local file is missing): download it again.</summary>
    Changed,
    /// <summary>The server gives nothing to compare (no ETag, no Last-Modified, no size).</summary>
    Unknown,
    /// <summary>The server couldn't be asked (offline, HTTP error, a web page instead of the file…).</summary>
    Failed,
}

/// <summary>
/// The synchronization queue (IDM's "periodic synchronization"). Every file marked "Keep this file up to date" is
/// checked on its schedule with one cheap request (the same first-byte probe the Add dialog uses): its ETag, else its
/// Last-Modified date, else its size is compared with what was downloaded. When it changed, the store queues the new
/// version, which downloads like any other and replaces the file in one step when complete (optionally keeping the
/// previous one). Servers that send none of the three can't be checked this way; comparing whole files is not done
/// (it would mean downloading everything on every check).
///
/// When: an item's own interval (minutes), else Settings › Synchronization: an interval, or the start times of its
/// schedule. Missed times (PC off or asleep) are caught up at the next tick, once.
/// </summary>
public sealed class SyncManager : IDisposable
{
    readonly DownloadStore _store;
    readonly SettingsStore _settings;
    readonly TimeProvider _time;
    readonly Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<RemoteInfo>> _probe;
    readonly object _lock = new();
    readonly HashSet<Guid> _busy = [];
    readonly CancellationTokenSource _stop = new();
    ITimer? _timer;
    int _ticking;

    /// <summary>A check finished (the item as it is after the check). Raised on a background thread.</summary>
    public event EventHandler<DownloadItem>? Checked;

    public SyncManager(DownloadStore store, SettingsStore settings,
        Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<RemoteInfo>>? probe = null, TimeProvider? time = null)
    {
        _store = store;
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _probe = probe ?? ((url, headers, ct) =>
        {
            // The download's own login travels as a credential, not in the link.
            var clean = LinkCredentials.Strip(url, out var login);
            return Prober.ProbeAsync(clean, headers, null, login, ct);
        });
    }

    /// <summary>Checks due items every <paramref name="interval"/> (default 30 seconds).</summary>
    public void Start(TimeSpan? interval = null)
    {
        var every = interval ?? TimeSpan.FromSeconds(30);
        lock (_lock) _timer ??= _time.CreateTimer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(5), every);
    }

    /// <summary>Items that can be checked now: kept up to date, finished, not already updating.</summary>
    public static bool IsEligible(DownloadItem item) =>
        item.KeepsInSync && item.Kind == DownloadKind.File && item.State == DownloadState.Done && item.Replace is null;

    /// <summary>Checks every eligible item whose time has come (nothing when Settings › Synchronization is off).</summary>
    public async Task TickAsync()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;   // the previous tick is still checking
        try
        {
            var settings = _settings.Current.Sync;
            if (!settings.Enabled) return;
            var now = _time.GetLocalNow();
            foreach (var item in _store.Items.Where(i => IsEligible(i) && IsDue(i, settings, now)))
            {
                if (_stop.IsCancellationRequested) return;
                await CheckAsync(item).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* a check must never take the timer down */ }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    /// <summary>"Check for a new version now" for one item (works even when it isn't due, or sync is switched off).</summary>
    public async Task<SyncVerdict?> CheckNowAsync(Guid id) =>
        _store.Get(id) is { } item && IsEligible(item) ? await CheckAsync(item).ConfigureAwait(false) : null;

    /// <summary>Checks every item kept up to date now.</summary>
    public async Task CheckAllNowAsync()
    {
        foreach (var item in _store.Items.Where(IsEligible)) await CheckAsync(item).ConfigureAwait(false);
    }

    async Task<SyncVerdict?> CheckAsync(DownloadItem item)
    {
        lock (_lock) if (!_busy.Add(item.Id)) return null;
        try
        {
            SyncVerdict verdict;
            string result;
            RemoteInfo? remote = null;
            try
            {
                var url = new Uri(_store.LinkForRunning(item));   // with the download's saved password, if any
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                remote = await _probe(url, item.RequestHeaders(), timeout.Token).ConfigureAwait(false);
                (verdict, result) = Compare(item, remote, File.Exists(item.TargetPath));
            }
            catch (Exception) when (_stop.IsCancellationRequested) { return null; }
            catch (Exception e)
            {
                (verdict, result) = (SyncVerdict.Failed, "Check failed: " + (e is OperationCanceledException ? "the server didn't answer." : e.Message));
            }
            if (!_store.ApplySyncCheck(item.Id, verdict, result, remote, _time.GetLocalNow())) return null;
            if (_store.Get(item.Id) is { } after) Checked?.Invoke(this, after);
            return verdict;
        }
        finally
        {
            lock (_lock) _busy.Remove(item.Id);
        }
    }

    /// <summary>Is the server's file a different version from the one downloaded?</summary>
    public static (SyncVerdict Verdict, string Result) Compare(DownloadItem item, RemoteInfo remote, bool fileExists = true)
    {
        if (string.Equals(remote.MimeType, "text/html", StringComparison.OrdinalIgnoreCase) &&
            !(Path.GetExtension(item.FileName ?? "") is ".html" or ".htm"))
            return (SyncVerdict.Failed, "Check failed: the server sent a web page instead of the file (the link may have expired or need a login).");
        if (!fileExists) return (SyncVerdict.Changed, "The file is no longer on this PC; downloading it again");

        if (item.ETag is { } mine && remote.ETag is { } theirs)
            return Tag(mine) == Tag(theirs) ? (SyncVerdict.Unchanged, "Up to date") : (SyncVerdict.Changed, "Changed on the server");
        if (item.LastModified is { } myDate && remote.LastModified is { } theirDate)
        {
            bool same = TryDate(myDate, out var a) && TryDate(theirDate, out var b) ? a == b : string.Equals(myDate.Trim(), theirDate.Trim(), StringComparison.Ordinal);
            return same ? (SyncVerdict.Unchanged, "Up to date") : (SyncVerdict.Changed, "Changed on the server");
        }
        if (item.Size is { } mySize && remote.Size is { } theirSize && mySize != theirSize)
            return (SyncVerdict.Changed, "Changed on the server (different size)");
        if (item.ETag is null && item.LastModified is null && (remote.ETag is not null || remote.LastModified is not null))
            return (SyncVerdict.Unchanged, "Up to date (remembering the server's version from now on)");
        if (item.Size is not null && remote.Size is not null)
            return (SyncVerdict.Unchanged, "Same size. This server doesn't say when the file changes, so only size changes are noticed.");
        return (SyncVerdict.Unknown, "Can't tell: this server sends no date, tag or size for the file.");
    }

    static string Tag(string etag)
    {
        string t = etag.Trim();
        return t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t;
    }

    static bool TryDate(string text, out DateTimeOffset date) =>
        DateTimeOffset.TryParseExact(text.Trim(), "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date) ||
        DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date);

    // MARK: When

    /// <summary>True when the item should be checked at <paramref name="now"/>.</summary>
    public static bool IsDue(DownloadItem item, SyncSettings settings, DateTimeOffset now)
    {
        var since = item.Sync?.LastChecked ?? item.Finished ?? item.Added;
        if (item.Sync?.IntervalMinutes is int own and > 0) return now - since >= TimeSpan.FromMinutes(own);
        if (settings.UseSchedule) return LastOccurrence(settings.Schedule, now) is { } last && last > since;
        return now - since >= TimeSpan.FromMinutes(Math.Max(1, settings.IntervalMinutes));
    }

    /// <summary>When the item will be checked next (for the list and Properties), or null when it isn't kept up to date.</summary>
    public static DateTimeOffset? NextCheck(DownloadItem item, SyncSettings settings, DateTimeOffset now)
    {
        if (!item.KeepsInSync || !settings.Enabled) return null;
        var since = item.Sync?.LastChecked ?? item.Finished ?? item.Added;
        if (item.Sync?.IntervalMinutes is int own and > 0) return since + TimeSpan.FromMinutes(own);
        if (!settings.UseSchedule) return since + TimeSpan.FromMinutes(Math.Max(1, settings.IntervalMinutes));
        if (LastOccurrence(settings.Schedule, now) is { } last && last > since) return now;   // missed: at the next tick
        for (int d = 0; d <= 7; d++)
        {
            var day = now.Date.AddDays(d);
            var at = new DateTimeOffset(day.Add(settings.Schedule.StartTime.ToTimeSpan()), now.Offset);
            if (at > now && settings.Schedule.AppliesTo(day.DayOfWeek)) return at;
        }
        return null;
    }

    /// <summary>The latest scheduled time at or before <paramref name="now"/> (within a week).</summary>
    static DateTimeOffset? LastOccurrence(QueueSchedule schedule, DateTimeOffset now)
    {
        for (int d = 0; d <= 7; d++)
        {
            var day = now.Date.AddDays(-d);
            var at = new DateTimeOffset(day.Add(schedule.StartTime.ToTimeSpan()), now.Offset);
            if (at <= now && schedule.AppliesTo(day.DayOfWeek)) return at;
        }
        return null;
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
