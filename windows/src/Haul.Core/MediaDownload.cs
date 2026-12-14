using System.Globalization;
using System.Text.Json;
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

    public MediaInfo Info { get; }
    public QualityOption Option { get; }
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

    /// <summary>Asks yt-dlp what is on a page. Throws if the page has no video yt-dlp understands.</summary>
    public static async Task<MediaInfo> FetchInfoAsync(Uri url, string? cookiesFromBrowser = null, CancellationToken cancellationToken = default)
    {
        string ytdlp = Tools.Require("yt-dlp");
        var args = Tools.YtdlpBaseArguments();
        args.AddRange(["--dump-json", "--no-playlist", "--no-warnings", "--no-progress"]);
        if (cookiesFromBrowser is not null) args.AddRange(["--cookies-from-browser", cookiesFromBrowser]);
        args.Add(url.AbsoluteUri);
        var result = await new ChildProcess(ytdlp, args).RunAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        string? line = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (result.ExitCode != 0 || line is null)
            throw HaulException.Tool(CleanError(result.Stderr) ?? "No video found on this page.");
        try { return MediaInfo.Parse(line); }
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

    /// <summary>The last "ERROR:" line from yt-dlp, without its "[youtube] id:" prefix.</summary>
    internal static string? CleanError(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? line = lines.LastOrDefault(l => l.Contains("ERROR")) ?? lines.LastOrDefault();
        if (line is null) return null;
        return ErrorPrefix().Replace(line.Replace("ERROR: ", ""), "");
    }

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
            catch (HaulException) when (!IsPaused)
            {
                // The direct links were refused (expired, or the site wants extra checks).
                // yt-dlp knows the site's tricks, so let it try.
                produced = await RunWithYtdlpAsync(work).ConfigureAwait(false);
            }
        }
        else produced = await RunWithYtdlpAsync(work).ConfigureAwait(false);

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

    async Task<string> RunDirectAsync(List<MediaFormat> streams, string work)
    {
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

    async Task<string> RunWithYtdlpAsync(string work)
    {
        string ytdlp = Tools.Require("yt-dlp");
        string page = Info.WebpageUrl ?? throw HaulException.Tool("No page address to give yt-dlp.");
        // yt-dlp can't share our limiters, so it gets the strictest limit as it stands now. Its --limit-rate
        // applies to each parallel fragment download separately, so with a limit it fetches one fragment at a time.
        long? limit = Limiters.Select(l => l.BytesPerSecond).Where(r => r > 0).Select(r => (long?)r).Min();
        int parallel = limit is null ? Math.Max(1, Connections) : 1;
        var args = Tools.YtdlpBaseArguments();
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
        args.Add(page);

        var result = await RunChildAsync(ytdlp, args, line =>
        {
            if (!line.StartsWith("HAUL ", StringComparison.Ordinal)) return;
            string[] parts = line.Split(' ');
            if (parts.Length < 5) return;
            long received = (long)(Number(parts[1]) ?? 0);
            long? total = (long?)(Number(parts[2]) ?? Number(parts[3]));
            OnProgress?.Invoke(new Progress(Phase.Downloading, received, total, Number(parts[4]) ?? 0, parallel));
        }).ConfigureAwait(false);
        if (result.ExitCode != 0) throw HaulException.Tool(CleanError(result.Stderr) ?? "yt-dlp failed.");
        string? made = System.IO.Directory.EnumerateFiles(work, "output.*")
            .FirstOrDefault(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase));
        return made ?? throw HaulException.Tool("yt-dlp finished but no file was produced.");
    }

    static double? Number(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

    async Task<ChildProcess.Result> RunChildAsync(string exe, List<string> args, Action<string>? onLine = null)
    {
        var child = new ChildProcess(exe, args);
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
