using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Haul.Core.Tests;

/// <summary>
/// Runs one of the network test servers in windows/tests (ftpserver.py, proxyserver.py, netserver.py) on a free
/// local port. Python as in <see cref="RangeServer"/>.
/// </summary>
public sealed class PyServer : IDisposable
{
    readonly Process _process;
    public int Port { get; }
    public string? LogPath { get; }

    public PyServer(string script, IEnumerable<string> arguments, bool withLog = true)
    {
        Port = FreePort();
        if (withLog) LogPath = Path.Combine(Path.GetTempPath(), $"haul-{Path.GetFileNameWithoutExtension(script)}-{Guid.NewGuid():N}.log");
        string python = Environment.GetEnvironmentVariable("HAUL_PYTHON") ?? (OperatingSystem.IsWindows() ? "python" : "python3");
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-I");
        info.ArgumentList.Add(ScriptPath(script));
        foreach (var a in arguments) info.ArgumentList.Add(a);
        info.ArgumentList.Add("--port");
        info.ArgumentList.Add(Port.ToString());
        if (LogPath is not null) { info.ArgumentList.Add("--log"); info.ArgumentList.Add(LogPath); }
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
                break;
            }
            catch (SocketException) when (deadline.Elapsed < TimeSpan.FromSeconds(15) && !_process.HasExited)
            {
                Thread.Sleep(100);
            }
        }
        // The readiness probe itself shows up as a connection; start the log clean.
        Thread.Sleep(100);
        if (LogPath is not null) File.WriteAllText(LogPath, "");
    }

    /// <summary>windows/tests/&lt;script&gt;, found from this source file's location (tests run from the checkout).</summary>
    static string ScriptPath(string script, [CallerFilePath] string here = "")
    {
        string fromSource = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", script));
        if (File.Exists(fromSource)) return fromSource;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "windows", "tests", script);
            if (File.Exists(candidate)) return candidate;
            candidate = Path.Combine(dir.FullName, "tests", script);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(script);
    }

    public string[] LogLines() =>
        LogPath is not null && File.Exists(LogPath)
            ? File.ReadAllLines(LogPath).Where(l => l.Length > 0).ToArray()
            : [];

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
        try { if (LogPath is not null) File.Delete(LogPath); } catch (Exception) { }
    }
}

internal static class TestCertificate
{
    /// <summary>Writes a self-signed certificate for 127.0.0.1 as PEM files (for the FTPS test server).</summary>
    public static (string Cert, string Key) WritePem(string folder)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        string certPath = Path.Combine(folder, "cert.pem");
        string keyPath = Path.Combine(folder, "key.pem");
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        return (certPath, keyPath);
    }
}
