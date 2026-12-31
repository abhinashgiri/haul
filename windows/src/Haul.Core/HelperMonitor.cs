using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haul.Core;

public enum HelperState
{
    Working,
    Problem,
    /// <summary>The check didn't finish in time (a very busy PC): not reported as a problem.</summary>
    Unsure,
}

/// <summary>What is known about one helper program. Saved in helpers.json by the app.</summary>
public sealed record HelperStatus
{
    public required string Name { get; init; }
    public required HelperState State { get; init; }
    public string? Path { get; init; }
    public string? Version { get; init; }
    public HelperProblem? Problem { get; init; }
    public DateTimeOffset CheckedAt { get; init; }
    /// <summary>Size and date of the file that was checked (and of the parts in its _internal folder), to notice when it is replaced.</summary>
    public string? Stamp { get; init; }
}

/// <summary>
/// Knows whether each helper program can run: starts it once with a harmless argument that never touches the network,
/// and learns from every real run (<see cref="ChildProcess"/> reports here). The app shows the result; downloads ask
/// before starting work that would be wasted.
/// </summary>
public sealed class HelperMonitor
{
    /// <summary>Cheapest first; yt-dlp unpacks itself on every start, so it takes a second or two.</summary>
    public static readonly string[] Names = ["ffmpeg", "ffprobe", "qjs", "yt-dlp"];

    public static HelperMonitor Shared { get; } = new();

    /// <summary>A working yt-dlp isn't started again only for the check within this time (the others take milliseconds).</summary>
    static readonly TimeSpan YtdlpFresh = TimeSpan.FromDays(1);
    static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);

    public delegate Task<ChildProcess.Result> Runner(string path, string[] arguments, CancellationToken cancellationToken);

    readonly Func<string, string?> _find;
    readonly Runner _run;
    readonly TimeSpan _timeout;
    readonly object _lock = new();
    readonly Dictionary<string, HelperStatus> _status = [];

    /// <summary>Something changed (raised on any thread).</summary>
    public event Action? Changed;

    public HelperMonitor(Func<string, string?>? find = null, Runner? run = null, TimeSpan? timeout = null)
    {
        _find = find ?? Tools.Find;
        _run = run ?? ((path, args, token) => new ChildProcess(path, args).RunAsync(cancellationToken: token));
        _timeout = timeout ?? TimeSpan.FromSeconds(60);
    }

    /// <summary>Everything known so far, in a fixed order (empty before the first check).</summary>
    public IReadOnlyList<HelperStatus> Statuses
    {
        get { lock (_lock) return [.. Names.Where(_status.ContainsKey).Select(n => _status[n])]; }
    }

    public IReadOnlyList<HelperProblem> Problems => [.. Statuses.Select(s => s.Problem).OfType<HelperProblem>()];

    static string[] Arguments(string name) => name switch
    {
        "yt-dlp" => ["--ignore-config", "--version"],
        "qjs" => ["-e", "0"],
        _ => ["-version"],
    };

    /// <summary>Checks every helper, one after the other. <paramref name="force"/>: also those known to work.</summary>
    public async Task CheckAllAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        foreach (string name in Names) await CheckAsync(name, force, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HelperStatus> CheckAsync(string name, bool force = false, CancellationToken cancellationToken = default)
    {
        string? path = _find(name);
        if (path is null) return Set(new HelperStatus { Name = name, State = HelperState.Problem, Problem = new(name, HelperCause.Missing), CheckedAt = DateTimeOffset.Now });
        string? stamp = StampOf(path);
        lock (_lock)
        {
            if (!force && _status.TryGetValue(name, out var known) && known.State == HelperState.Working && known.Path == path && known.Stamp == stamp
                && DateTimeOffset.Now - known.CheckedAt is { } age && age >= TimeSpan.Zero && age < (name == "yt-dlp" ? YtdlpFresh : Fresh))
                return known;
        }
        var status = new HelperStatus { Name = name, State = HelperState.Working, Path = path, Stamp = stamp };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            var result = await _run(path, Arguments(name), limit.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested) status = status with { State = HelperState.Unsure };
            else if (HelperProblem.FromRun(path, result) is { } problem) status = status with { State = HelperState.Problem, Problem = problem };
            else if (name == "yt-dlp" && result.ExitCode != 0)
                status = status with { State = HelperState.Problem, Problem = new(name, HelperCause.Broken, Code: result.ExitCode, Detail: MediaDownload.CleanError(result.Stderr) ?? $"exit code {result.ExitCode}") };
            else status = status with { Version = VersionIn(name, result.Stdout) };
        }
        catch (HaulException e) when (HelperProblem.In(e) is { } problem)
        {
            status = status with { State = HelperState.Problem, Problem = problem };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            status = status with { State = HelperState.Unsure };
        }
        // An updated yt-dlp that stopped working: the one that came with Haul may still run.
        if (name == "yt-dlp" && status.Problem is { } broken && YtdlpInstall.Reject(path, broken.Reason))
            return await CheckAsync(name, force: true, cancellationToken).ConfigureAwait(false);
        return Set(status with { CheckedAt = DateTimeOffset.Now });
    }

    /// <summary>Before work that would be wasted without it: throws the plain message if the helper can't run.</summary>
    public async Task RequireAsync(string name, CancellationToken cancellationToken = default)
    {
        if ((await CheckAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false)).Problem is { } problem) throw problem.ToException();
    }

    /// <summary>
    /// yt-dlp failed and said <paramref name="message"/>. It starts other helpers itself and hides why they didn't run,
    /// so ask Windows directly and add what is found.
    /// </summary>
    public async Task<HaulException> ExplainAsync(string message, params string[] helpers)
    {
        foreach (string name in helpers)
            if ((await CheckAsync(name, force: true).ConfigureAwait(false)).Problem is { } problem)
                return new HaulException(HaulErrorKind.Tool, $"{message.TrimEnd('.', ' ')}. Also: {problem.Message}", inner: new HelperProblemException(problem));
        return HaulException.Tool(message);
    }

    /// <summary>A real run was refused (called by <see cref="ChildProcess"/>).</summary>
    internal void Report(string? path, HelperProblem problem)
    {
        if (problem.Helper == "yt-dlp") YtdlpInstall.Reject(path, problem.Reason);   // the next try uses the previous one
        if (Names.Contains(problem.Helper))
            Set(new HelperStatus { Name = problem.Helper, State = HelperState.Problem, Path = path, Problem = problem, CheckedAt = DateTimeOffset.Now });
    }

    /// <summary>A real run worked: whatever was wrong before is over.</summary>
    internal void ReportWorking(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        lock (_lock) if (!_status.TryGetValue(name, out var known) || known.State != HelperState.Problem) return;
        Set(new HelperStatus { Name = name, State = HelperState.Working, Path = path, Stamp = StampOf(path), CheckedAt = DateTimeOffset.Now });
    }

    HelperStatus Set(HelperStatus status)
    {
        bool changed;
        lock (_lock)
        {
            _status.TryGetValue(status.Name, out var before);
            changed = before is null || before.State != status.State || before.Problem != status.Problem || before.Version != status.Version || before.Path != status.Path;
            _status[status.Name] = status;
        }
        if (changed) Changed?.Invoke();
        return status;
    }

    static string? StampOf(string path)
    {
        try
        {
            var f = new FileInfo(path);
            if (!f.Exists) return null;
            string stamp = $"{f.Length}-{f.LastWriteTimeUtc.Ticks}";
            // The unpacked yt-dlp has its parts here: one removed by an antivirus must be noticed too.
            var parts = new DirectoryInfo(Path.Combine(f.DirectoryName!, "_internal"));
            if (f.Name.StartsWith("yt-dlp", StringComparison.OrdinalIgnoreCase) && parts.Exists)
            {
                long count = 0, size = 0;
                foreach (var p in parts.EnumerateFiles("*", SearchOption.AllDirectories)) { count++; size += p.Length; }
                stamp += $"-{count}-{size}";
            }
            return stamp;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>"ffmpeg version 8.1.4 Copyright…" → "8.1.4"; yt-dlp prints only its version.</summary>
    static string? VersionIn(string name, string stdout)
    {
        if (name == "qjs") return null;
        string line = stdout.Split('\n')[0].Trim();
        string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length >= 3 && words[1] == "version" ? words[2] : words.Length == 1 ? words[0] : null;
    }

    // Saved state

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Remembers the last results, so a yt-dlp that worked today isn't started again only for the check.</summary>
    public void Load(string file)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<List<HelperStatus>>(File.ReadAllText(file), Json) ?? [];
            lock (_lock)
                foreach (var s in saved)
                    if (s is not null && Names.Contains(s.Name)) _status.TryAdd(s.Name, s);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { /* checked afresh */ }
    }

    public void Save(string file)
    {
        try
        {
            string temp = file + ".new";
            File.WriteAllText(temp, JsonSerializer.Serialize(Statuses, Json));
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only a cache; the window still shows it */ }
    }
}
