namespace Haul.Core;

/// <summary>
/// The adaptive connection count's decisions (AGENTS.md §5), without clocks, sockets or threads so they can be tested
/// with simulated time and byte counts. Times are seconds on any monotonic clock. Not thread-safe: the engine calls
/// it with its lock held.
/// <para>
/// Doubles the connection count while each doubling makes the download at least 15% faster; goes back to the previous
/// count when it doesn't and holds there (10 s, doubling up to 120 s) before trying again. A level is measured only
/// once all its connections receive data (or 3 s after it was set), for at least 1 s. A doubling that looks useless is
/// measured once more before going back, so one stalled second (a busy machine, a GC pause, a server hiccup) can't
/// pin the download at a low count; a server that really doesn't give more fails both windows.
/// </para>
/// <para>
/// When the server refuses a connection the ceiling drops below that count. After a hold one single connection more is
/// tried: a refusal may have been a bad moment rather than a limit. Two such tries refused = it is a limit, and the
/// ceiling stays for the rest of the download.
/// </para>
/// </summary>
internal sealed class ConnectionRamp
{
    public const double Gain = 1.15;
    public const double SettleSeconds = 0.25;
    public const double MaxWaitForFirstBytes = 3.0;
    public const double MeasureSeconds = 1.0;
    public const double FirstHoldSeconds = 10, MaxHoldSeconds = 120;
    /// <summary>Tries above a lowered ceiling that may be refused before it is final.</summary>
    public const int MaxFailedTries = 2;
    /// <summary>Refusals this close together are one event; this long after a try that worked, a new one.</summary>
    public const double SameRefusalSeconds = 2, NewRefusalSeconds = 60;

    /// <summary>Connections wanted right now (the engine may have fewer when a per-server cap is full).</summary>
    public int Level { get; private set; } = 1;
    /// <summary>Ceiling, lowered when the server pushes back.</summary>
    public int MaxLevel { get; set; } = 1;
    /// <summary>The count that worked best so far (remembered per site).</summary>
    public int Learned { get; private set; } = 1;

    double _levelSetAt, _readyAt;
    (double Time, long Bytes)? _window;
    (int Level, double Speed)? _baseline;
    double? _firstLowSpeed;
    double? _holdUntil;
    double _holdSeconds = FirstHoldSeconds;
    bool _limited;

    /// <summary>The server refused a connection before.</summary>
    public bool WasPushedBack => _pushedBackAt is not null;

    // After the server pushed back
    int? _fullMaxLevel;       // the ceiling before it was lowered
    int? _tryingAbove;        // the lowered ceiling, while one connection more is tried
    int _failedTries;
    double? _tryWorkedAt;
    double? _pushedBackAt;

    /// <summary>The engine now runs <paramref name="level"/> connections (after clamping to caps); measure afresh.</summary>
    public void LevelSet(double now, int level)
    {
        Level = Math.Max(1, level);
        _levelSetAt = now;
        _readyAt = now + SettleSeconds;
        _window = null;
        _firstLowSpeed = null;
    }

    /// <summary>A speed limit held the download back, or the server asked to wait: the connection count isn't what limits it.</summary>
    public void Limited() => _limited = true;

    /// <summary>
    /// The server refused a connection while <paramref name="workers"/> were open: stay below that, at least for a while
    /// (and for <paramref name="retryAfter"/> seconds if the server said so).
    /// </summary>
    public void ServerPushedBack(double now, int workers, double retryAfter = 0)
    {
        if (_tryingAbove is not null) _failedTries++;
        else if (_tryWorkedAt is { } worked) _failedTries = now - worked < NewRefusalSeconds ? _failedTries + 1 : 0;
        _tryingAbove = null;
        _tryWorkedAt = null;
        _fullMaxLevel ??= MaxLevel;
        MaxLevel = Math.Max(1, workers - 1);
        Learned = Math.Min(Learned, MaxLevel);
        Level = Math.Min(Level, MaxLevel);
        _baseline = null;
        _firstLowSpeed = null;
        // Several connections refused together are one event: hold once.
        if (_pushedBackAt is not { } last || now - last >= SameRefusalSeconds) Hold(now);
        _pushedBackAt = now;
        _holdUntil = Math.Max(_holdUntil ?? now, now + retryAfter);
        _window = null;
    }

    /// <summary>
    /// Called a few times a second with the total bytes received so far and whether every open connection has
    /// received data since the level was set. Returns the new level when it should change, else null.
    /// </summary>
    public int? Evaluate(double now, long received, bool allFlowing)
    {
        if (_limited)
        {
            _limited = false;
            _window = null;
            _firstLowSpeed = null;
            return null;
        }
        if (_holdUntil is { } hold && now < hold) return null;
        if (now < _readyAt) return null;
        if (_window is not { } start)
        {
            // New connections need a TCP (+TLS, + FTP login) round trip or more before data flows; measuring before
            // that makes a doubling look useless (seen on slow CI and high-latency links).
            if (!allFlowing && now - _levelSetAt < MaxWaitForFirstBytes) return null;
            _window = (now, received);
            return null;
        }
        double seconds = now - start.Time;
        if (seconds < MeasureSeconds) return null;
        double speed = (received - start.Bytes) / seconds;
        _window = null;

        if (_tryingAbove is { } below && Level > below)
        {
            // The server took one more: what it refused before was not a limit.
            _tryingAbove = null;
            _tryWorkedAt = now;
            MaxLevel = Math.Max(MaxLevel, _fullMaxLevel ?? MaxLevel);
            // One more among several gives less than 15% even when it helps, so judge the speed at the next step.
            if (_baseline is { } before && Level < before.Level * 2)
            {
                if (Level < MaxLevel) return Math.Min(MaxLevel, Level * 2);
                Learned = Level;
                _baseline = (Level, speed);
                _holdUntil = null;
                return null;
            }
        }

        if (_baseline is { } b && Level > b.Level && speed < b.Speed * Gain)
        {
            if (_firstLowSpeed is null)
            {
                // Measure once more right away before deciding.
                _firstLowSpeed = speed;
                _window = (now, received);
                return null;
            }
            speed = Math.Max(speed, _firstLowSpeed.Value);
            _firstLowSpeed = null;
            if (speed < b.Speed * Gain)
            {
                // More connections did not help (or made it worse): go back and wait before retrying.
                Learned = b.Level;
                _baseline = null;
                Hold(now);
                return b.Level;
            }
        }
        _firstLowSpeed = null;
        _holdUntil = null;
        _baseline = (Level, speed);
        Learned = Level;
        if (Level < MaxLevel) return Level * 2;
        if (_fullMaxLevel is { } full && MaxLevel < full && _failedTries < MaxFailedTries)
        {
            _tryingAbove = Level;
            MaxLevel = Level + 1;
            return MaxLevel;
        }
        return null;
    }

    void Hold(double now)
    {
        _holdUntil = now + _holdSeconds;
        _holdSeconds = Math.Min(MaxHoldSeconds, _holdSeconds * 2);
    }
}
