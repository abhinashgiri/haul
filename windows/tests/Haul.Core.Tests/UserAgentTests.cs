using System.Net;
using System.Net.Sockets;
using System.Text;
using Haul.Core.App;

namespace Haul.Core.Tests;

/// <summary>Servers that hang up on browsers but answer download programs.</summary>
public sealed class UserAgentTests : NetTestBase
{
    static readonly Dictionary<string, string> Browser = new() { ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0) Chrome/143" };

    /// <summary>Answers ranges of Data, but closes the connection unanswered when the user agent starts with Mozilla.</summary>
    sealed class PickyServer : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public readonly byte[] Data = new byte[1_500_000];
        public readonly List<(string Agent, string Range)> Seen = [];
        public IEnumerable<string> Agents => Seen.Select(s => s.Agent);
        public readonly bool Reset, Everyone;
        public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/f.bin");
        public PickyServer(bool reset, bool everyone = false)
        {
            (Reset, Everyone) = (reset, everyone);
            new Random(5).NextBytes(Data);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try { while (true) { var c = await _listener.AcceptTcpClientAsync(); _ = Task.Run(() => Serve(c)); } }
                catch (Exception) { }
            });
        }
        void Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    while (true)
                    {
                        string agent = "", range = "";
                        string? line = reader.ReadLine();
                        if (line is null) return;
                        while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                        {
                            if (line.StartsWith("User-Agent: ")) agent = line[12..];
                            if (line.StartsWith("Range: bytes=")) range = line[13..];
                        }
                        lock (Seen) Seen.Add((agent, range));
                        if (Everyone || agent.StartsWith("Mozilla"))
                        {
                            if (Reset) client.Client.LingerState = new LingerOption(true, 0);
                            return;
                        }
                        var p = range.Split('-');
                        int from = int.Parse(p[0]), to = int.Parse(p[1]);
                        stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{to}/{Data.Length}\r\nContent-Length: {to - from + 1}\r\n\r\n"));
                        stream.Write(Data, from, to - from + 1);
                    }
                }
            }
            catch (Exception) { }
        }
        public void Dispose() => _listener.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsksAgainUnderItsOwnNameWhenTheServerHangsUp(bool reset)
    {
        using var server = new PickyServer(reset);
        Assert.Equal(Http.DefaultUserAgent, (await Prober.ProbeAsync(server.Url, Browser)).UserAgent);
        var saved = await new SegmentedDownload(server.Url, Path.Combine(Files.Out, "f.bin"),
            new SegmentedDownload.Options { Connections = 2, Adaptive = false, Headers = Browser }).RunAsync();
        Assert.Equal(server.Data, File.ReadAllBytes(saved));
        // Only the probes tried the browser's name (.NET itself repeats a request that got no answer), never the download.
        Assert.All(server.Seen.Where(s => s.Agent.StartsWith("Mozilla")), s => Assert.Equal("0-0", s.Range));
    }

    [Fact]
    public async Task AChosenUserAgentIsNeverSwapped()
    {
        using var server = new PickyServer(reset: false);
        Configure(s => s.UserAgent = "Mozilla/5.0 chosen");
        await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(server.Url));
        Assert.All(server.Agents, a => Assert.Equal("Mozilla/5.0 chosen", a));
    }

    [Fact]
    public async Task AServerThatHangsUpOnEveryoneStillFails()
    {
        using var server = new PickyServer(reset: false, everyone: true);
        await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(server.Url, Browser));
    }
}
