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
/// </summary>
internal sealed class ConnectionRamp
{
    public const double Gain = 1.15;
    public const double SettleSeconds = 0.25;
    public const double MaxWaitForFirstBytes = 3.0;
    public const double MeasureSeconds = 1.0;
    public const double FirstHoldSeconds = 10, MaxHoldSeconds = 120;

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

    /// <summary>The engine now runs <paramref name="level"/> connections (after clamping to caps); measure afresh.</summary>
    public void LevelSet(double now, int level)
    {
        Level = Math.Max(1, level);
        _levelSetAt = now;
        _readyAt = now + SettleSeconds;
        _window = null;
        _firstLowSpeed = null;
    }

    /// <summary>A speed limit held the download back: the connection count isn't what limits it.</summary>
    public void Limited() => _limited = true;

    /// <summary>The server refused a connection while <paramref name="workers"/> were open: never go that high again.</summary>
    public void ServerPushedBack(double now, int workers)
    {
        MaxLevel = Math.Max(1, workers - 1);
        Learned = Math.Min(Learned, MaxLevel);
        Level = Math.Min(Level, MaxLevel);
        _baseline = null;
        _firstLowSpeed = null;
        Hold(now);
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
        return Level < MaxLevel ? Level * 2 : null;
    }

    void Hold(double now)
    {
        _holdUntil = now + _holdSeconds;
        _holdSeconds = Math.Min(MaxHoldSeconds, _holdSeconds * 2);
    }
}
