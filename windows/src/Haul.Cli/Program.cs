// haul.exe — Haul's command-line tool for Windows. Same options as the Mac `haul`.
using System.Diagnostics;
using System.Text;
using Haul.Core;

const string Usage = """
usage: haul [options] <url>

  -c, --connections N   connections to use (default 8)
  -o, --output PATH     save to this file
  -d, --dir DIR         save into this folder (default: current folder)
  -l, --limit RATE      speed limit, e.g. 2M or 500K bytes per second
  -H, --header 'K: V'   extra request header (repeatable)
  -q, --quiet           no progress bar
      --info            only show what the server reports, then exit
      --fixed           use all connections at once instead of ramping up

video pages (YouTube and ~1000 other sites) arrive in the next version:
  -f, --quality Q, --list, --video

Press Ctrl+C to pause; run the same command again to resume.
""";

Console.OutputEncoding = Encoding.UTF8;

var options = new SegmentedDownload.Options();
string? outputPath = null;
string directory = Environment.CurrentDirectory;
string? urlText = null;
bool quiet = false, infoOnly = false, videoRequested = false;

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
        case "-f" or "--quality": Value(); videoRequested = true; break;
        case "--list" or "--video": videoRequested = true; break;
        case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
        default:
            if (arg.StartsWith('-')) throw Die($"unknown option {arg}\n\n{Usage}", 2);
            urlText = arg;
            break;
    }
}

if (urlText is null || !Uri.TryCreate(urlText, UriKind.Absolute, out Uri? url)) throw Die(Usage, 2);

string[] videoHosts = ["youtube.com", "youtu.be", "vimeo.com", "dailymotion.com", "twitch.tv", "x.com", "twitter.com",
    "instagram.com", "facebook.com", "tiktok.com", "reddit.com", "soundcloud.com", "bilibili.com"];
string host = url.Host.ToLowerInvariant();
if (videoRequested || videoHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal)))
    throw Die("Video pages aren't supported in this test version of Haul for Windows yet (coming in the next step).");

bool interactive = !Console.IsErrorRedirected;
var clock = Stopwatch.StartNew();
int lastLineLength = 0;

RemoteInfo info;
try { info = await Prober.ProbeAsync(url, options.Headers); }
catch (HaulException e) { throw Die($"error: {e.Message}"); }

if (infoOnly)
{
    Console.WriteLine($"""
    name:      {info.SuggestedFilename}
    size:      {(info.Size is { } s ? $"{Format.Bytes(s)} ({s} bytes)" : "unknown")}
    resumable: {(info.AcceptsRanges ? "yes (can split into connections)" : "no (single connection)")}
    type:      {info.MimeType ?? "unknown"}
    final url: {info.FinalUrl.AbsoluteUri}
    """);
    return 0;
}
if (info.MimeType == "text/html")
    throw Die("This link is a web page, not a file. Video pages arrive in the next version of Haul for Windows.");

string destination = outputPath is not null
    ? Path.GetFullPath(outputPath)
    : Path.Combine(Path.GetFullPath(directory), info.SuggestedFilename);

var download = new SegmentedDownload(url, destination, options);
if (!quiet) download.OnProgress = DrawProgress;

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // pause cleanly instead of dying; the partial file is kept
    download.Pause();
};

try
{
    string saved = await download.RunAsync(info);
    FileSystem.AddMarkOfTheWeb(saved, url);
    long size = new FileInfo(saved).Length;
    double seconds = clock.Elapsed.TotalSeconds;
    if (!quiet) Console.Error.WriteLine();
    Console.WriteLine($"saved {saved}  {Format.Bytes(size)} in {Format.Duration(seconds)} ({Format.Speed(size / Math.Max(seconds, 0.001))} average)");
    return 0;
}
catch (HaulException e) when (e.Kind == HaulErrorKind.Paused)
{
    throw Die("\npaused. Run the same command again to resume.", 130);
}
catch (HaulException e)
{
    throw Die($"\nerror: {e.Message}");
}

void DrawProgress(DownloadProgress p)
{
    string bar;
    if (p.Fraction is { } f)
    {
        const int width = 28;
        int filled = (int)(f * width);
        bar = "[" + new string('#', filled) + new string('-', width - filled) + "] " + (f * 100).ToString("0.0").PadLeft(5) + "%";
    }
    else bar = "[ size unknown ]";
    string total = p.Total is { } t ? " / " + Format.Bytes(t) : "";
    string eta = p.Eta is { } e ? " ETA " + Format.Duration(e.TotalSeconds) : "";
    string line = $"{bar} {Format.Bytes(p.Received)}{total}  {Format.Speed(p.BytesPerSecond)}{eta}  conns {p.ActiveConnections}";
    lock (Console.Error)
    {
        if (interactive)
        {
            // Plain carriage return + padding works in every Windows console, old and new.
            Console.Error.Write("\r" + line.PadRight(lastLineLength));
            lastLineLength = line.Length;
        }
        else Console.Error.WriteLine(line);
    }
}

static Exception Die(string message, int code = 1)
{
    Console.Error.WriteLine(message);
    Environment.Exit(code);
    return new InvalidOperationException(); // never reached
}
