namespace Haul.Core.App;

/// <summary>
/// Starts and stops queues at their scheduled times (Settings › Schedule, per queue): start time, optional stop
/// time, days of the week. Checks every 20 seconds (or whenever <see cref="Tick"/> is called). A time is acted on
/// once, and only if Haul notices it within <see cref="Grace"/> (a PC that slept through the start time doesn't
/// start downloading hours later when it wakes).
/// </summary>
public sealed class QueueScheduler : IDisposable
{
    readonly DownloadStore _store;
    readonly SettingsStore _settings;
    readonly TimeProvider _time;
    readonly object _lock = new();
    DateTimeOffset _last;
    ITimer? _timer;

    public TimeSpan Grace { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>A queue was started or stopped by its schedule (for a tray notification).</summary>
    public event EventHandler<(string QueueId, bool Started)>? Fired;

    public QueueScheduler(DownloadStore store, SettingsStore settings, TimeProvider? time = null)
    {
        _store = store;
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _last = _time.GetLocalNow();
    }

    public void Start(TimeSpan? interval = null)
    {
        var every = interval ?? TimeSpan.FromSeconds(20);
        lock (_lock) _timer ??= _time.CreateTimer(_ => Tick(), null, every, every);
    }

    /// <summary>Acts on every start/stop time between the previous check and now.</summary>
    public void Tick()
    {
        var events = new List<(DateTimeOffset At, string Queue, bool Start)>();
        DateTimeOffset now;
        lock (_lock)
        {
            now = _time.GetLocalNow();
            if (now <= _last) { _last = now; return; }
            foreach (var q in _settings.Current.Queues)
            {
                var s = q.Schedule;
                if (!s.Enabled) continue;
                foreach (var at in Occurrences(s.StartTime, s, _last, now)) events.Add((at, q.Id, true));
                if (s.StopTime is { } stop)
                    foreach (var at in Occurrences(stop, s, _last, now, dayOffset: stop <= s.StartTime ? 1 : 0)) events.Add((at, q.Id, false));
            }
            _last = now;
        }
        foreach (var (at, queue, start) in events.OrderBy(e => e.At))
        {
            if (now - at > Grace) continue;
            if (start) _store.StartQueue(queue); else _store.StopQueue(queue);
            Fired?.Invoke(this, (queue, start));
        }
    }

    /// <summary>
    /// Times of day falling in (after, upTo] on allowed days. <paramref name="dayOffset"/> 1 = the time belongs to the day
    /// before: "Fridays 23:00 to 07:00" stops on Saturday morning.
    /// </summary>
    static IEnumerable<DateTimeOffset> Occurrences(TimeOnly time, QueueSchedule s, DateTimeOffset after, DateTimeOffset upTo, int dayOffset = 0)
    {
        for (var day = after.Date; day <= upTo.Date; day = day.AddDays(1))
        {
            var at = new DateTimeOffset(day.Add(time.ToTimeSpan()), upTo.Offset);
            if (at > after && at <= upTo && s.AppliesTo(day.AddDays(-dayOffset).DayOfWeek)) yield return at;
        }
    }

    /// <summary>When the queue next starts by schedule (for "Starts at 02:00 tomorrow" in the UI), or null.</summary>
    public static DateTimeOffset? NextStart(QueueSchedule s, DateTimeOffset now)
    {
        if (!s.Enabled) return null;
        for (int d = 0; d <= 7; d++)
        {
            var day = now.Date.AddDays(d);
            var at = new DateTimeOffset(day.Add(s.StartTime.ToTimeSpan()), now.Offset);
            if (at > now && s.AppliesTo(day.DayOfWeek)) return at;
        }
        return null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
