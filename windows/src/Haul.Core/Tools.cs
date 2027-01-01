using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Haul.Core;

/// <summary>
/// Finds the helper programs Haul relies on (yt-dlp, ffmpeg, ffprobe, QuickJS as "qjs", Deno). Mirrors Tools.swift.
///
/// Search order: <c>HAUL_TOOLS_DIR</c> (tests), Haul's own updatable copy in <c>%LOCALAPPDATA%\Haul\bin</c>, the
/// <c>tools</c> folder installed next to haul.exe / Haul.exe, then the system PATH (skipped when
/// <c>HAUL_BUNDLED_ONLY=1</c>, which simulates a PC that has only Haul installed).
/// yt-dlp is different: the newest of the shipped and the updated unpacked ones, see <see cref="YtdlpInstall"/>.
/// </summary>
public static class Tools
{
    public static string SupportDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Haul");

    public static string BinDirectory => Path.Combine(SupportDirectory, "bin");

    public static string BundledDirectory => Path.Combine(AppContext.BaseDirectory, "tools");

    static bool BundledOnly => Environment.GetEnvironmentVariable("HAUL_BUNDLED_ONLY") == "1";

    static IEnumerable<string> SearchDirectories()
    {
        if (Environment.GetEnvironmentVariable("HAUL_TOOLS_DIR") is { Length: > 0 } custom) yield return custom;
        yield return BinDirectory;
        yield return BundledDirectory;
        if (BundledOnly) yield break;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return dir.Trim('"');
        if (!OperatingSystem.IsWindows())
        {
            yield return "/opt/homebrew/bin";
            yield return "/usr/local/bin";
        }
    }

    /// <summary>Full path of a helper ("yt-dlp", "ffmpeg", …), or null. ".exe" is added on Windows.</summary>
    public static string? Find(string name)
    {
        if (name == "yt-dlp" && FindYtdlp() is { } ytdlp) return ytdlp;
        string file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (string dir in SearchDirectories())
        {
            string path = Path.Combine(dir, file);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>
    /// The unpacked yt-dlp. A one-file yt-dlp.exe (what Haul 0.1.1 left in <see cref="BinDirectory"/>) is slow to start,
    /// so it is used only when there is no unpacked one; except in HAUL_TOOLS_DIR, which always decides.
    /// </summary>
    static string? FindYtdlp()
    {
        if (Environment.GetEnvironmentVariable("HAUL_TOOLS_DIR") is { Length: > 0 } custom)
        {
            if (YtdlpInstall.Unpacked(custom) is { } chosen) return chosen;
            if (File.Exists(Path.Combine(custom, YtdlpInstall.ExeName))) return null;   // found by the usual search
        }
        return YtdlpInstall.Newest(YtdlpInstall.UpdatesDirectory, YtdlpInstall.BundledFolder);
    }

    public static string Require(string name)
    {
        if (Find(name) is { } path) return path;
        var problem = new HelperProblem(name, HelperCause.Missing);
        HelperMonitor.Shared.Report(null, problem);
        throw problem.ToException();
    }

    /// <summary>
    /// Haul's addition to yt-dlp (repo folder YtDlpPlugin), which remembers YouTube's prepared player script so that only
    /// the first lookup after YouTube changes it is slow. HAUL_YTDLP_PLUGIN gives another folder (trying a build).
    /// </summary>
    internal static string? YtdlpPlugin
    {
        get
        {
            string folder = Environment.GetEnvironmentVariable("HAUL_YTDLP_PLUGIN") is { Length: > 0 } other
                ? other : Path.Combine(AppContext.BaseDirectory, "YtDlpPlugin");
            return Directory.Exists(Path.Combine(folder, "haul")) ? folder : null;
        }
    }

    /// <summary>The prepared player scripts. In %LOCALAPPDATA%, which other users of the PC can't read or write.</summary>
    internal static string PlayerCache => Path.Combine(SupportDirectory, "player-cache");

    /// <summary>
    /// Options every yt-dlp run gets. YouTube needs a JavaScript engine: Haul ships QuickJS, which its plugin uses.
    /// Without the plugin Deno goes first when it is installed (yt-dlp's own preference); with it Deno is only the
    /// reserve. ffmpeg is the bundled one.
    /// </summary>
    public static List<string> YtdlpBaseArguments()
    {
        var args = new List<string>();
        bool hasDeno = Find("deno") is not null;
        if (Find("qjs") is { } qjs)
        {
            string? plugin = YtdlpPlugin;
            if (!hasDeno) args.Add("--no-js-runtimes");
            if (!hasDeno || plugin is not null) args.AddRange(["--js-runtimes", $"quickjs:{qjs}"]);
            if (plugin is not null) args.AddRange(["--plugin-dirs", plugin]);
        }
        if (Find("ffmpeg") is { } ffmpeg)
            args.AddRange(["--ffmpeg-location", Path.GetDirectoryName(ffmpeg)!]);
        // Proxy settings (Settings › Network), so video lookups go the same way as downloads.
        args.AddRange(Http.YtdlpNetworkArguments());
        return args;
    }

    /// <summary>PATH and encoding for helpers, so yt-dlp finds ffmpeg next to it and non-English titles survive.</summary>
    internal static void PrepareEnvironment(IDictionary<string, string?> env)
    {
        var dirs = new List<string>();
        if (Environment.GetEnvironmentVariable("HAUL_TOOLS_DIR") is { Length: > 0 } custom) dirs.Add(custom);
        dirs.Add(BinDirectory);
        dirs.Add(BundledDirectory);
        if (BundledOnly)
            dirs.Add(OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/usr/bin:/bin");
        else
            dirs.Add(Environment.GetEnvironmentVariable("PATH") ?? "");
        env["PATH"] = string.Join(Path.PathSeparator, dirs);
        env["HAUL_PLAYER_CACHE"] = PlayerCache;
        env["PYTHONIOENCODING"] = "utf-8";
        env["PYTHONUTF8"] = "1";
    }
}

/// <summary>
/// Runs a helper program without a console window and reads its output while it runs (so large output can't
/// block it). On Windows every helper is put in a job object that closes with Haul, so helpers never outlive it.
/// </summary>
public sealed class ChildProcess
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr);

    readonly ProcessStartInfo _start;
    readonly object _lock = new();
    readonly string? _input;
    Process? _process;
    bool _terminated;

    /// <summary>Trying out a new version: a failure is the updater's business, not a problem to show.</summary>
    internal bool IsTrial { get; init; }

    /// <param name="input">Text for the program's standard input (for what must not be on a command line or disk).</param>
    public ChildProcess(string executable, IEnumerable<string> arguments, string? input = null)
    {
        _input = input;
        _start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (string a in arguments) _start.ArgumentList.Add(a);
        Tools.PrepareEnvironment(_start.Environment);
    }

    /// <summary>Stops the helper and everything it started (yt-dlp runs ffmpeg itself).</summary>
    public void Terminate()
    {
        lock (_lock)
        {
            _terminated = true;
            try { if (_process is { HasExited: false } p) p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    /// <summary>
    /// <paramref name="onLine"/> receives stdout line by line, for progress parsing. Throws a <see cref="HaulException"/>
    /// with a <see cref="HelperProblem"/> when Windows, an antivirus or a missing file kept the helper from running.
    /// </summary>
    public async Task<Result> RunAsync(Action<string>? onLine = null, CancellationToken cancellationToken = default)
    {
        var process = new Process { StartInfo = _start };
        using var inUse = !IsTrial && YtdlpInstall.IsYtdlp(_start.FileName) ? YtdlpInstall.Enter() : null;
        try
        {
            lock (_lock)
            {
                if (_terminated) return new Result(-1, "", "terminated");
                process.Start();
                _process = process;
                JobObject.Add(process);
            }
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw Problem(HelperProblem.FromStartError(_start.FileName, e.NativeErrorCode, new System.ComponentModel.Win32Exception(e.NativeErrorCode).Message));
        }
        using var registration = cancellationToken.Register(Terminate);
        // Written while the output is read, so neither side can block the other.
        var stdinTask = Task.Run(async () =>
        {
            try
            {
                if (_input is not null) await process.StandardInput.WriteAsync(_input).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* it ended without reading */ }
        }, CancellationToken.None);

        var stdout = new StringBuilder();
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var buffer = new char[16 * 1024];
        var line = new StringBuilder();
        int read;
        while ((read = await process.StandardOutput.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
        {
            stdout.Append(buffer, 0, read);
            if (onLine is null) continue;
            for (int i = 0; i < read; i++)
            {
                char c = buffer[i];
                if (c is '\n' or '\r')
                {
                    if (line.Length > 0) onLine(line.ToString());
                    line.Clear();
                }
                else line.Append(c);
            }
        }
        if (onLine is not null && line.Length > 0) onLine(line.ToString());
        string stderr = await stderrTask.ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await stdinTask.ConfigureAwait(false);
        lock (_lock) _process = null;
        var result = new Result(process.ExitCode, stdout.ToString(), stderr);
        process.Dispose();
        bool stopped;
        lock (_lock) stopped = _terminated;
        if (!stopped && HelperProblem.FromRun(_start.FileName, result) is { } problem) throw Problem(problem);
        if (!stopped && !IsTrial && result.ExitCode == 0) HelperMonitor.Shared.ReportWorking(_start.FileName);
        return result;
    }

    HaulException Problem(HelperProblem problem)
    {
        if (!IsTrial) HelperMonitor.Shared.Report(_start.FileName, problem);
        return problem.ToException();
    }
}

/// <summary>Windows job object with "kill on close": when Haul exits or crashes, its helpers stop too.</summary>
internal static partial class JobObject
{
    static readonly Lazy<IntPtr> Handle = new(Create);

    internal static void Add(Process process)
    {
        if (!OperatingSystem.IsWindows() || Handle.Value == IntPtr.Zero) return;
        try { AssignProcessToJobObject(Handle.Value, process.Handle); }
        catch (InvalidOperationException) { } // already exited
    }

    static IntPtr Create()
    {
        if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
        IntPtr job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new ExtendedLimitInformation { BasicLimitInformation = { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            return IntPtr.Zero;
        return job; // kept open for the life of the process; Windows closes it (and the helpers) on exit
    }

    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimitInformationStruct
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimitInformation
    {
        public BasicLimitInformationStruct BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
