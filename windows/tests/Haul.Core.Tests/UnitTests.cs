using System.Text.Json;

namespace Haul.Core.Tests;

public class SplittingTests
{
    [Fact]
    public void SplitsEvenlyAndCoversEveryByte()
    {
        var parts = SegmentedDownload.Split(10_000_003, 8, 512 * 1024);
        Assert.Equal(8, parts.Count);
        Assert.Equal(0, parts[0].Start);
        Assert.Equal(10_000_002, parts[^1].End);
        for (int i = 1; i < parts.Count; i++) Assert.Equal(parts[i - 1].End + 1, parts[i].Start);
    }

    [Fact]
    public void SmallFilesGetFewerParts()
    {
        Assert.Single(SegmentedDownload.Split(1000, 8, 512 * 1024));
        Assert.Equal(3, SegmentedDownload.Split(3 * 512 * 1024 + 5, 8, 512 * 1024).Count);
    }

    [Fact]
    public void ResplitTakesBackHalfOfLargestRemaining()
    {
        var segments = new List<Segment> { new(0, 9_999_999, 1_000_000), new(10_000_000, 19_999_999, 9_000_000) };
        int? added = SegmentedDownload.SplitLargest(segments, [0, 1], 512 * 1024);
        Assert.Equal(2, added);
        // Segment 0 had 9,000,000 left from byte 1,000,000: cut at 1,000,000 + 4,500,000.
        Assert.Equal(5_499_999, segments[0].End);
        Assert.Equal(5_500_000, segments[2].Start);
        Assert.Equal(9_999_999, segments[2].End);
    }

    [Fact]
    public void ResplitRefusesTinyRanges()
    {
        var segments = new List<Segment> { new(0, 999_999, 0) };
        Assert.Null(SegmentedDownload.SplitLargest(segments, [0], 512 * 1024));
    }
}

public class ParsingTests
{
    [Theory]
    [InlineData("bytes 0-0/12345", 12345L)]
    [InlineData("bytes 0-0/*", null)]
    [InlineData("garbage", null)]
    public void ContentRangeTotal(string value, long? expected) => Assert.Equal(expected, Http.ParseContentRangeTotal(value));

    [Theory]
    [InlineData("bytes 1000-1999/12345", 1000L)]
    [InlineData(" bytes 0-0/1 ", 0L)]
    [InlineData("bytes */100", null)]
    public void ContentRangeStart(string value, long? expected) => Assert.Equal(expected, Http.ParseContentRangeStart(value));

    [Theory]
    [InlineData("attachment; filename*=UTF-8''na%C3%AFve%20file.txt", "naïve file.txt")]
    [InlineData("attachment; filename=my file.zip", "my file.zip")]
    [InlineData("attachment; filename=\"quoted name.pdf\"", "quoted name.pdf")]
    [InlineData("inline", null)]
    public void DispositionFallback(string header, string? expected) => Assert.Equal(expected, Prober.DispositionFilename(header));

    [Theory]
    [InlineData("http://x.test/files/report%20final.pdf?x=1", "report final.pdf")]
    [InlineData("http://x.test/dir/", "dir")]
    [InlineData("http://x.test/", "")]
    public void LastPathComponent(string url, string expected) => Assert.Equal(expected, Prober.LastPathComponent(new Uri(url)));
}

public class FileNameTests
{
    [Theory]
    [InlineData("a<b>c:d\"e/f\\g|h?i*j.txt", "a_b_c_d_e_f_g_h_i_j.txt")]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("Lpt1.log", "_Lpt1.log")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("...hidden", "hidden")]
    [InlineData("  name.  ", "name")]
    [InlineData("", "download")]
    [InlineData("tab\there", "tab_here")]
    [InlineData("Vidéo 日本語.mp4", "Vidéo 日本語.mp4")]
    public void Sanitize(string input, string expected) => Assert.Equal(expected, FileNames.Sanitize(input));

    [Fact]
    public void LongNamesKeepTheirExtension()
    {
        string name = FileNames.Sanitize(new string('x', 400) + ".mp4");
        Assert.Equal(240, name.Length);
        Assert.EndsWith(".mp4", name);
    }

    [Fact]
    public void UniqueAddsNumbers()
    {
        using var files = new TestFiles();
        string path = Path.Combine(files.Out, "file.zip");
        Assert.Equal(path, FileNames.Unique(path));
        File.WriteAllText(path, "");
        Assert.Equal(Path.Combine(files.Out, "file (1).zip"), FileNames.Unique(path));
        File.WriteAllText(Path.Combine(files.Out, "file (1).zip"), "");
        Assert.Equal(Path.Combine(files.Out, "file (2).zip"), FileNames.Unique(path));
    }
}

public class FormatTests
{
    [Theory]
    [InlineData("5M", 5_000_000L)]
    [InlineData("500K", 500_000L)]
    [InlineData("2.5MB", 2_500_000L)]
    [InlineData("1000", 1000L)]
    [InlineData("1MiB", 1_000_000L)]
    [InlineData("abc", null)]
    public void ParseSize(string text, long? expected) => Assert.Equal(expected, Format.ParseSize(text));

    [Theory]
    [InlineData(999L, "999 B")]
    [InlineData(1_500L, "1.50 KB")]
    [InlineData(25_300_000L, "25.3 MB")]
    [InlineData(321_000_000L, "321 MB")]
    public void Bytes(long value, string expected) => Assert.Equal(expected, Format.Bytes(value));

    [Fact]
    public void Duration()
    {
        Assert.Equal("1:05", Format.Duration(65));
        Assert.Equal("1:00:01", Format.Duration(3601));
        Assert.Equal("--:--", Format.Duration(double.PositiveInfinity));
    }
}

public class StateFileTests
{
    [Fact]
    public void ReadsTheMacAppsStateFile()
    {
        // As written by the Mac app's JSONEncoder (escaped slashes, Int64.max for an unknown end).
        const string mac = """
        {"version":1,"url":"http:\/\/127.0.0.1:8765\/big.bin","size":20000000,"etag":"\"5f-1312d00\"",
         "segments":[{"start":0,"end":9999999,"received":5000000},{"start":10000000,"end":9223372036854775807,"received":0}]}
        """;
        var state = JsonSerializer.Deserialize(mac, StateJson.Default.PersistedState)!;
        Assert.Equal("http://127.0.0.1:8765/big.bin", state.Url);
        Assert.Equal(20_000_000, state.Size);
        Assert.Equal("\"5f-1312d00\"", state.ETag);
        Assert.Null(state.Key);
        Assert.Equal(5_000_000, state.Segments[0].Received);
        Assert.Equal(long.MaxValue, state.Segments[1].End);
    }

    [Fact]
    public void WritesSameFieldNamesAndSkipsMissingOnes()
    {
        var state = new PersistedState { Url = "http://x.test/a", Size = 10, Segments = [new Segment(0, 9, 3)] };
        string json = JsonSerializer.Serialize(state, StateJson.Default.PersistedState);
        Assert.Equal("""{"version":1,"url":"http://x.test/a","size":10,"segments":[{"start":0,"end":9,"received":3}]}""", json);
    }
}

public class LimitTests
{
    [Fact]
    public void SpeedLimiterAsksToWaitWhenOverTheRate()
    {
        var limiter = new SpeedLimiter(1_000_000);
        Assert.True(limiter.Consume(10) <= TimeSpan.FromMilliseconds(1));
        var wait = limiter.Consume(2_000_000);
        Assert.InRange(wait.TotalSeconds, 1.5, 2.5);
        limiter.BytesPerSecond = 0;
        Assert.Equal(TimeSpan.Zero, limiter.Consume(10_000_000));
    }

    [Fact]
    public void ConnectionGateCapsPerHostButAlwaysAllowsAFirstConnection()
    {
        var gate = new ConnectionGate(2);
        Assert.True(gate.Acquire("A.test", force: false));
        Assert.True(gate.Acquire("a.test", force: false));
        Assert.False(gate.Acquire("a.test", force: false));
        Assert.True(gate.Acquire("a.test", force: true));
        Assert.Equal(3, gate.InUse("a.test"));
        Assert.True(gate.Acquire("b.test", force: false));
        gate.Release("a.test"); gate.Release("a.test");
        // One still open, limit 2: one more fits, the next doesn't.
        Assert.True(gate.Acquire("a.test", force: false));
        Assert.False(gate.Acquire("a.test", force: false));
    }
}

public class HappyEyeballsTests
{
    static System.Net.IPAddress A(string s) => System.Net.IPAddress.Parse(s);

    [Fact]
    public void AlternatesAddressFamiliesStartingWithTheFirst()
    {
        if (!System.Net.Sockets.Socket.OSSupportsIPv6) return;
        var order = HappyEyeballs.Interleave([A("2001:db8::1"), A("2001:db8::2"), A("192.0.2.1"), A("192.0.2.2"), A("192.0.2.3")]);
        Assert.Equal(["2001:db8::1", "192.0.2.1", "2001:db8::2", "192.0.2.2", "192.0.2.3"], order.Select(a => a.ToString()));
    }

    [Fact]
    public async Task ADeadAddressDoesNotHoldUpTheNextOne()
    {
        // 192.0.2.1 is reserved for documentation: it never answers (or fails at once, depending on the network).
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var socket = await HappyEyeballs.ConnectAsync([A("192.0.2.1"), A("127.0.0.1")], port, cts.Token);
        Assert.True(socket.Connected);
        Assert.Equal(port, ((System.Net.IPEndPoint)socket.RemoteEndPoint!).Port);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public async Task WhenEveryAddressRefusesTheErrorComesQuickly()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)) { probe.Start(); port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() =>
            HappyEyeballs.ConnectAsync([A("127.0.0.1"), A("127.0.0.1")], port, CancellationToken.None));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
    }
}
