using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Haul.Core.Tests;

/// <summary>
/// Runs windows/tests/grabber/siteserver.py over windows/tests/grabber/site on a free local port.
/// The files are found by walking up from the test binaries (no copy into the output folder needed).
/// </summary>
public sealed class SiteServer : IDisposable
{
    readonly Process _process;
    public int Port { get; }

    /// <summary>The test site.</summary>
    public SiteServer(params string[] extraArgs) : this(null, extraArgs) { }

    /// <summary>Serves another folder instead of the test site (no made-up files).</summary>
    public static SiteServer ForFolder(string root) => new(root, []);

    SiteServer(string? root, string[] extraArgs)
    {
        string folder = GrabberFolder();
        if (root is not null) extraArgs = ["--sizes", Path.Combine(root, "no-sizes.txt"), .. extraArgs];
        Port = FreePort();
        string python = Environment.GetEnvironmentVariable("HAUL_PYTHON") ?? (OperatingSystem.IsWindows() ? "python" : "python3");
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in (string[])["-I", Path.Combine(folder, "siteserver.py"), root ?? Path.Combine(folder, "site"), "--port", Port.ToString(), .. extraArgs])
            info.ArgumentList.Add(a);
        _process = Process.Start(info) ?? throw new InvalidOperationException("could not start python");
        _process.OutputDataReceived += (_, _) => { };
        _process.ErrorDataReceived += (_, _) => { };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var probe = new TcpClient();
                probe.Connect(IPAddress.Loopback, Port);
                return;
            }
            catch (SocketException) when (clock.Elapsed < TimeSpan.FromSeconds(15) && !_process.HasExited)
            {
                Thread.Sleep(100);
            }
        }
    }

    public static string GrabberFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "grabber");
            if (File.Exists(Path.Combine(candidate, "siteserver.py"))) return candidate;
            candidate = Path.Combine(dir.FullName, "tests", "grabber");
            if (File.Exists(Path.Combine(candidate, "siteserver.py"))) return candidate;
        }
        throw new InvalidOperationException("windows/tests/grabber/siteserver.py not found above " + AppContext.BaseDirectory);
    }

    public Uri Url(string path = "") => new($"http://127.0.0.1:{Port}/{path}");
    /// <summary>Same server, another site name (the grabber treats localhost and 127.0.0.1 as different sites).</summary>
    public Uri OtherSiteUrl(string path = "") => new($"http://localhost:{Port}/{path}");

    public string[] Log()
    {
        using var client = new HttpClient();
        return client.GetStringAsync(Url("__log")).Result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    public int MaxConcurrent()
    {
        using var client = new HttpClient();
        string json = client.GetStringAsync(Url("__stats")).Result;
        return System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("max_concurrent").GetInt32();
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public void Dispose()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch (Exception) { }
        _process.Dispose();
    }
}
