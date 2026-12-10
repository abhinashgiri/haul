using System.Diagnostics;

namespace Haul.Core;

/// <summary>
/// A token bucket that one or more downloads share, so their combined speed stays at a limit.
/// Each download keeps its own limiter for "speed limit per download" (shared by the video and audio
/// streams of one video), and the app adds one limiter shared by every running download for
/// "total speed limit". The rate can be changed while downloads run.
/// </summary>
public sealed class SpeedLimiter
{
    readonly Lock _lock = new();
    double _rate;
    double _tokens;
    long _lastRefill = Stopwatch.GetTimestamp();

    /// <param name="bytesPerSecond">0 or less means no limit.</param>
    public SpeedLimiter(long bytesPerSecond = 0) => _rate = Math.Max(0, bytesPerSecond);

    /// <summary>Bytes per second; 0 = no limit. Safe to change at any time.</summary>
    public long BytesPerSecond
    {
        get { lock (_lock) return (long)_rate; }
        set
        {
            lock (_lock)
            {
                _rate = Math.Max(0, value);
                _tokens = Math.Min(_tokens, _rate / 4);
                if (_rate == 0) _tokens = 0;
            }
        }
    }

    /// <summary>Records bytes that just arrived and returns how long to pause before reading more (zero within the limit).</summary>
    public TimeSpan Consume(long count)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(_lastRefill, now).TotalSeconds;
            _lastRefill = now;
            if (_rate <= 0) return TimeSpan.Zero;
            // Refill, allowing at most a quarter second of burst, then spend what just arrived.
            _tokens = Math.Min(_rate / 4, _tokens + elapsed * _rate) - count;
            return _tokens < 0 ? TimeSpan.FromSeconds(-_tokens / _rate) : TimeSpan.Zero;
        }
    }
}

/// <summary>
/// Caps how many connections Haul opens to one server at once, across all downloads
/// ("max connections per server"). Every download may always keep one connection, so a download
/// never stalls completely because others hold the server's connections.
/// </summary>
public sealed class ConnectionGate
{
    public static ConnectionGate Shared { get; } = new();

    readonly Lock _lock = new();
    readonly Dictionary<string, int> _open = new(StringComparer.OrdinalIgnoreCase);
    int _limit;

    public ConnectionGate(int maxPerHost = 0) => _limit = Math.Max(0, maxPerHost);

    /// <summary>Most connections to one host; 0 = no limit. Lowering it only stops new connections.</summary>
    public int MaxPerHost
    {
        get { lock (_lock) return _limit; }
        set { lock (_lock) _limit = Math.Max(0, value); }
    }

    public int InUse(string? host)
    {
        if (host is null) return 0;
        lock (_lock) return _open.GetValueOrDefault(host);
    }

    /// <summary>Takes one slot. With <paramref name="force"/> it is taken even over the limit (a download's first connection).</summary>
    internal bool Acquire(string? host, bool force)
    {
        if (host is null) return true;
        lock (_lock)
        {
            int count = _open.GetValueOrDefault(host);
            if (!force && _limit > 0 && count >= _limit) return false;
            _open[host] = count + 1;
            return true;
        }
    }

    internal void Release(string? host)
    {
        if (host is null) return;
        lock (_lock)
        {
            int count = _open.GetValueOrDefault(host) - 1;
            if (count > 0) _open[host] = count; else _open.Remove(host);
        }
    }
}
