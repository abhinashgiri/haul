using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Haul.Core;

/// <summary>
/// Downloads a video (or its audio) from YouTube and the other sites yt-dlp supports. Mirrors MediaDownload.swift.
///
/// yt-dlp works out the real stream addresses. When those are plain files (YouTube's are), Haul's own
/// multi-connection engine downloads the video and audio streams at the same time, and ffmpeg joins them
/// without re-encoding. Streamed formats (HLS) are handed to yt-dlp itself.
/// </summary>
public sealed partial class MediaDownload
{
    public enum Phase { Downloading, Merging, Converting }

    public sealed record Progress(Phase Phase, long Received, long? Total, double BytesPerSecond, int Connections)
    {
        public double? Fraction => Total is > 0 ? Math.Min(1, (double)Received / Total.Value) : null;
        public TimeSpan? Eta => Total is { } t && BytesPerSecond > 1 ? TimeSpan.FromSeconds(Math.Max(0, t - Received) / BytesPerSecond) : null;
    }

    public MediaInfo Info { get; private set; }
    public QualityOption Option { get; private set; }
    public string Directory { get; }
    public int Connections { get; }
    /// <summary>Connection count to start each stream at (learned from earlier downloads from the same site).</summary>
    public int? StartConnections { get; set; }
    /// <summary>false = open all connections at once instead of ramping up.</summary>
    public bool Adaptive { get; set; } = true;
    /// <summary>
    /// Speed limits for this video. Its video and audio streams share each limiter, so together they stay
    /// within the limit (when one stream finishes, the other gets the whole allowance).
    /// </summary>
    public List<SpeedLimiter> Limiters { get; set; } = [];
    public ConnectionGate? ConnectionGate { get; set; }
    public Action<Progress>? OnProgress { get; set; }

    /// <summary>Looks the page up again, given the result whose links the site no longer accepts.</summary>
    public Func<MediaInfo, CancellationToken, Task<MediaInfo>>? Refresh { get; set; }

    readonly CancellationTokenSource _stopping = new();
    readonly object _lock = new();
    readonly List<SegmentedDownload> _engines = [];
    readonly Dictionary<int, DownloadProgress> _streamProgress = [];
    ChildProcess? _child;
    bool _paused;

    public MediaDownload(MediaInfo info, QualityOption option, string directory, int connections = 8)
    {
        Info = info;
        Option = option;
        Directory = Path.GetFullPath(directory);
        Connections = connections;
    }

    // Looking up a page

    /// <summary>The yt-dlp arguments of a lookup. May hold the proxy password: never log them.</summary>
    internal static List<string> LookupArguments(Uri url, string? cookiesFromBrowser)
    {
        var args = Tools.YtdlpBaseArguments();
        args.AddRange(["--dump-json", "--no-playlist", "--no-warnings", "--no-progress"]);
        if (cookiesFromBrowser is not null) args.AddRange(["--cookies-from-browser", cookiesFromBrowser]);
        args.Add(url.AbsoluteUri);
        return args;
    }

    /// <summary>
    /// Asks yt-dlp what is on a page. Throws if the page has no video yt-dlp understands. Always a new lookup, which takes
    /// seconds: use <see cref="MediaLookups"/> unless that is the point.
    /// </summary>
    public static async Task<MediaInfo> FetchInfoAsync(Uri url, string? cookiesFromBrowser = null, CancellationToken cancellationToken = default)
    {
        string ytdlp = Tools.Require("yt-dlp");
        var result = await new ChildProcess(ytdlp, LookupArguments(url, cookiesFromBrowser)).RunAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        string? line = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (result.ExitCode != 0 || line is null)
            throw await HelperMonitor.Shared.ExplainAsync(CleanError(result.Stderr) ?? "No video found on this page.", JsHelpers(url)).ConfigureAwait(false);
        try
        {
            var info = MediaInfo.Parse(line);
            info.Raw = line;
            return info;
        }
        catch (JsonException e) { throw HaulException.Tool($"Could not read the video details: {e.Message}"); }
    }

    public sealed record PlaylistEntry(string Id, string Title, string Url);

    /// <summary>Lists the videos in a playlist or channel without looking each one up.</summary>
    public static async Task<(string Title, List<PlaylistEntry> Entries)> FetchPlaylistAsync(Uri url, CancellationToken cancellationToken = default)
    {
        string ytdlp = Tools.Require("yt-dlp");
        var args = Tools.YtdlpBaseArguments();
        args.AddRange(["--flat-playlist", "--dump-single-json", "--no-warnings", url.AbsoluteUri]);
        var result = await new ChildProcess(ytdlp, args).RunAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(result.Stdout); }
        catch (JsonException) { throw HaulException.Tool(CleanError(result.Stderr) ?? "Could not read the playlist."); }
        if (result.ExitCode != 0) throw HaulException.Tool(CleanError(result.Stderr) ?? "Could not read the playlist.");
        using (doc)
        {
            var root = doc.RootElement;
            var entries = new List<PlaylistEntry>();
            if (root.TryGetProperty("entries", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in list.EnumerateArray())
                {
                    if (!e.TryGetProperty("id", out var idElement) || idElement.GetString() is not { } id) continue;
                    string? link = e.TryGetProperty("url", out var u) ? u.GetString() : null;
                    if (link is null || !link.StartsWith("http", StringComparison.Ordinal)) link = $"https://www.youtube.com/watch?v={id}";
                    string title = e.TryGetProperty("title", out var t) && t.GetString() is { } s ? s : id;
                    entries.Add(new PlaylistEntry(id, title, link));
                }
            }
            string name = root.TryGetProperty("title", out var pt) && pt.GetString() is { } n ? n : "Playlist";
            return (name, entries);
        }
    }

    /// <summary>YouTube needs a JavaScript engine; yt-dlp doesn't say when Haul's can't run.</summary>
    internal static string[] JsHelpers(Uri page) => NeedsJavaScript(page) && Tools.Find("deno") is null ? ["qjs"] : [];

    /// <summary>YouTube pages, the only ones that need the qjs helper.</summary>
    public static bool NeedsJavaScript(Uri page) =>
        page.Host is "youtu.be" or "youtube.com" || page.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>The last "ERROR:" line from yt-dlp, without its "[youtube] id:" prefix.</summary>
    internal static string? CleanError(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? line = lines.LastOrDefault(l => l.Contains("ERROR")) ?? lines.LastOrDefault();
        if (line is null) return null;
        return LinkPath().Replace(ErrorPrefix().Replace(line.Replace("ERROR: ", ""), ""), "$1$2/…");
    }

    /// <summary>
    /// Errors end up in downloads.json, errors.log and on screen, and yt-dlp may name a signed stream link in them: only
    /// the server's name is kept of any link.
    /// </summary>
    [GeneratedRegex(@"(https?://)(?:[^\s/?#'""<>@]*@)?([^\s/?#'""<>@]+)[/?#][^\s'""<>]*", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPath();

    [GeneratedRegex(@"\[[a-z:]+\] [\w-]+: ")]
    private static partial Regex ErrorPrefix();

    // Control

    /// <summary>Stops; the streams downloaded so far are kept, so running the same option again resumes.</summary>
    public void Pause()
    {
        SegmentedDownload[] engines;
        ChildProcess? child;
        lock (_lock)
        {
            _paused = true;
            engines = [.. _engines];
            child = _child;
        }
        _stopping.Cancel();
        foreach (var e in engines) e.Pause();
        child?.Terminate();
    }

    // Running

    /// <summary>Downloads and returns the saved file's path.</summary>
    public async Task<string> RunAsync(CancellationToken cancellationToken = default)
    {
        using var registration = cancellationToken.Register(Pause);
        string work = WorkDirectory;
        System.IO.Directory.CreateDirectory(work);

        var streams = new[] { Option.Video, Option.Audio }.OfType<MediaFormat>().ToList();
        string produced;
        if (streams.Count > 0 && streams.All(s => s.IsDirectHttp))
        {
            try { produced = await RunDirectAsync(streams, work).ConfigureAwait(false); }
            catch (HaulException e) when (e.Kind is HaulErrorKind.Paused or HaulErrorKind.Cancelled) { throw; }
            // A blocked or missing ffmpeg would stop yt-dlp too, after downloading everything again.
            catch (HaulException e) when (!IsPaused && HelperProblem.In(e) is null)
            {
                // Expired links: look the page up once more and continue where the streams stopped. Otherwise (the site
                // wants extra checks) yt-dlp knows the site's tricks, so let it try.
                produced = (IsRefused(e) ? await RetryWithNewLinksAsync(work).ConfigureAwait(false) : null)
                    ?? await RunWithYtdlpAsync(work).ConfigureAwait(false);
            }
        }
        else produced = await RunStreamedAsync(work).ConfigureAwait(false);

        string target = FileNames.Unique(Path.Combine(Directory, FinalName()));
        await FileSystem.MoveWithRetryAsync(produced, target).ConfigureAwait(false);
        try { System.IO.Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        string parent = Path.GetDirectoryName(work)!;
        try { if (!System.IO.Directory.EnumerateFileSystemEntries(parent).Any()) System.IO.Directory.Delete(parent); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
        return target;
    }

    /// <summary>Where streams and partial files live while downloading: <c>DIR\.haul-media\ID-OPTION</c>.</summary>
    public string WorkDirectory => Path.Combine(Directory, ".haul-media", FileNames.Sanitize($"{Info.Id}-{Option.Id}"));

    bool IsPaused { get { lock (_lock) return _paused; } }

    static bool IsRefused(HaulException e) => e is { Kind: HaulErrorKind.BadStatus, StatusCode: 403 or 410 };

    /// <summary>One more lookup, then the same quality again. Null if that didn't help either.</summary>
    async Task<string?> RetryWithNewLinksAsync(string work)
    {
        if (Refresh is null) return null;
        MediaInfo info;
        try { info = await Refresh(Info, _stopping.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw HaulException.Paused(); }
        catch (HaulException e) when (HelperProblem.In(e) is null) { return null; }
        if (info.Id != Info.Id || QualityPicker.Options(info).FirstOrDefault(o => o.Id == Option.Id) is not { } option) return null;
        var streams = new[] { option.Video, option.Audio }.OfType<MediaFormat>().ToList();
        if (streams.Count == 0 || !streams.All(s => s.IsDirectHttp)) return null;
        lock (_lock)
        {
            if (_paused) throw HaulException.Paused();
            _engines.Clear();
            _streamProgress.Clear();
        }
        (Info, Option) = (info, option);
        try { return await RunDirectAsync(streams, work).ConfigureAwait(false); }
        catch (HaulException e) when (IsRefused(e) && !IsPaused) { return null; }
    }

    async Task<string> RunDirectAsync(List<MediaFormat> streams, string work)
    {
        // Every direct download ends with ffmpeg: say so now if it can't run, not after gigabytes.
        await HelperMonitor.Shared.RequireAsync("ffmpeg").ConfigureAwait(false);
        var tasks = new List<Task<string>>();
        for (int index = 0; index < streams.Count; index++)
        {
            var format = streams[index];
            if (!Uri.TryCreate(format.Url, UriKind.Absolute, out var link)) throw HaulException.Tool("Missing stream address.");
            var options = new SegmentedDownload.Options
            {
                // The video stream is the big one; give it most of the connections.
                Connections = index == 0 && streams.Count > 1 ? Connections : Math.Max(2, Connections / 2),
                Headers = new Dictionary<string, string>(format.HttpHeaders ?? [], StringComparer.OrdinalIgnoreCase),
                MaxRequestSize = format.ChunkSize,
                ResumeKey = $"{Info.Id}-{format.FormatId}",
                SignedLink = true,
                StartConnections = StartConnections,
                Adaptive = Adaptive,
                Limiters = Limiters,
                ConnectionGate = ConnectionGate,
            };
            var engine = new SegmentedDownload(link, Path.Combine(work, $"stream{index}.{format.Ext}"), options);
            int streamIndex = index;
            engine.OnProgress = p => Update(streamIndex, p);
            lock (_lock)
            {
                if (_paused) throw HaulException.Paused();
                _engines.Add(engine);
            }
            tasks.Add(engine.RunAsync());
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // One stream failing stops the others but keeps their progress for later.
            SegmentedDownload[] all;
            lock (_lock) all = [.. _engines];
            foreach (var e in all) e.Pause();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            // Report the real failure rather than the "paused" of the streams we stopped.
            var failure = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!)
                .OrderBy(e => e is HaulException { Kind: HaulErrorKind.Paused } ? 1 : 0).First();
            if (IsPaused) throw HaulException.Paused();
            throw failure;
        }
        lock (_lock) _engines.Clear();
        return await FinishAsync(tasks.Select(t => t.Result).ToList(), work).ConfigureAwait(false);
    }

    void Update(int index, DownloadProgress progress)
    {
        DownloadProgress[] all;
        lock (_lock)
        {
            _streamProgress[index] = progress;
            all = [.. _streamProgress.Values];
        }
        var totals = all.Where(p => p.Total is not null).Select(p => p.Total!.Value).ToList();
        OnProgress?.Invoke(new Progress(
            Phase.Downloading,
            all.Sum(p => p.Received),
            totals.Count == all.Length ? totals.Sum() : Option.EstimatedSize,
            all.Sum(p => p.BytesPerSecond),
            all.Sum(p => p.ActiveConnections)));
    }

    /// <summary>Joins video and audio, or prepares an audio-only file, with ffmpeg and without re-encoding (except MP3).</summary>
    async Task<string> FinishAsync(List<string> files, string work)
    {
        string ffmpeg = Tools.Require("ffmpeg");
        string output = Path.Combine(work, $"output.{Option.FileExtension}");
        File.Delete(output);
        var args = new List<string> { "-y", "-v", "error", "-nostdin" };
        foreach (string file in files) args.AddRange(["-i", file]);

        switch (Option.Kind)
        {
            case QualityKind.Video:
                OnProgress?.Invoke(new Progress(Phase.Merging, 0, null, 0, 0));
                if (files.Count == 2) args.AddRange(["-map", "0:v:0", "-map", "1:a:0"]);
                args.AddRange(["-c", "copy", "-movflags", "+faststart"]);
                if (Option.Video?.CodecFamily is "H.264" or "HEVC")
                    args.AddRange(["-tag:v", Option.Video.CodecFamily == "HEVC" ? "hvc1" : "avc1"]);
                break;
            case QualityKind.AudioM4A:
                OnProgress?.Invoke(new Progress(Phase.Merging, 0, null, 0, 0));
                args.AddRange(["-vn", "-c", "copy"]);
                if (Option.FileExtension == "m4a") args.AddRange(["-movflags", "+faststart"]);
                break;
            case QualityKind.AudioMP3:
                OnProgress?.Invoke(new Progress(Phase.Converting, 0, null, 0, 0));
                args.AddRange(["-vn", "-c:a", "libmp3lame", "-q:a", "0"]);
                break;
        }
        if (Info.Title is { } title) args.AddRange(["-metadata", $"title={title}"]);
        if (Info.Uploader is { } artist) args.AddRange(["-metadata", $"artist={artist}"]);
        args.Add(output);

        var result = await RunChildAsync(ffmpeg, args).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            string last = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
            throw HaulException.Tool($"Joining the video and audio failed: {last}");
        }
        return output;
    }

    /// <summary>
    /// Streamed formats (HLS): yt-dlp downloads them from its own answer to the lookup, so it starts at once. If that
    /// fails (the links have expired), exactly one more run looks the page up again. That run has its own folder: yt-dlp
    /// continues a partial file by counting its pieces, and a new lookup may cut the video differently. The first run's
    /// partial file stays, so after a lost connection "Resume" goes on from there.
    /// </summary>
    async Task<string> RunStreamedAsync(string work)
    {
        string again = Path.Combine(work, "again");
        if (System.IO.Directory.Exists(again)) System.IO.Directory.Delete(again, recursive: true);
        if (Info.Raw is { } raw && WithoutPage(raw) is { } answer)
        {
            try { return await RunWithYtdlpAsync(work, answer).ConfigureAwait(false); }
            catch (HaulException e) when (e.Kind is not (HaulErrorKind.Paused or HaulErrorKind.Cancelled) && !IsPaused
                && HelperProblem.In(e) is null && Info.WebpageUrl is not null) { }
            System.IO.Directory.CreateDirectory(again);
            return await RunWithYtdlpAsync(again).ConfigureAwait(false);
        }
        return await RunWithYtdlpAsync(work).ConfigureAwait(false);
    }

    /// <summary>yt-dlp's answer without the page address: with it, yt-dlp would look the page up again by itself when a link fails.</summary>
    internal static string? WithoutPage(string raw)
    {
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject answer) return null;
            answer.Remove("webpage_url");
            return answer.ToJsonString();
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <param name="answer">
    /// yt-dlp's own answer from the lookup, given back through its standard input (signed links belong neither on a command
    /// line nor on disk). Null: it looks the page up itself.
    /// </param>
    async Task<string> RunWithYtdlpAsync(string work, string? answer = null)
    {
        string ytdlp = Tools.Require("yt-dlp");
        string page = Info.WebpageUrl ?? (answer is not null ? "" : throw HaulException.Tool("No page address to give yt-dlp."));
        // A finished-looking file may be a half joined one (ffmpeg failed or Haul was stopped); yt-dlp would take it as done.
        foreach (string old in Finished(work)) File.Delete(old);
        // yt-dlp can't share our limiters, so it gets the strictest limit as it stands now. Its --limit-rate
        // applies to each parallel fragment download separately, so with a limit it fetches one fragment at a time.
        long? limit = Limiters.Select(l => l.BytesPerSecond).Where(r => r > 0).Select(r => (long?)r).Min();
        int parallel = limit is null ? Math.Max(1, Connections) : 1;
        var args = Tools.YtdlpBaseArguments();
        // By default yt-dlp skips pieces it can't get and still reports success: a video with holes.
        args.AddRange(["--abort-on-error", "--abort-on-unavailable-fragments"]);
        args.AddRange(["--no-playlist", "--no-warnings", "--newline", "--no-mtime", "-N", parallel.ToString(CultureInfo.InvariantCulture),
            "-P", work, "-o", "output.%(ext)s",
            "--progress-template",
            "download:HAUL %(progress.downloaded_bytes)s %(progress.total_bytes)s %(progress.total_bytes_estimate)s %(progress.speed)s"]);
        switch (Option.Kind)
        {
            case QualityKind.Video:
                string ids = string.Join("+", new[] { Option.Video?.FormatId, Option.Audio?.FormatId }.OfType<string>());
                args.AddRange(["-f", ids.Length == 0 ? "bv*+ba/b" : ids, "--merge-output-format", "mp4"]);
                break;
            case QualityKind.AudioM4A:
                args.AddRange(["-f", Option.Audio?.FormatId ?? "ba", "-x", "--audio-format", "m4a"]);
                break;
            case QualityKind.AudioMP3:
                args.AddRange(["-f", Option.Audio?.FormatId ?? "ba", "-x", "--audio-format", "mp3", "--audio-quality", "0"]);
                break;
        }
        if (limit is { } l) args.AddRange(["--limit-rate", l.ToString(CultureInfo.InvariantCulture)]);
        if (answer is not null) args.AddRange(["--load-info-json", "-"]);
        else args.Add(page);

        var result = await RunChildAsync(ytdlp, args, input: answer, onLine: line =>
        {
            if (!line.StartsWith("HAUL ", StringComparison.Ordinal)) return;
            string[] parts = line.Split(' ');
            if (parts.Length < 5) return;
            long received = (long)(Number(parts[1]) ?? 0);
            long? total = (long?)(Number(parts[2]) ?? Number(parts[3]));
            OnProgress?.Invoke(new Progress(Phase.Downloading, received, total, Number(parts[4]) ?? 0, parallel));
        }).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw await HelperMonitor.Shared.ExplainAsync(CleanError(result.Stderr) ?? "yt-dlp failed.",
                Option.Kind == QualityKind.Video ? ["ffmpeg"] : ["ffmpeg", "ffprobe"]).ConfigureAwait(false);
        return Finished(work).FirstOrDefault() ?? throw HaulException.Tool("yt-dlp finished but no file was produced.");
    }

    /// <summary>"output.mp4", but not a single stream ("output.f137.mp4") or a partial file ("output.mp4.part-Frag3").</summary>
    static List<string> Finished(string work) =>
        [.. System.IO.Directory.EnumerateFiles(work, "output.*").Where(f => Path.GetFileName(f).Split('.') is [_, var ext]
            && !ext.Equals("part", StringComparison.OrdinalIgnoreCase) && !ext.Equals("ytdl", StringComparison.OrdinalIgnoreCase))];

    static double? Number(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

    async Task<ChildProcess.Result> RunChildAsync(string exe, List<string> args, Action<string>? onLine = null, string? input = null)
    {
        var child = new ChildProcess(exe, args, input);
        lock (_lock)
        {
            if (_paused) throw HaulException.Paused();
            _child = child;
        }
        var result = await child.RunAsync(onLine).ConfigureAwait(false);
        lock (_lock)
        {
            _child = null;
            if (_paused) throw HaulException.Paused();
        }
        return result;
    }

    // Names

    /// <summary>"Title [1080p60].mp4" for video, "Title.mp3" for audio.</summary>
    public string FinalName()
    {
        string title = FileNames.Sanitize(Info.DisplayTitle);
        string name = Option.Kind == QualityKind.Video ? $"{title} [{Option.Id}].{Option.FileExtension}" : $"{title}.{Option.FileExtension}";
        return FileNames.Sanitize(name);
    }
}
