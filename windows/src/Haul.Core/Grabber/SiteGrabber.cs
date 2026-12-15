using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Haul.Core.Grabber;

/// <summary>A file the grabber found.</summary>
public sealed record GrabbedFile
{
    public required Uri Url { get; init; }
    /// <summary>Name to save as (from the server when sizes were checked, else from the address).</summary>
    public required string FileName { get; init; }
    /// <summary>The page it was found on (sent as the referrer when it is downloaded).</summary>
    public required Uri FoundOn { get; init; }
    public LinkSource Source { get; init; }
    /// <summary>The link's text or the image's alt text, if any.</summary>
    public string? LinkText { get; init; }
    /// <summary>Bytes, when the server said.</summary>
    public long? Size { get; init; }
    public string? MimeType { get; init; }
    public string Extension => FileTypes.ExtensionOf(FileName);
}

public enum GrabberPhase { ReadingPages, CheckingSizes, Done }

/// <summary>Progress for the window: how far the grab is.</summary>
public sealed record GrabberProgress(GrabberPhase Phase, int PagesRead, int PagesWaiting, int FilesFound, string? Current);

public sealed record GrabberResult
{
    public IReadOnlyList<GrabbedFile> Files { get; init; } = [];
    public int PagesRead { get; init; }
    /// <summary>Pages not read because the site's robots.txt asks crawlers not to.</summary>
    public int BlockedByRobots { get; init; }
    /// <summary>Files left out by the size filter.</summary>
    public int FilteredBySize { get; init; }
    /// <summary>Plain-language notes: pages that failed, limits reached.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>The user stopped it; <see cref="Files"/> holds what was found so far.</summary>
    public bool Cancelled { get; init; }
}

/// <summary>
/// IDM's Grabber: reads a site's pages from a start page (to a chosen depth) and lists the files they link to or
/// show, filtered by type, address pattern and size. Polite: a few pages at a time, a pause between requests to
/// one server, robots.txt respected (optional), limits on pages and files. Cancelling returns what was found.
/// Nothing is downloaded here; the caller adds the chosen files to a queue.
/// </summary>
public sealed class SiteGrabber
{
    readonly GrabberOptions _o;
    readonly Func<HttpClient> _newClient;
    readonly ConcurrentBag<HttpClient> _clients = [];
    readonly List<HttpClient> _allClients = [];
    readonly ConcurrentDictionary<string, Lazy<Task<Robots>>> _robots = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTime> _nextRequest = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentQueue<string> _notes = new();
    readonly string _startSite;
    readonly string _startOrigin;
    readonly string _startFolder;
    int _pagesRead, _pagesWaiting, _filesFound, _blocked;

    /// <param name="newClient">Makes an HTTP client (tests); default: Haul's own (system proxy, one connection each).</param>
    public SiteGrabber(GrabberOptions options, Func<HttpClient>? newClient = null)
    {
        if (options.StartUrl.Scheme != Uri.UriSchemeHttp && options.StartUrl.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("The start page must be an http:// or https:// address.", nameof(options));
        _o = options with
        {
            Parallel = Math.Clamp(options.Parallel, 1, 8),
            Depth = Math.Clamp(options.Depth, 0, 50),
            MaxPages = Math.Max(1, options.MaxPages),
            MaxFiles = Math.Max(1, options.MaxFiles),
        };
        _newClient = newClient ?? (() => Http.CreateClient(_o.RequestTimeout));
        _startSite = Site(options.StartUrl);
        _startOrigin = Origin(options.StartUrl);
        string path = options.StartUrl.AbsolutePath;
        _startFolder = path[..(path.LastIndexOf('/') + 1)];
    }

    sealed record PageTask(Uri Url, Uri? Referrer, int Depth, bool External);

    /// <summary>What one page gave: more pages and files, in the order they appear.</summary>
    sealed class PageOutcome
    {
        public List<(Uri Url, bool External)> Pages { get; } = [];
        public List<GrabbedFile> Files { get; } = [];
    }

    public async Task<GrabberResult> RunAsync(IProgress<GrabberProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var files = new List<GrabbedFile>();
        var fileSeen = new HashSet<string>(StringComparer.Ordinal);
        var pageSeen = new HashSet<string>(StringComparer.Ordinal) { HtmlLinks.WithoutFragment(_o.StartUrl).AbsoluteUri };
        var frontier = new List<PageTask> { new(HtmlLinks.WithoutFragment(_o.StartUrl), _o.Referrer is { } r && Uri.TryCreate(r, UriKind.Absolute, out var ru) ? ru : null, 0, false) };
        bool cancelled = false;
        int sizeFiltered = 0;
        int pagesSkipped = 0;
        List<PageTask>? current = null;
        PageOutcome?[] outcomes = [];

        // Adds one level's results in page order, so the result doesn't depend on which page answered first.
        // True when the file limit is reached.
        bool Merge(List<PageTask> level, PageOutcome?[] results, List<PageTask>? next)
        {
            for (int i = 0; i < level.Count; i++)
            {
                if (results[i] is not { } outcome) continue;
                foreach (var f in outcome.Files)
                {
                    if (!fileSeen.Add(f.Url.AbsoluteUri)) continue;
                    files.Add(f);
                    _filesFound = files.Count;
                    // Without a size filter every file counts, so the file limit can stop the grab right here.
                    if (!_o.NeedsSizes && files.Count >= _o.MaxFiles) return true;
                }
                if (next is null) continue;
                foreach (var (url, external) in outcome.Pages)
                    if (pageSeen.Add(url.AbsoluteUri)) next.Add(new PageTask(url, level[i].Url, level[i].Depth + 1, external));
            }
            return false;
        }

        try
        {
            while (frontier.Count > 0)
            {
                int budget = _o.MaxPages - _pagesRead;
                if (budget <= 0) { pagesSkipped += frontier.Count; break; }
                var level = frontier.Take(budget).ToList();
                pagesSkipped += frontier.Count - level.Count;
                frontier = [];
                _pagesWaiting = level.Count;
                outcomes = new PageOutcome?[level.Count];
                current = level;
                await Parallel.ForEachAsync(Enumerable.Range(0, level.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = _o.Parallel, CancellationToken = cancellationToken },
                    async (index, ct) =>
                    {
                        var task = level[index];
                        progress?.Report(new GrabberProgress(GrabberPhase.ReadingPages, _pagesRead, _pagesWaiting, _filesFound, task.Url.AbsoluteUri));
                        outcomes[index] = await ReadPageAsync(task, isStart: task.Depth == 0 && !task.External, ct).ConfigureAwait(false);
                        Interlocked.Decrement(ref _pagesWaiting);
                        progress?.Report(new GrabberProgress(GrabberPhase.ReadingPages, _pagesRead, _pagesWaiting, _filesFound, null));
                    }).ConfigureAwait(false);
                bool full = Merge(level, outcomes, frontier);
                current = null;
                if (full)
                {
                    _notes.Enqueue($"Stopped at {_o.MaxFiles} files (the file limit).");
                    frontier.Clear();
                }
                // A size filter can drop files later; still don't let the list grow without end.
                if (_o.NeedsSizes && files.Count >= Math.Max(_o.MaxFiles * 4, 2000))
                {
                    _notes.Enqueue($"Stopped reading pages after finding {files.Count} files.");
                    frontier.Clear();
                }
            }

            if (_o.NeedsSizes && files.Count > 0)
            {
                var checkedFiles = await CheckSizesAsync(files, progress, cancellationToken).ConfigureAwait(false);
                var kept = new List<GrabbedFile>();
                foreach (var f in checkedFiles)
                {
                    if (f is null) continue;
                    if (f.Size is { } size && (size < (_o.MinSize ?? long.MinValue) || size > (_o.MaxSize ?? long.MaxValue))) { sizeFiltered++; continue; }
                    if (kept.Count >= _o.MaxFiles) { _notes.Enqueue($"Kept the first {_o.MaxFiles} files (the file limit)."); break; }
                    kept.Add(f);
                }
                files = kept;
            }
            else if (files.Count > _o.MaxFiles) files = files.Take(_o.MaxFiles).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            if (current is not null) Merge(current, outcomes, null);   // keep what the finished pages of this level found
            if (files.Count > _o.MaxFiles) files = files.Take(_o.MaxFiles).ToList();
        }
        finally
        {
            lock (_allClients) foreach (var c in _allClients) c.Dispose();
        }
        if (pagesSkipped > 0) _notes.Enqueue($"Stopped after {_o.MaxPages} pages (the page limit); {pagesSkipped} more page(s) were not read.");
        if (_blocked > 0) _notes.Enqueue($"{_blocked} page(s) were skipped because the site's robots.txt asks programs not to read them.");
        progress?.Report(new GrabberProgress(GrabberPhase.Done, _pagesRead, 0, files.Count, null));
        return new GrabberResult
        {
            Files = files,
            PagesRead = _pagesRead,
            BlockedByRobots = _blocked,
            FilteredBySize = sizeFiltered,
            Notes = _notes.Distinct().ToList(),
            Cancelled = cancelled,
        };
    }

    // MARK: Reading a page

    async Task<PageOutcome?> ReadPageAsync(PageTask task, bool isStart, CancellationToken ct)
    {
        var url = task.Url;
        // The start page is the user's own request (like opening it in a browser); robots.txt governs the rest.
        if (!isStart && _o.RespectRobots && !(await RobotsFor(url, ct).ConfigureAwait(false)).IsAllowed(url))
        {
            Interlocked.Increment(ref _blocked);
            return null;
        }
        Interlocked.Increment(ref _pagesRead);
        var client = Rent();
        try
        {
            await WaitTurnAsync(url, ct).ConfigureAwait(false);
            using var request = Http.Request(url, Headers(url, task.Referrer));
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.5");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_o.RequestTimeout);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is < 200 or >= 300)
            {
                _notes.Enqueue($"{Short(url)}: the server answered {status} {response.ReasonPhrase}.");
                return null;
            }
            Uri final = response.RequestMessage?.RequestUri is { } u ? HtmlLinks.WithoutFragment(u) : url;
            string? mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            var outcome = new PageOutcome();

            if (mime is not null && !IsHtml(mime))
            {
                // A "page" address that turned out to be a file (e.g. download.php?id=3).
                string name = Prober.DispositionFilename(response) is { Length: > 0 } dn ? dn : Prober.LastPathComponent(final);
                AddFileIfWanted(outcome, final, FileNames.Sanitize(name.Length > 0 ? name : final.Host), task.Referrer ?? final,
                    LinkSource.Anchor, null, response.Content.Headers.ContentLength, mime);
                return outcome;
            }

            byte[] body = await ReadLimitedAsync(response, timeout.Token).ConfigureAwait(false);
            if (mime is null && !LooksLikeHtml(body)) return outcome;
            string html = Decode(body, response.Content.Headers.ContentType?.CharSet);
            var page = HtmlLinks.Parse(html);
            CollectLinks(outcome, final, page, task);
            return outcome;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _notes.Enqueue($"{Short(url)}: {Http.NetworkError(e).Message}");
            return null;
        }
        finally
        {
            _clients.Add(client);
        }
    }

    void CollectLinks(PageOutcome outcome, Uri page, PageLinks links, PageTask task)
    {
        foreach (var link in links.Links)
        {
            if (HtmlLinks.Resolve(page, links.BaseHref, link.Url) is not { } url) continue;
            if (UrlPatterns.Any(_o.Exclude, url.AbsoluteUri)) continue;
            string ext = FileTypes.Extension(url);
            bool pageLike = (link.Source is LinkSource.Anchor or LinkSource.Frame) && !Http.IsFtp(url) && FileTypes.PageExtensions.Contains(ext);
            if (!pageLike)
            {
                if (link.Source == LinkSource.Stylesheet && !_o.Extensions.Contains("css")) continue;
                string name = Prober.LastPathComponent(url);
                AddFileIfWanted(outcome, url, FileNames.Sanitize(name.Length > 0 ? name : url.Host), page, link.Source, link.Text, null, null);
                continue;
            }
            // A page. Pages on an external page are not followed ("one level").
            if (task.External) continue;
            bool inScope = InScope(url);
            if (inScope)
            {
                if (task.Depth + 1 <= _o.Depth) outcome.Pages.Add((url, false));
            }
            else if (_o.ExternalPagesOneLevel && Site(url) != _startSite)
                outcome.Pages.Add((url, true));
        }
    }

    void AddFileIfWanted(PageOutcome outcome, Uri url, string name, Uri foundOn, LinkSource source, string? text, long? size, string? mime)
    {
        if (!_o.FilesFromOtherSites && Site(url) != _startSite) return;
        string ext = FileTypes.ExtensionOf(name);
        if (ext.Length == 0) ext = FileTypes.Extension(url);
        if (_o.Extensions.Count > 0 && !_o.Extensions.Contains(ext)) return;
        if (_o.Include.Count > 0 && !UrlPatterns.Any(_o.Include, url.AbsoluteUri)) return;
        if (UrlPatterns.Any(_o.Exclude, url.AbsoluteUri)) return;
        outcome.Files.Add(new GrabbedFile { Url = url, FileName = name, FoundOn = foundOn, Source = source, LinkText = text, Size = size, MimeType = mime });
    }

    bool InScope(Uri url)
    {
        if (Site(url) != _startSite) return false;
        return _o.Scope != GrabberScope.SameFolder || url.AbsolutePath.StartsWith(_startFolder, StringComparison.Ordinal);
    }

    /// <summary>"https://example.com:8443" — scheme, host and port, as browsers scope cookies by.</summary>
    public static string Origin(Uri url) => url.GetLeftPart(UriPartial.Authority).ToLowerInvariant();

    /// <summary>"www.example.com" and "example.com" are one site (for which pages to visit; not for cookies).</summary>
    static string Site(Uri url)
    {
        string host = url.Host.ToLowerInvariant().TrimEnd('.');
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    static bool IsHtml(string mime) => mime is "text/html" or "application/xhtml+xml";

    static bool LooksLikeHtml(byte[] body)
    {
        string head = Encoding.ASCII.GetString(body, 0, Math.Min(body.Length, 512)).TrimStart('﻿', ' ', '\r', '\n', '\t').ToLowerInvariant();
        return head.StartsWith("<!doctype html") || head.StartsWith("<html") || head.Contains("<a ") || head.Contains("<body");
    }

    async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (buffer.Length < _o.MaxPageBytes)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, _o.MaxPageBytes - buffer.Length)), ct).ConfigureAwait(false);
            if (read == 0) break;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Text from the header's charset, else a &lt;meta charset&gt; near the top, else UTF-8.</summary>
    internal static string Decode(byte[] body, string? charset)
    {
        charset ??= MetaCharset(body);
        Encoding encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            string name = charset.Trim().Trim('"', '\'');
            try { encoding = Encoding.GetEncoding(name); }
            catch (Exception)
            {
                // Without the code-pages provider only UTF-8/16/32, ASCII and Latin-1 exist; windows-1252 is close to Latin-1.
                if (name.StartsWith("windows-125", StringComparison.OrdinalIgnoreCase) || name.StartsWith("iso-8859", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("latin1", StringComparison.OrdinalIgnoreCase) || name.Equals("cp1252", StringComparison.OrdinalIgnoreCase))
                    encoding = Encoding.Latin1;
            }
        }
        return encoding.GetString(body);
    }

    static string? MetaCharset(byte[] body)
    {
        string head = Encoding.ASCII.GetString(body, 0, Math.Min(body.Length, 2048));
        var m = System.Text.RegularExpressions.Regex.Match(head, @"<meta[^>]+charset\s*=\s*[""']?([A-Za-z0-9_\-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    // MARK: Sizes

    async Task<GrabbedFile?[]> CheckSizesAsync(List<GrabbedFile> files, IProgress<GrabberProgress>? progress, CancellationToken ct)
    {
        var result = new GrabbedFile?[files.Count];
        int done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count),
            new ParallelOptions { MaxDegreeOfParallelism = _o.Parallel, CancellationToken = ct },
            async (i, token) =>
            {
                var f = files[i];
                if (f.Size is not null && !_o.LookUpSizes) { result[i] = f; }
                else result[i] = await CheckSizeAsync(f, token).ConfigureAwait(false);
                int n = Interlocked.Increment(ref done);
                progress?.Report(new GrabberProgress(GrabberPhase.CheckingSizes, _pagesRead, files.Count - n, files.Count, f.Url.AbsoluteUri));
            }).ConfigureAwait(false);
        int missing = result.Count(r => r is null);
        if (missing > 0) _notes.Enqueue($"{missing} file(s) were left out because the server says they don't exist.");
        return result;
    }

    /// <summary>HEAD, then a 1-byte ranged GET if HEAD doesn't tell. Null when the file is gone (404/410).</summary>
    async Task<GrabbedFile?> CheckSizeAsync(GrabbedFile file, CancellationToken ct)
    {
        if (Http.IsFtp(file.Url)) return file;   // the grabber only speaks HTTP; the size shows once it downloads
        if (_o.RespectRobots && !(await RobotsFor(file.Url, ct).ConfigureAwait(false)).IsAllowed(file.Url)) return file;
        var client = Rent();
        try
        {
            foreach (bool head in new[] { true, false })
            {
                await WaitTurnAsync(file.Url, ct).ConfigureAwait(false);
                using var request = Http.Request(file.Url, Headers(file.Url, file.FoundOn));
                if (head) request.Method = HttpMethod.Head;
                else request.Headers.Range = new RangeHeaderValue(0, 0);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_o.RequestTimeout);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (!head && status is 404 or 410) return null;
                long? size = status switch
                {
                    206 => Http.ParseContentRangeTotal(Http.ContentRange(response)),
                    >= 200 and < 300 => response.Content.Headers.ContentLength,
                    _ => null,
                };
                if (status is < 200 or >= 300 || size is null)
                {
                    if (head) continue;
                    return file;
                }
                string name = Prober.DispositionFilename(response) is { Length: > 0 } dn ? FileNames.Sanitize(dn) : file.FileName;
                return file with { Size = size, FileName = name, MimeType = response.Content.Headers.ContentType?.MediaType ?? file.MimeType };
            }
            return file;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return file;   // size unknown: keep it, the user decides
        }
        finally
        {
            _clients.Add(client);
        }
    }

    // MARK: Politeness

    Task<Robots> RobotsFor(Uri url, CancellationToken ct)
    {
        string key = url.GetLeftPart(UriPartial.Authority);
        return _robots.GetOrAdd(key, k => new Lazy<Task<Robots>>(() => LoadRobotsAsync(new Uri(k + "/robots.txt"), ct))).Value;
    }

    async Task<Robots> LoadRobotsAsync(Uri url, CancellationToken ct)
    {
        var client = Rent();
        try
        {
            await WaitTurnAsync(url, ct).ConfigureAwait(false);
            using var request = Http.Request(url, Headers(url, null));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_o.RequestTimeout);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return Robots.AllowAll;   // no robots.txt: everything is allowed
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[512 * 1024];
            int total = 0, read;
            while (total < buffer.Length && (read = await reader.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false)) > 0) total += read;
            var robots = Robots.Parse(new string(buffer, 0, total), Http.DefaultUserAgent);
            return robots;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Robots.AllowAll;
        }
        finally
        {
            _clients.Add(client);
        }
    }

    /// <summary>Spaces the starts of requests to one server by the per-host delay (or the site's Crawl-delay, up to 10 s).</summary>
    async Task WaitTurnAsync(Uri url, CancellationToken ct)
    {
        string host = url.Host;
        var delay = _o.PerHostDelay;
        if (_o.RespectRobots && !url.AbsolutePath.Equals("/robots.txt", StringComparison.Ordinal) &&
            _robots.TryGetValue(url.GetLeftPart(UriPartial.Authority), out var lazy) && lazy.IsValueCreated &&
            lazy.Value.IsCompletedSuccessfully && lazy.Value.Result.CrawlDelay is { } crawl)
            delay = TimeSpan.FromSeconds(Math.Min(10, Math.Max(delay.TotalSeconds, crawl)));
        TimeSpan wait;
        lock (_nextRequest)
        {
            var now = DateTime.UtcNow;
            var start = _nextRequest.TryGetValue(host, out var next) && next > now ? next : now;
            _nextRequest[host] = start + delay;
            wait = start - now;
        }
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    Dictionary<string, string> Headers(Uri url, Uri? referrer)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(_o.UserAgent)) h["User-Agent"] = _o.UserAgent;
        if (referrer is not null) h["Referer"] = referrer.AbsoluteUri;
        // Cookies belong to the start page's origin only (same scheme, host and port): never to other servers,
        // and never from an https page to plain http on the same host.
        if (!string.IsNullOrEmpty(_o.Cookies) && Origin(url) == _startOrigin) h["Cookie"] = _o.Cookies;
        return h;
    }

    HttpClient Rent()
    {
        if (_clients.TryTake(out var c)) return c;
        c = _newClient();
        lock (_allClients) _allClients.Add(c);
        return c;
    }

    static string Short(Uri url)
    {
        string s = url.AbsoluteUri;
        return s.Length <= 90 ? s : s[..87] + "…";
    }
}
