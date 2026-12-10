using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Haul.Core.Tests;

/// <summary>
/// Runs Tests/rangeserver.py (the Mac engine's test server) on a free local port.
/// Python: HAUL_PYTHON if set, else "python" on Windows and "python3" elsewhere.
/// </summary>
public sealed class RangeServer : IDisposable
{
    readonly Process _process;
    public int Port { get; }
    public string Folder { get; }

    public RangeServer(string folder, params string[] extraArgs)
    {
        Folder = folder;
        Port = FreePort();
        string python = Environment.GetEnvironmentVariable("HAUL_PYTHON") ?? (OperatingSystem.IsWindows() ? "python" : "python3");
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in (string[])["-I", Path.Combine(AppContext.BaseDirectory, "rangeserver.py"), folder, "--port", Port.ToString(), .. extraArgs])
            info.ArgumentList.Add(a);
        _process = Process.Start(info) ?? throw new InvalidOperationException("could not start python");
        _process.OutputDataReceived += (_, _) => { };
        _process.ErrorDataReceived += (_, _) => { };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var probe = new TcpClient();
                probe.Connect(IPAddress.Loopback, Port);
                return;
            }
            catch (SocketException) when (deadline.Elapsed < TimeSpan.FromSeconds(15) && !_process.HasExited)
            {
                Thread.Sleep(100);
            }
        }
    }

    public Uri Url(string name) => new($"http://127.0.0.1:{Port}/{name}");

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

/// <summary>A temp folder with test files, removed afterwards.</summary>
public sealed class TestFiles : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "haul-tests-" + Guid.NewGuid().ToString("N")[..8]);
    public string Served => Path.Combine(Root, "served");
    public string Out => Path.Combine(Root, "out");

    public TestFiles()
    {
        Directory.CreateDirectory(Served);
        Directory.CreateDirectory(Out);
    }

    public string Make(string name, int size, int seed = 7)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        string path = Path.Combine(Served, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static string Sha(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (Exception) { }
    }
}
