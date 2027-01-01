using System.Diagnostics;

namespace Haul.Core.Tests;

/// <summary>
/// The engine against a real HTTP server on this machine (Tests/rangeserver.py), repeating the Mac test
/// matrix from AGENTS.md §9: speed with several connections, flaky and no-range servers, odd and empty
/// files, errors, pause/resume, a file that changes on the server, limits, and servers that punish
/// many connections.
/// </summary>
public class EngineTests : IDisposable
{
    readonly TestFiles _files = new();
    public void Dispose() => _files.Dispose();

    static SegmentedDownload.Options Fixed(int connections) => new() { Connections = connections, Adaptive = false };

    /// <summary>
    /// Waits until the download has received at least <paramref name="bytes"/> (so a pause or cancel lands mid-file on
    /// fast and slow machines alike, instead of after a fixed time). Fails if the download ends first.
    /// </summary>
    static async Task WaitForBytes(Func<long> received, Task run, long bytes)
    {
        var clock = Stopwatch.StartNew();
        while (received() < bytes)
        {
            if (run.IsCompleted) throw new Xunit.Sdk.XunitException($"the download ended before {bytes} bytes arrived");
            if (clock.Elapsed > TimeSpan.FromSeconds(60)) throw new Xunit.Sdk.XunitException($"{bytes} bytes did not arrive in 60 s");
            await Task.Delay(20);
        }
    }

    async Task<string> Download(RangeServer server, string name, SegmentedDownload.Options? options = null, string? saveAs = null)
    {
        var d = new SegmentedDownload(server.Url(name), Path.Combine(_files.Out, saveAs ?? name), options);
        return await d.RunAsync();
    }

    [Fact]
    public async Task EightConnectionsAreFasterAndByteIdentical()
    {
        // Slow per connection so the Python test server is never the bottleneck on GitHub's small machines
        // (at 4 MB/s × 8 it couldn't keep up there and the test failed for the wrong reason).
        string source = _files.Make("big.bin", 6_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "1M");

        var clock = Stopwatch.StartNew();
        string one = await Download(server, "big.bin", Fixed(1), "one.bin");
        double oneSeconds = clock.Elapsed.TotalSeconds;
        clock.Restart();
        string eight = await Download(server, "big.bin", Fixed(8), "eight.bin");
        double eightSeconds = clock.Elapsed.TotalSeconds;

        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(one));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(eight));
        Assert.True(oneSeconds > 5, $"one connection took {oneSeconds:0.0} s; the server should hold it to 1 MB/s");
        Assert.True(eightSeconds * 2.5 < oneSeconds, $"8 connections {eightSeconds:0.0} s vs 1 connection {oneSeconds:0.0} s");
    }

    [Fact]
    public async Task AdaptiveRampsUpWhenItHelps()
    {
        // Slow per connection (server never the bottleneck on small CI machines) and big enough that each
        // doubling has time to be measured.
        string source = _files.Make("big.bin", 20_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "1M");
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"));
        string saved = await d.RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(d.BestConnections >= 4, $"learned {d.BestConnections} connections");
    }

    [Fact]
    public async Task OddSizeEmptyAndTinyFiles()
    {
        string odd = _files.Make("odd.bin", 3_333_333);
        string tiny = _files.Make("tiny.bin", 1000);
        string empty = _files.Make("empty.bin", 0);
        using var server = new RangeServer(_files.Served, "--per-conn", "50M");
        Assert.Equal(TestFiles.Sha(odd), TestFiles.Sha(await Download(server, "odd.bin", Fixed(8))));
        Assert.Equal(TestFiles.Sha(tiny), TestFiles.Sha(await Download(server, "tiny.bin")));
        string savedEmpty = await Download(server, "empty.bin");
        Assert.Equal(0, new FileInfo(savedEmpty).Length);
        Assert.Equal(TestFiles.Sha(empty), TestFiles.Sha(savedEmpty));
    }

    [Fact]
    public async Task MissingFileReportsHttp404()
    {
        using var server = new RangeServer(_files.Served);
        var e = await Assert.ThrowsAsync<HaulException>(() => Download(server, "nope.bin"));
        Assert.Equal(HaulErrorKind.BadStatus, e.Kind);
        Assert.Equal(404, e.StatusCode);
        Assert.Empty(Directory.GetFiles(_files.Out));
    }

    [Fact]
    public async Task DuplicateNamesGetNumbers()
    {
        _files.Make("same.bin", 100_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "50M");
        string first = await Download(server, "same.bin");
        string second = await Download(server, "same.bin");
        Assert.Equal("same.bin", Path.GetFileName(first));
        Assert.Equal("same (1).bin", Path.GetFileName(second));
    }

    [Fact]
    public async Task ServerWithoutRangesUsesOneConnection()
    {
        string source = _files.Make("plain.bin", 5_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "20M", "--no-ranges");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(server, "plain.bin", Fixed(8))));
    }

    [Fact]
    public async Task FlakyServerStillGivesTheRightFile()
    {
        string source = _files.Make("flaky.bin", 12_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "20M", "--drop", "0.05");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(server, "flaky.bin", Fixed(4))));
    }

    [Fact]
    public async Task FlakyServerWithoutRangesRestartsFromTheBeginning()
    {
        string source = _files.Make("flaky.bin", 3_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "20M", "--drop", "0.02", "--no-ranges");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(server, "flaky.bin")));
    }

    [Fact]
    public async Task PauseThenResumeContinuesWhereItStopped()
    {
        // Paused once 2 MB arrived (not after a fixed time: a fast machine finished the whole file in 1.5 s).
        string source = _files.Make("big.bin", 16_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "1M");
        string destination = Path.Combine(_files.Out, "big.bin");

        var first = new SegmentedDownload(server.Url("big.bin"), destination, Fixed(4));
        long receivedAtPause = 0;
        first.OnProgress = p => Interlocked.Exchange(ref receivedAtPause, p.Received);
        var run = first.RunAsync();
        await WaitForBytes(() => Interlocked.Read(ref receivedAtPause), run, 2_000_000);
        first.Pause();
        var paused = await Assert.ThrowsAsync<HaulException>(() => run);
        Assert.Equal(HaulErrorKind.Paused, paused.Kind);
        Assert.True(File.Exists(first.PartPath), "partial file kept");
        Assert.True(File.Exists(first.StatePath), "progress saved");
        receivedAtPause = Interlocked.Read(ref receivedAtPause);
        Assert.InRange(receivedAtPause, 2_000_000, 15_000_000);

        var second = new SegmentedDownload(server.Url("big.bin"), destination, Fixed(4));
        long firstReport = -1;
        second.OnProgress = p => { if (firstReport < 0) firstReport = p.Received; };
        string saved = await second.RunAsync();

        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(firstReport >= receivedAtPause * 9 / 10, $"resumed at {firstReport}, had {receivedAtPause}");
        Assert.False(File.Exists(second.StatePath));
        Assert.False(File.Exists(second.PartPath));
    }

    [Fact]
    public async Task FileChangedOnServerStartsOver()
    {
        _files.Make("doc.bin", 8_000_000, seed: 1);
        using var server = new RangeServer(_files.Served, "--per-conn", "2M");
        string destination = Path.Combine(_files.Out, "doc.bin");

        var first = new SegmentedDownload(server.Url("doc.bin"), destination, Fixed(2));
        long got = 0;
        first.OnProgress = p => Interlocked.Exchange(ref got, p.Received);
        var run = first.RunAsync();
        await WaitForBytes(() => Interlocked.Read(ref got), run, 1_000_000);
        first.Pause();
        await Assert.ThrowsAsync<HaulException>(() => run);

        // New content, new size, new date → new ETag. Old progress must not be mixed in.
        string changed = _files.Make("doc.bin", 8_100_000, seed: 2);
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddMinutes(5));
        string saved = await new SegmentedDownload(server.Url("doc.bin"), destination, Fixed(8)).RunAsync();
        Assert.Equal(TestFiles.Sha(changed), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task ResumeKeyStillStartsOverWhenTheFileChanged()
    {
        // The app gives every download a resume key (so "Refresh download address" keeps progress). A file that
        // changed on the server, even at the same size, must still not be mixed with the old part.
        _files.Make("doc.bin", 8_000_000, seed: 1);
        using var server = new RangeServer(_files.Served, "--per-conn", "2M");
        string destination = Path.Combine(_files.Out, "doc.bin");
        var options = Fixed(2); options.ResumeKey = "haul-test";
        var first = new SegmentedDownload(server.Url("doc.bin"), destination, options);
        long got = 0;
        first.OnProgress = p => Interlocked.Exchange(ref got, p.Received);
        var run = first.RunAsync();
        await WaitForBytes(() => Interlocked.Read(ref got), run, 1_000_000);
        first.Pause();
        await Assert.ThrowsAsync<HaulException>(() => run);

        string changed = _files.Make("doc.bin", 8_000_000, seed: 2);
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddMinutes(5));
        var again = Fixed(8); again.ResumeKey = "haul-test";
        string saved = await new SegmentedDownload(new Uri(server.Url("doc.bin") + "?refreshed=1"), destination, again).RunAsync();
        Assert.Equal(TestFiles.Sha(changed), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task CancelDeletesThePartialFile()
    {
        _files.Make("big.bin", 8_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "1M");
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"), Fixed(2));
        long got = 0;
        d.OnProgress = p => Interlocked.Exchange(ref got, p.Received);
        var run = d.RunAsync();
        await WaitForBytes(() => Interlocked.Read(ref got), run, 500_000);
        d.Cancel();
        var e = await Assert.ThrowsAsync<HaulException>(() => run);
        Assert.Equal(HaulErrorKind.Cancelled, e.Kind);
        Assert.Empty(Directory.GetFiles(_files.Out));
    }

    [Fact]
    public async Task SpeedLimitHolds()
    {
        string source = _files.Make("limited.bin", 3_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "20M");
        var options = Fixed(4);
        options.SpeedLimit = 1_000_000;
        var clock = Stopwatch.StartNew();
        string saved = await Download(server, "limited.bin", options);
        double seconds = clock.Elapsed.TotalSeconds;
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.InRange(seconds, 2.3, 6.0);
    }

    [Fact]
    public async Task ServerRejectingManyConnectionsStillWorks()
    {
        string source = _files.Make("big.bin", 12_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "4M", "--reject-over", "4");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(server, "big.bin", Fixed(8))));
    }

    [Fact]
    public async Task DroppedTransfersDoNotLowerTheConnectionCount()
    {
        string source = _files.Make("big.bin", 40_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "2M", "--drop-every", "2");
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"));
        string saved = await d.RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(d.BestConnections >= 4, $"only {d.BestConnections} connections");
    }

    /// <summary>One early drop of a new connection was taken for a server limit: 10 s at one connection.</summary>
    [Fact]
    public async Task ANewConnectionThatBreaksOffOnceIsNotALimit()
    {
        string source = _files.Make("big.bin", 30_000_000);
        // 1 = probe, 2 = the first connection, 3 = the second one.
        using var server = new RangeServer(_files.Served, "--per-conn", "2M", "--cut-request", "3:128K");
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"));
        string saved = await d.RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(d.BestConnections >= 4, $"only {d.BestConnections} connections");
    }

    /// <summary>A server that closes what it finds too many, after a little data, is still understood.</summary>
    [Fact]
    public async Task ConnectionsClosedEarlyAgainAndAgainAreALimit()
    {
        string source = _files.Make("big.bin", 30_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "2M", "--drop-over", "2:128K");
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"));
        string saved = await d.RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.Equal(2, d.BestConnections);
    }

    [Theory]
    [InlineData("429", "1")]
    [InlineData("503", "date:2")]
    [InlineData("429", "none")]
    public async Task BusyServerIsAskedAgainLater(string status, string retryAfter)
    {
        string source = _files.Make("a.bin", 3_000_000);
        using var server = new RangeServer(_files.Served, "--reject-first", "2", "--reject-status", status, "--retry-after", retryAfter);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(server, "a.bin", new SegmentedDownload.Options())));
    }

    [Fact]
    public async Task NothingIsAskedBeforeRetryAfterIsOver()
    {
        string source = _files.Make("a.bin", 12_000_000);
        // 1 = probe; then the server is busy for the next requests, and says how long.
        using var server = new RangeServer(_files.Served, "--reject-first", "1", "--reject-skip", "1", "--reject-status", "429", "--retry-after", "2");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(server, "a.bin", new SegmentedDownload.Options())));
        using var http = new HttpClient();
        string stats = await http.GetStringAsync(server.Url("_stats"));
        Assert.Contains("\"refused\": 1,", stats);
        Assert.Contains("\"early\": 0,", stats);
    }

    [Fact]
    public async Task ProbeDoesNotWaitLongerThanItsTimeout()
    {
        _files.Make("a.bin", 1000);
        using var server = new RangeServer(_files.Served, "--reject-first", "9", "--retry-after", "600");
        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(server.Url("a.bin"), timeout: TimeSpan.FromSeconds(10)));
        Assert.Equal(503, error.StatusCode);
        Assert.True(clock.Elapsed.TotalSeconds < 5);
    }

    [Fact]
    public async Task ServerPunishingManyConnectionsAdaptiveStaysLow()
    {
        string source = _files.Make("big.bin", 8_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "4M", "--slow-over", "1");
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"));
        string saved = await d.RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(d.BestConnections <= 2, $"learned {d.BestConnections} connections on a server that punishes more than 1");
    }

    [Fact]
    public async Task ConnectionGateCapsConnectionsPerServer()
    {
        string source = _files.Make("big.bin", 8_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "4M");
        var gate = new ConnectionGate(2);
        var options = Fixed(8);
        options.ConnectionGate = gate;
        int most = 0;
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"), options);
        d.OnProgress = _ => most = Math.Max(most, gate.InUse("127.0.0.1"));
        string saved = await d.RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.InRange(most, 1, 2);
        Assert.Equal(0, gate.InUse("127.0.0.1"));
    }

    [Fact]
    public async Task ProbeReportsSizeRangesAndName()
    {
        _files.Make("report-final.pdf", 123_456); // the test server does not decode %20; decoding is covered in ParsingTests
        using var server = new RangeServer(_files.Served);
        var info = await Prober.ProbeAsync(server.Url("report-final.pdf"));
        Assert.Equal(123_456, info.Size);
        Assert.True(info.AcceptsRanges);
        Assert.Equal("report-final.pdf", info.SuggestedFilename);
        Assert.NotNull(info.ETag);
    }

    [Fact]
    public async Task PartialFileIsSparseOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        _files.Make("big.bin", 8_000_000);
        using var server = new RangeServer(_files.Served, "--per-conn", "1M");
        var d = new SegmentedDownload(server.Url("big.bin"), Path.Combine(_files.Out, "big.bin"), Fixed(2));
        long got = 0;
        d.OnProgress = p => Interlocked.Exchange(ref got, p.Received);
        var run = d.RunAsync();
        await WaitForBytes(() => Interlocked.Read(ref got), run, 500_000);
        bool sparse = File.GetAttributes(d.PartPath).HasFlag(FileAttributes.SparseFile);
        d.Cancel();
        await Assert.ThrowsAsync<HaulException>(() => run);
        Assert.True(sparse, "partial file should be sparse so NTFS doesn't zero-fill ahead of far writes");
    }

    [Fact]
    public async Task MarkOfTheWebOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        _files.Make("setup.exe", 1000);
        using var server = new RangeServer(_files.Served);
        var url = server.Url("setup.exe");
        string saved = await new SegmentedDownload(url, Path.Combine(_files.Out, "setup.exe")).RunAsync();
        Assert.True(FileSystem.AddMarkOfTheWeb(saved, url));
        string zone = File.ReadAllText(saved + ":Zone.Identifier");
        Assert.Contains("ZoneId=3", zone);
        Assert.Contains("HostUrl=" + url.AbsoluteUri, zone);
    }

    /// <summary>
    /// Large file across 8 connections: proves the sparse file keeps NTFS from stalling. Slow, so only when
    /// HAUL_BIG_TEST=1 (CI sets it on Windows).
    /// </summary>
    [Fact]
    public async Task LargeFileDoesNotStall()
    {
        if (Environment.GetEnvironmentVariable("HAUL_BIG_TEST") != "1") return;
        string path = Path.Combine(_files.Served, "large.bin");
        const long size = 2L * 1024 * 1024 * 1024;
        using (var f = File.Create(path))
        {
            var block = new byte[1 << 20];
            new Random(3).NextBytes(block);
            for (long written = 0; written < size; written += block.Length) f.Write(block);
        }
        using var server = new RangeServer(_files.Served, "--per-conn", "1G");
        var clock = Stopwatch.StartNew();
        string saved = await Download(server, "large.bin", Fixed(8));
        Assert.Equal(size, new FileInfo(saved).Length);
        Assert.Equal(TestFiles.Sha(path), TestFiles.Sha(saved));
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(4), $"took {clock.Elapsed}");
    }
}
