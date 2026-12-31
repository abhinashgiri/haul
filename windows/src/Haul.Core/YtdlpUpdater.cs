using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Haul.Core;

public enum YtdlpUpdateOutcome
{
    /// <summary>Checked less than a day ago.</summary>
    NotDue,
    UpToDate,
    Updated,
    /// <summary>Another update is running.</summary>
    Busy,
    /// <summary>The new version was refused earlier; it is tried again after a week.</summary>
    Rejected,
    /// <summary>Nothing changed: the version in use stays.</summary>
    Failed,
}

public sealed record YtdlpUpdateResult(YtdlpUpdateOutcome Outcome, string? Version = null, string? Message = null);

/// <summary>
/// Keeps yt-dlp current (sites change all the time): once a day it asks GitHub for the latest release, downloads the
/// unpacked build for this PC, checks its sha256 against the release's SHA2-256SUMS, unpacks it into a new folder, starts
/// it once, and only then lets Haul use it, at a moment when no lookup or download runs yt-dlp. If anything goes
/// wrong the version in use stays.
/// </summary>
public sealed class YtdlpUpdater
{
    static readonly Uri LatestRelease = new("https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest");
    static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    static readonly TimeSpan RetryRejected = TimeSpan.FromDays(7);
    const long MaxDownload = 200_000_000, MaxUnpacked = 800_000_000;
    const int MaxEntries = 5000;

    readonly string _updates, _bundled;
    readonly string? _asset;
    readonly Func<HttpClient> _client;
    readonly Func<string, CancellationToken, Task<string>> _version;

    public YtdlpUpdater() : this(YtdlpInstall.UpdatesDirectory, YtdlpInstall.BundledFolder, AssetName()) { }

    /// <param name="version">Starts a yt-dlp and returns the version it prints; throws if it can't run.</param>
    internal YtdlpUpdater(string updates, string bundled, string? asset, Func<HttpClient>? client = null, Func<string, CancellationToken, Task<string>>? version = null)
    {
        _updates = updates;
        _bundled = bundled;
        _asset = asset;
        _client = client ?? (() => Http.CreateClient(TimeSpan.FromSeconds(20)));
        _version = version ?? RunVersionAsync;
    }

    /// <summary>The unpacked build for the PC this Haul was made for; null where there is none (tests on a Mac).</summary>
    static string? AssetName() => !OperatingSystem.IsWindows() ? null : RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "yt-dlp_win.zip",
        Architecture.X86 => "yt-dlp_win_x86.zip",
        Architecture.Arm64 => "yt-dlp_win_arm64.zip",
        _ => null,
    };

    /// <summary>Not for tests and other setups that choose their own helpers.</summary>
    public static bool Allowed =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HAUL_TOOLS_DIR")) && Environment.GetEnvironmentVariable("HAUL_BUNDLED_ONLY") != "1";

    string CheckedFile => Path.Combine(_updates, "checked.txt");

    /// <summary>Only one update at a time, also with another Haul running; Windows releases it if Haul crashes.</summary>
    internal static IDisposable? TryLock(string updates)
    {
        try { return new FileStream(Path.Combine(updates, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Checks (at most daily unless <paramref name="force"/>) and updates. Never throws, except when cancelled.</summary>
    public async Task<YtdlpUpdateResult> RunAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (_asset is null) return new(YtdlpUpdateOutcome.Failed, Message: "No yt-dlp build for this system.");
        string? work = null;
        try
        {
            Directory.CreateDirectory(_updates);
            using var alone = TryLock(_updates);
            if (alone is null) return new(YtdlpUpdateOutcome.Busy);
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(CheckedFile);
            if (!force && File.Exists(CheckedFile) && age >= TimeSpan.Zero && age < Interval) return new(YtdlpUpdateOutcome.NotDue);

            using var client = _client();
            string tag = await LatestTagAsync(client, cancellationToken).ConfigureAwait(false);
            var latest = YtdlpInstall.ParseVersion(tag) ?? throw new InvalidDataException("GitHub's answer has no usable version.");
            var current = YtdlpInstall.Newest(_updates, _bundled) is { } exe
                ? YtdlpInstall.ParseVersion(Path.GetFileName(Path.GetDirectoryName(exe))!) ?? YtdlpInstall.BundledVersion(_bundled) : null;
            if (current is not null && latest <= current) return Done(new(YtdlpUpdateOutcome.UpToDate, tag));
            string rejected = YtdlpInstall.RejectedFile(_updates, tag);
            if (!force && File.Exists(rejected) && DateTime.UtcNow - File.GetLastWriteTimeUtc(rejected) < RetryRejected) return Done(new(YtdlpUpdateOutcome.Rejected, tag));

            work = Path.Combine(_updates, YtdlpInstall.TempPrefix + Guid.NewGuid().ToString("N"));
            string unpacked = Path.Combine(work, "new"), zip = Path.Combine(work, "download.zip");
            Directory.CreateDirectory(unpacked);
            string release = $"https://github.com/yt-dlp/yt-dlp/releases/download/{tag}/";
            string expected = ExpectedHash(await TextAsync(client, new Uri(release + "SHA2-256SUMS"), cancellationToken).ConfigureAwait(false), _asset);
            string actual = await DownloadAsync(client, new Uri(release + _asset), zip, cancellationToken).ConfigureAwait(false);
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The download doesn't match its published checksum.");
            Unpack(zip, unpacked);
            File.Delete(zip);

            string? says = null, refused = null;
            try { says = (await _version(Path.Combine(unpacked, YtdlpInstall.ExeName), cancellationToken).ConfigureAwait(false)).Trim(); }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { refused = e.Message; }
            if (says != tag)
            {
                refused ??= $"it calls itself {says}";
                File.WriteAllText(rejected, refused);
                return Done(new(YtdlpUpdateOutcome.Rejected, tag, "The new yt-dlp doesn't run on this PC, so Haul keeps the one it has: " + refused));
            }

            string folder = Path.Combine(_updates, tag);
            if (Directory.Exists(folder)) YtdlpInstall.Remove(folder, _updates);   // left without its marker
            await MoveAsync(unpacked, folder, cancellationToken).ConfigureAwait(false);
            // From this file on, Haul uses the new version.
            await YtdlpInstall.WhenIdleAsync(() => File.WriteAllText(Path.Combine(folder, YtdlpInstall.Marker), actual), cancellationToken).ConfigureAwait(false);
            File.Delete(rejected);
            return Done(new(YtdlpUpdateOutcome.Updated, tag));
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested
            && e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OperationCanceledException or HaulException or KeyNotFoundException or InvalidOperationException)
        {
            return new(YtdlpUpdateOutcome.Failed, Message: e.Message);
        }
        finally
        {
            if (work is not null) try { Directory.Delete(work, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    YtdlpUpdateResult Done(YtdlpUpdateResult result)
    {
        File.WriteAllText(CheckedFile, result.Outcome.ToString());
        return result;
    }

    static async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Haul");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new HttpRequestException($"GitHub answered with HTTP {(int)response.StatusCode}.");
    }

    static async Task<string> TextAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await GetAsync(client, url, limit.Token).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
    }

    static async Task<string> LatestTagAsync(HttpClient client, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(await TextAsync(client, LatestRelease, token).ConfigureAwait(false));
        return doc.RootElement.GetProperty("tag_name").GetString() ?? "";
    }

    /// <summary>The hash of exactly this file in a "HASH  NAME" list.</summary>
    internal static string ExpectedHash(string sums, string name)
    {
        foreach (string line in sums.Split('\n'))
        {
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == name && parts[0].Length == 64 && parts[0].All(char.IsAsciiHexDigit)) return parts[0];
        }
        throw new InvalidDataException($"The release has no checksum for {name}.");
    }

    static async Task<string> DownloadAsync(HttpClient client, Uri url, string file, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        using var response = await GetAsync(client, url, limit.Token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        await using var output = File.Create(file);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
        {
            if ((total += read) > MaxDownload) throw new InvalidDataException("The download is far too big.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), limit.Token).ConfigureAwait(false);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Unpacks into <paramref name="target"/>. If any entry points outside it, nothing at all is written. The program is
    /// called yt-dlp.exe whatever the build calls it (yt-dlp_arm64.exe, yt-dlp_x86.exe).
    /// </summary>
    internal static void Unpack(string zip, string target)
    {
        string root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("The archive has far too many files.");
        var plan = new List<(ZipArchiveEntry Entry, string Path)>();
        bool program = false;
        foreach (var entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            string[] parts = name.TrimEnd('/').Split('/');
            if (name.Contains(':') || parts.Any(p => p.Length == 0 || p.Trim(' ', '.').Length == 0)) throw new InvalidDataException("The archive has a file that would land outside its folder.");
            if (name.EndsWith('/')) continue;
            if (parts.Length == 1 && parts[0].StartsWith("yt-dlp", StringComparison.OrdinalIgnoreCase) && parts[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (program) throw new InvalidDataException("The archive has more than one yt-dlp program.");
                program = true;
                parts[0] = YtdlpInstall.ExeName;
            }
            string path = Path.GetFullPath(Path.Combine([target, .. parts]));
            if (!path.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("The archive has a file that would land outside its folder.");
            plan.Add((entry, path));
        }
        if (!program) throw new InvalidDataException("The archive has no yt-dlp program.");
        long total = 0;
        var buffer = new byte[128 * 1024];
        foreach (var (entry, path) in plan)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew);
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if ((total += read) > MaxUnpacked) throw new InvalidDataException("The archive is far too big.");
                output.Write(buffer, 0, read);
            }
        }
    }

    /// <summary>An antivirus may still be reading the new files.</summary>
    static async Task MoveAsync(string from, string to, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { Directory.Move(from, to); return; }
            catch (Exception e) when (attempt < 20 && Directory.Exists(from) && e is IOException or UnauthorizedAccessException) { await Task.Delay(500, token).ConfigureAwait(false); }
        }
    }

    static async Task<string> RunVersionAsync(string exe, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(120));   // the first start of new files is slow while an antivirus reads them
        var result = await new ChildProcess(exe, ["--ignore-config", "--version"]) { IsTrial = true }.RunAsync(cancellationToken: limit.Token).ConfigureAwait(false);
        limit.Token.ThrowIfCancellationRequested();
        return result.ExitCode == 0 ? result.Stdout : throw HaulException.Tool(MediaDownload.CleanError(result.Stderr) ?? $"exit code {result.ExitCode}");
    }
}
