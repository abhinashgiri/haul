// haul.exe — Haul's command-line tool for Windows. Same options as the Mac `haul`.
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Haul.Core;

const string Usage = """
usage: haul [options] <url>              (http, https, ftp or ftps)
       haul --bridge [-d DIR] [options]

  -c, --connections N   connections to use (default 8)
  -o, --output PATH     save to this file
  -d, --dir DIR         save into this folder (default: current folder)
  -l, --limit RATE      speed limit, e.g. 2M or 500K bytes per second
  -H, --header 'K: V'   extra request header (repeatable)
  -q, --quiet           no progress bar
      --info            only show what the server reports, then exit
      --fixed           use all connections at once instead of ramping up
      --check-helpers   show whether Haul's helper programs can run on this PC, then exit

video pages (YouTube and ~1000 other sites, via yt-dlp):
  -f, --quality Q       1080, 720p60, 4k, best, audio (M4A) or mp3 (default: best up to 1080p)
      --list            show the qualities available, then exit
      --video           treat the link as a video page even if it does not look like one

browser extension:
      --bridge          take downloads from the Haul browser extension (127.0.0.1:17823) and save
                        them into -d DIR, one line per event, until Ctrl+C

Press Ctrl+C to pause; run the same command again to resume.
""";

Console.OutputEncoding = Encoding.UTF8;
// The app's proxy and site logins (Settings › Network) apply to the command line too.
Haul.Core.App.NetworkSettingsStore.Initialize();

var options = new SegmentedDownload.Options();
string? outputPath = null;
string directory = Environment.CurrentDirectory;
string? urlText = null;
bool quiet = false, infoOnly = false, listOnly = false, forceVideo = false, bridgeMode = false;
string? quality = null;

var queue = new Queue<string>(args);
while (queue.Count > 0)
{
    string arg = queue.Dequeue();
    string Value() => queue.Count > 0 ? queue.Dequeue() : throw Die($"{arg} needs a value\n\n{Usage}", 2);
    switch (arg)
    {
        case "-c" or "--connections":
            if (!int.TryParse(Value(), out int n) || n is < 1 or > 64) throw Die("connections must be 1-64", 2);
            options.Connections = n;
            break;
        case "-o" or "--output": outputPath = Value(); break;
        case "-d" or "--dir": directory = Value(); break;
        case "-l" or "--limit":
            if (Format.ParseSize(Value()) is not { } rate || rate <= 0) throw Die("bad speed limit", 2);
            else options.SpeedLimit = rate;
            break;
        case "-H" or "--header":
            string header = Value();
            int colon = header.IndexOf(':');
            if (colon <= 0) throw Die("header must look like 'Name: value'", 2);
            options.Headers[header[..colon].Trim()] = header[(colon + 1)..].Trim();
            break;
        case "-q" or "--quiet": quiet = true; break;
        case "--info": infoOnly = true; break;
        case "--fixed": options.Adaptive = false; break;
        case "-f" or "--quality": quality = Value(); break;
        case "--list": listOnly = true; break;
        case "--video": forceVideo = true; break;
        case "--bridge": bridgeMode = true; break;
        case "--check-helpers": return await CheckHelpers();
        case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
        default:
            if (arg.StartsWith('-')) throw Die($"unknown option {arg}\n\n{Usage}", 2);
            urlText = arg;
            break;
    }
}

string[] videoHosts = ["youtube.com", "youtu.be", "vimeo.com", "dailymotion.com", "twitch.tv", "x.com", "twitter.com",
    "instagram.com", "facebook.com", "tiktok.com", "reddit.com", "soundcloud.com", "bilibili.com"];
bool interactive = !Console.IsErrorRedirected;
var clock = Stopwatch.StartNew();
int lastLineLength = 0;

// Ctrl+C pauses everything running (the partial files are kept) instead of killing the process.
var stopping = new CancellationTokenSource();
var running = new List<Action>();
var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // destinations in use (bridge: several at once)
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
    Action[] all;
    lock (running) all = [.. running];
    foreach (var pause in all) pause();
};

if (bridgeMode)
{
    if (urlText is not null || infoOnly || listOnly || outputPath is not null)
        throw Die("--bridge takes no link and no -o, --info or --list", 2);
    return await RunBridge();
}

if (urlText is null || !Uri.TryCreate(urlText, UriKind.Absolute, out Uri? url)) throw Die(Usage, 2);
if (!Http.IsSupported(url)) throw Die("error: haul downloads http://, https://, ftp:// and ftps:// links.", 2);
bool isFtp = url.Scheme is "ftp" or "ftps";
if (isFtp && (forceVideo || quality is not null || listOnly))
    throw Die("error: ftp links are plain files; -f/--quality, --list and --video only apply to video pages.", 2);

try
{
    if (await FetchAsync(url, options, null, showProgress: !quiet) is { } saved) Console.WriteLine(Finished(saved, clock));
    return 0;
}
catch (HaulException e) when (e.Kind == HaulErrorKind.Paused)
{
    throw Die("\npaused. Run the same command again to resume.", 130);
}
catch (Exception e) when (e is HaulException or CliError)
{
    throw Die((lastLineLength > 0 ? "\n" : "") + "error: " + Haul.Core.App.LinkCredentials.Redact(e.Message));
}

// haul --check-helpers: exit code 0 if every helper runs, 1 if one is blocked, missing or broken.
static async Task<int> CheckHelpers()
{
    var monitor = HelperMonitor.Shared;
    await monitor.CheckAllAsync(force: true);
    foreach (var s in monitor.Statuses)
        Console.WriteLine($"{s.Name,-8} " + s.State switch
        {
            HelperState.Working => $"works{(s.Version is { } v ? $" ({v})" : "")}  {s.Path}",
            HelperState.Unsure => $"no answer in time  {s.Path}",
            _ => $"PROBLEM ({s.Problem!.Cause}, code {s.Problem.Code})  {s.Problem.Message}",
        });
    return monitor.Problems.Count == 0 ? 0 : 1;
}

// Downloads one link the normal way: video pages through yt-dlp, everything else with our engine.
// Returns the saved file, or null after --info/--list. Throws HaulException or CliError.
async Task<string?> FetchAsync(Uri link, SegmentedDownload.Options settings, string? filename, bool showProgress)
{
    string host = link.Host.ToLowerInvariant();
    // ftp(s) links are always files: straight to the engine, never yt-dlp.
    bool ftp = link.Scheme is "ftp" or "ftps";
    if (!ftp && (forceVideo || quality is not null || listOnly || videoHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal))))
        return await FetchVideoAsync(link, settings, showProgress);

    RemoteInfo info = await Prober.ProbeAsync(link, settings.Headers);
    if (infoOnly)
    {
        Console.WriteLine($"""
        name:      {info.SuggestedFilename}
        size:      {(info.Size is { } s ? $"{Format.Bytes(s)} ({s} bytes)" : "unknown")}
        resumable: {(info.AcceptsRanges ? "yes (can split into connections)" : "no (single connection)")}
        type:      {info.MimeType ?? "unknown"}
        final url: {WithoutPassword(info.FinalUrl)}
        """);
        return null;
    }
    // A web page rather than a file: see if it has a video on it.
    if (!ftp && info.MimeType == "text/html") return await FetchVideoAsync(link, settings, showProgress);

    string name = filename is not null ? FileNames.Sanitize(filename) : info.SuggestedFilename;
    string destination = Reserve(outputPath is not null
        ? Path.GetFullPath(outputPath)
        : Path.Combine(Path.GetFullPath(directory), name));
    try
    {
        var download = new SegmentedDownload(link, destination, settings);
        if (showProgress) download.OnProgress = DrawProgress;
        using var tracked = Track(download.Pause);
        string saved = await download.RunAsync(info);
        FileSystem.AddMarkOfTheWeb(saved, link, settings.Headers.TryGetValue("Referer", out var r) && Uri.TryCreate(r, UriKind.Absolute, out var referrer) ? referrer : null);
        return saved;
    }
    finally
    {
        lock (reserved) reserved.Remove(destination);
    }
}

async Task<string?> FetchVideoAsync(Uri link, SegmentedDownload.Options settings, bool showProgress)
{
    if (showProgress) Console.Error.WriteLine("looking up the video…");
    MediaInfo media = await MediaLookups.Shared.GetAsync(link, cancellationToken: stopping.Token);
    // yt-dlp quietly leaves qualities out when the JavaScript helper can't run.
    if (MediaDownload.NeedsJavaScript(link) && (await HelperMonitor.Shared.CheckAsync("qjs")).Problem is { } blocked)
        Console.Error.WriteLine("note: " + blocked.Message);
    var choices = QualityPicker.Options(media);
    if (choices.Count == 0) throw new CliError("no downloadable formats on this page");
    if (listOnly)
    {
        Console.WriteLine(media.DisplayTitle);
        foreach (var c in choices) Console.WriteLine("  " + c.Label.PadRight(24) + c.Detail);
        return null;
    }
    var choice = (quality is not null ? QualityPicker.Match(quality, choices) : QualityPicker.DefaultOption(choices))
        ?? throw new CliError($"no quality matches {quality}. Use --list to see what is available.");
    if (showProgress) Console.WriteLine($"{media.DisplayTitle}\n→ {choice.Label}  ({choice.Detail})");
    var job = new MediaDownload(media, choice, outputPath is not null ? Path.GetDirectoryName(Path.GetFullPath(outputPath))! : directory, settings.Connections)
    {
        Adaptive = settings.Adaptive,
        Refresh = (refused, token) => MediaLookups.Shared.RefreshAsync(link, refused, cancellationToken: token),
        // One limit for the whole video: its video and audio streams share it.
        Limiters = settings.SpeedLimit is { } limit ? [new SpeedLimiter(limit)] : [],
    };
    if (showProgress)
        job.OnProgress = p =>
        {
            switch (p.Phase)
            {
                case MediaDownload.Phase.Downloading:
                    DrawLine(p.Fraction, p.Received, p.Total, p.BytesPerSecond, p.Eta, p.Connections);
                    break;
                case MediaDownload.Phase.Merging: WriteStatus("joining video and audio…"); break;
                case MediaDownload.Phase.Converting: WriteStatus("converting to MP3…"); break;
            }
        };
    using var tracked = Track(job.Pause);
    string saved = await job.RunAsync();
    if (outputPath is not null)
    {
        string wanted = Path.GetFullPath(outputPath);
        if (!string.Equals(wanted, saved, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(saved, wanted, overwrite: true);
            saved = wanted;
        }
    }
    FileSystem.AddMarkOfTheWeb(saved, link);
    return saved;
}

// haul --bridge: what the Windows app will do with the extension's downloads, without the window.
// Lets CI run the real extension against Windows Haul. Every /add starts at once (like "ask before" off).
async Task<int> RunBridge()
{
    string folder = Path.GetFullPath(directory);
    Directory.CreateDirectory(folder);
    var downloads = new List<Task>();
    using var bridge = new BrowserBridge(AppVersion(), add =>
    {
        lock (downloads) downloads.Add(Task.Run(() => FromBrowserAsync(add)));
        return Task.CompletedTask;
    });
    bridge.ExtensionSeen += () => Say("ping from the extension");
    if (!bridge.Start())
        throw Die($"error: port {BrowserBridge.DefaultPort} is in use. Is Haul already running?");
    Say($"bridge listening on 127.0.0.1:{bridge.Port}, saving into {folder}. Ctrl+C stops.");

    try { await Task.Delay(Timeout.Infinite, stopping.Token); }
    catch (OperationCanceledException) { }
    bridge.Dispose();
    Task[] all;
    lock (downloads) all = [.. downloads];
    if (all.Any(t => !t.IsCompleted)) Say("pausing downloads…");
    await Task.WhenAll(all);
    Say("stopped");
    return 0;
}

async Task FromBrowserAsync(BridgeAddRequest add)
{
    var link = new Uri(add.Url);
    Say($"added {WithoutPassword(link)}" + (add.Filename is { } f ? $" as {f}" : "") + (add.Direct ? " (direct)" : ""));
    var settings = new SegmentedDownload.Options
    {
        Connections = options.Connections,
        SpeedLimit = options.SpeedLimit,
        Adaptive = options.Adaptive,
        Headers = new Dictionary<string, string>(options.Headers, StringComparer.OrdinalIgnoreCase),
    };
    if (add.Cookies is { } cookies) settings.Headers["Cookie"] = cookies;
    if (add.Referrer is { } referrer) settings.Headers["Referer"] = referrer;
    if (add.UserAgent is { } agent) settings.Headers["User-Agent"] = agent;
    var started = Stopwatch.StartNew();
    try
    {
        if (await FetchAsync(link, settings, add.Filename, showProgress: false) is { } saved) Say(Finished(saved, started));
    }
    catch (HaulException e) when (e.Kind == HaulErrorKind.Paused)
    {
        Say($"paused {WithoutPassword(link)}");
    }
    catch (Exception e)
    {
        Say($"failed {WithoutPassword(link)}: {Haul.Core.App.LinkCredentials.Redact(e.Message)}");
    }
}

void Say(string line)
{
    lock (Console.Out) Console.Out.WriteLine(line);
}

// Two downloads at once to the same name: the second gets "name (1).ext" right away, so their partial files don't mix.
string Reserve(string path)
{
    lock (reserved)
    {
        string candidate = path;
        for (int n = 1; reserved.Contains(candidate); n++)
            candidate = Path.Combine(Path.GetDirectoryName(path) ?? "", $"{Path.GetFileNameWithoutExtension(path)} ({n}){Path.GetExtension(path)}");
        reserved.Add(candidate);
        return candidate;
    }
}

IDisposable Track(Action pause)
{
    lock (running) running.Add(pause);
    if (stopping.IsCancellationRequested) pause();
    return new Untrack(() => { lock (running) running.Remove(pause); });
}

string Finished(string saved, Stopwatch timer)
{
    long size = new FileInfo(saved).Length;
    double seconds = timer.Elapsed.TotalSeconds;
    if (lastLineLength > 0 && !bridgeMode) Console.Error.WriteLine();
    return $"saved {saved}  {Format.Bytes(size)} in {Format.Duration(seconds)} ({Format.Speed(size / Math.Max(seconds, 0.001))} average)";
}

void DrawProgress(DownloadProgress p) => DrawLine(p.Fraction, p.Received, p.Total, p.BytesPerSecond, p.Eta, p.ActiveConnections);

void WriteStatus(string line)
{
    lock (Console.Error)
    {
        if (interactive)
        {
            Console.Error.Write("\r" + line.PadRight(lastLineLength));
            lastLineLength = line.Length;
        }
        else
        {
            Console.Error.WriteLine(line);
            lastLineLength = 1;
        }
    }
}

void DrawLine(double? fraction, long received, long? totalBytes, double bytesPerSecond, TimeSpan? etaTime, int connections)
{
    string bar;
    if (fraction is { } f)
    {
        const int width = 28;
        int filled = (int)(f * width);
        bar = "[" + new string('#', filled) + new string('-', width - filled) + "] " + (f * 100).ToString("0.0").PadLeft(5) + "%";
    }
    else bar = "[ size unknown ]";
    string total = totalBytes is { } t ? " / " + Format.Bytes(t) : "";
    string eta = etaTime is { } e ? " ETA " + Format.Duration(e.TotalSeconds) : "";
    // Plain carriage return + padding works in every Windows console, old and new.
    WriteStatus($"{bar} {Format.Bytes(received)}{total}  {Format.Speed(bytesPerSecond)}{eta}  conns {connections}");
}

static string AppVersion()
{
    string version = typeof(BrowserBridge).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
    int plus = version.IndexOf('+'); // "0.1.0+<commit>" → "0.1.0"
    return plus < 0 ? version : version[..plus];
}

static Exception Die(string message, int code = 1)
{
    Console.Error.WriteLine(message);
    Environment.Exit(code);
    return new InvalidOperationException(); // never reached
}

// "ftp://user:password@host/x" → "ftp://user@host/x": passwords never go to the screen.
static string WithoutPassword(Uri u) =>
    u.UserInfo.Contains(':') ? new UriBuilder(u) { Password = "" }.Uri.AbsoluteUri : u.AbsoluteUri;

/// <summary>A failure to show as "error: …" (not from the engine).</summary>
sealed class CliError(string message) : Exception(message);

sealed class Untrack(Action action) : IDisposable
{
    public void Dispose() => action();
}
