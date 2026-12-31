using System.Globalization;
using System.Text.RegularExpressions;

namespace Haul.Core;

/// <summary>
/// Video lookups, shared: the Add dialog's result is used by the download it starts, and two requests for the same page
/// wait for one yt-dlp. Results stay in memory for a short time only and are never written anywhere: they hold signed
/// links that work without a login. Don't log them.
/// </summary>
public sealed partial class MediaLookups
{
    public static MediaLookups Shared { get; } = new();

    /// <summary>Enough to pick a quality and folder; a site's links live longer, and refused ones are looked up again.</summary>
    public static TimeSpan DefaultLifetime => TimeSpan.FromMinutes(10);   // not a field: Shared is made first and would see 0
    const int MaxKept = 16;

    readonly Func<Uri, string?, CancellationToken, Task<MediaInfo>> _fetch;
    readonly Func<Uri, string?, string> _key;
    readonly TimeProvider _time;
    readonly TimeSpan _lifetime;
    readonly object _lock = new();
    readonly Dictionary<string, Entry> _entries = [];
    ITimer? _timer;

    sealed class Entry
    {
        public required CancellationTokenSource Stop { get; init; }
        public Task<MediaInfo> Task = null!;
        public int Waiting;
        /// <summary>Set when finished.</summary>
        public DateTimeOffset? Expires;
    }

    public MediaLookups(Func<Uri, string?, CancellationToken, Task<MediaInfo>>? fetch = null, Func<Uri, string?, string>? key = null,
        TimeProvider? time = null, TimeSpan? lifetime = null)
    {
        _fetch = fetch ?? ((url, cookies, token) => MediaDownload.FetchInfoAsync(url, cookies, token));
        _key = key ?? DefaultKey;
        _time = time ?? TimeProvider.System;
        _lifetime = lifetime ?? DefaultLifetime;
    }

    /// <summary>The whole yt-dlp command: page, proxy, user agent, browser cookies, helpers. Anything else is another lookup.</summary>
    static string DefaultKey(Uri url, string? cookiesFromBrowser) =>
        string.Join('\n', [Tools.Find("yt-dlp") ?? "", .. MediaDownload.LookupArguments(url, cookiesFromBrowser)]);

    /// <summary>
    /// What is on a page: remembered, or from the lookup already running for it, or a new one. Cancelling gives up waiting
    /// at once; the lookup itself (and every program it started) stops when nobody waits for it any more.
    /// </summary>
    public async Task<MediaInfo> GetAsync(Uri url, string? cookiesFromBrowser = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Off the caller's thread: starting a program can take a while when an antivirus looks at it first.
        string key = await Task.Run(() => _key(url, cookiesFromBrowser), cancellationToken).ConfigureAwait(false);
        Entry entry;
        lock (_lock)
        {
            Purge();
            if (_entries.TryGetValue(key, out var known)) entry = known;
            else
            {
                _entries[key] = entry = new Entry { Stop = new CancellationTokenSource() };
                entry.Task = Task.Run(() => RunAsync(entry, key, url, cookiesFromBrowser));
            }
            entry.Waiting++;
        }
        try { return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            lock (_lock)
            {
                if (--entry.Waiting == 0 && !entry.Task.IsCompleted && entry.Expires is null)
                {
                    Remove(entry);
                    entry.Stop.Cancel();
                }
            }
        }
    }

    /// <summary>The links of <paramref name="refused"/> no longer work: a new lookup, unless someone else already got a newer result.</summary>
    public Task<MediaInfo> RefreshAsync(Uri url, MediaInfo refused, string? cookiesFromBrowser = null, CancellationToken cancellationToken = default)
    {
        Forget(refused);
        return GetAsync(url, cookiesFromBrowser, cancellationToken);
    }

    /// <summary>Drops this result (a download with it failed).</summary>
    public void Forget(MediaInfo info)
    {
        lock (_lock)
            foreach (var entry in _entries.Values.Where(e => e.Expires is not null && e.Task.IsCompletedSuccessfully && ReferenceEquals(e.Task.Result, info)).ToList()) Remove(entry);
    }

    async Task<MediaInfo> RunAsync(Entry entry, string key, Uri url, string? cookiesFromBrowser)
    {
        try
        {
            var info = await _fetch(url, cookiesFromBrowser, entry.Stop.Token).ConfigureAwait(false);
            // The download is saved under the page's own address (youtu.be/x → youtube.com/watch?v=x).
            string? other = Uri.TryCreate(info.WebpageUrl, UriKind.Absolute, out var page) && Http.IsHttp(page) ? _key(page, cookiesFromBrowser) : null;
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                entry.Expires = Earliest(now + _lifetime, LinksExpire(info) - TimeSpan.FromMinutes(1));
                if (_entries.TryGetValue(key, out var mine) && ReferenceEquals(mine, entry) && other is not null) _entries.TryAdd(other, entry);
                while (_entries.Values.Distinct().Count(e => e.Expires is not null) > MaxKept)
                    Remove(_entries.Values.Where(e => e.Expires is not null).MinBy(e => e.Expires)!);
                // Also gone from memory when nobody asks again.
                _timer ??= _time.CreateTimer(_ => { lock (_lock) Purge(); }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _timer.Change(_lifetime + TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            }
            return info;
        }
        catch
        {
            lock (_lock) Remove(entry);
            throw;
        }
    }

    void Purge()
    {
        var now = _time.GetUtcNow();
        foreach (var entry in _entries.Values.Where(e => e.Expires <= now).ToList()) Remove(entry);
    }

    void Remove(Entry entry)
    {
        foreach (string key in _entries.Where(e => ReferenceEquals(e.Value, entry)).Select(e => e.Key).ToList()) _entries.Remove(key);
    }

    static DateTimeOffset Earliest(DateTimeOffset a, DateTimeOffset? b) => b < a ? b.Value : a;

    /// <summary>When the first link stops working, where the link says so (YouTube: "expire=1798720000" or "/expire/1798720000/").</summary>
    internal static DateTimeOffset? LinksExpire(MediaInfo info)
    {
        DateTimeOffset? first = null;
        foreach (var format in info.AllFormats)
            if (format.Url is { } url && Expiry().Match(url) is { Success: true } m && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long unix)
                && DateTimeOffset.FromUnixTimeSeconds(unix) is var at && (first is null || at < first)) first = at;
        return first;
    }

    [GeneratedRegex(@"[?&/]expires?[=/](\d{10})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex Expiry();
}
