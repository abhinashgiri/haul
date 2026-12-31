using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Haul.Core;
using Xunit;

namespace Haul.Core.Tests;

public sealed class YtdlpUpdateTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("haul-ytdlp").FullName;
    string Bin => Path.Combine(_root, "bin");
    string Updates => Path.Combine(Bin, "ytdlp");
    string Bundled => Path.Combine(_root, "tools", "yt-dlp");
    static string Exe => YtdlpInstall.ExeName;

    public YtdlpUpdateTests()
    {
        Directory.CreateDirectory(Path.Combine(Bundled, "_internal"));
        File.WriteAllText(Path.Combine(Bundled, Exe), "shipped");
        File.WriteAllText(Path.Combine(Bundled, "VERSION.txt"), "2026.12.12\n");
        Directory.CreateDirectory(Bin);
    }

    public void Dispose() => Directory.Delete(_root, true);

    static byte[] Zip(params (string Name, string Text)[] files)
    {
        using var m = new MemoryStream();
        using (var z = new ZipArchive(m, ZipArchiveMode.Create, true))
            foreach (var (name, text) in files) { using var s = z.CreateEntry(name).Open(); s.Write(Encoding.UTF8.GetBytes(text)); }
        return m.ToArray();
    }

    static byte[] GoodZip => Zip(("yt-dlp_x86.exe", "new"), ("_internal/python313.dll", "py"), ("_internal/a/b.pyd", "x"));

    sealed class GitHub(string tag, byte[] zip, string? sums = null) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        public Func<Task>? BeforeZip;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken token)
        {
            string url = r.RequestUri!.AbsoluteUri;
            Asked.Add(url);
            if (url == "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest") return Text($"{{\"tag_name\":\"{tag}\"}}");
            if (url == $"https://github.com/yt-dlp/yt-dlp/releases/download/{tag}/SHA2-256SUMS")
                return Text(sums ?? $"{new string('0', 64)}  yt-dlp.exe\n{Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant()}  yt-dlp_win_x86.zip\n");
            if (url != $"https://github.com/yt-dlp/yt-dlp/releases/download/{tag}/yt-dlp_win_x86.zip") return new(HttpStatusCode.NotFound);
            if (BeforeZip is not null) await BeforeZip().WaitAsync(token);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
        }
        static HttpResponseMessage Text(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s) };
    }

    YtdlpUpdater Updater(GitHub gitHub, string? says = null, Exception? fails = null) =>
        new(Updates, Bundled, "yt-dlp_win_x86.zip", () => new HttpClient(gitHub, false),
            (exe, _) => { Assert.True(File.Exists(exe)); return fails is not null ? Task.FromException<string>(fails) : Task.FromResult((says ?? "2026.12.20") + "\n"); });

    string? Current => YtdlpInstall.Newest(Updates, Bundled);
    string Shipped => Path.Combine(Bundled, Exe);
    string[] Leftovers => [.. Directory.GetDirectories(Updates).Select(Path.GetFileName).Where(n => n!.StartsWith('.'))!];

    [Fact]
    public async Task GoodUpdate()
    {
        var github = new GitHub("2026.12.20", GoodZip);
        Assert.Equal(Shipped, Current);
        var r = await Updater(github).RunAsync();
        Assert.Equal((YtdlpUpdateOutcome.Updated, "2026.12.20"), (r.Outcome, r.Version));
        Assert.Equal(Path.Combine(Updates, "2026.12.20", Exe), Current);
        Assert.Equal("new", File.ReadAllText(Current!));
        Assert.True(File.Exists(Path.Combine(Updates, "2026.12.20", "_internal", "a", "b.pyd")));
        Assert.Empty(Leftovers);
        Assert.Equal(YtdlpUpdateOutcome.NotDue, (await Updater(github).RunAsync()).Outcome);
        Assert.Equal(YtdlpUpdateOutcome.UpToDate, (await Updater(github).RunAsync(force: true)).Outcome);
        Assert.Equal(1, github.Asked.Count(u => u.EndsWith(".zip")));
    }

    [Fact]
    public async Task NothingNewerIsNotDownloaded()
    {
        var github = new GitHub("2026.12.12", GoodZip);
        Assert.Equal(YtdlpUpdateOutcome.UpToDate, (await Updater(github).RunAsync()).Outcome);
        Assert.Single(github.Asked);
    }

    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  yt-dlp_win_x86.zip\n")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  yt-dlp_win.zip\n")]
    [InlineData("<html>")]
    public async Task BadChecksum(string sums)
    {
        var r = await Updater(new GitHub("2026.12.20", GoodZip, sums)).RunAsync();
        Assert.Equal(YtdlpUpdateOutcome.Failed, r.Outcome);
        Assert.Contains("checksum", r.Message);
        Assert.Equal(Shipped, Current);
        Assert.Empty(Leftovers);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("_internal/../../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("C:\\evil.txt")]
    [InlineData("_internal/x.txt:stream")]
    public async Task EscapingZipWritesNothing(string name)
    {
        var r = await Updater(new GitHub("2026.12.20", Zip(("yt-dlp.exe", "new"), (name, "evil")))).RunAsync();
        Assert.Equal(YtdlpUpdateOutcome.Failed, r.Outcome);
        Assert.Equal(Shipped, Current);
        Assert.Empty(Directory.GetFiles(_root, "*evil*", SearchOption.AllDirectories));
        Assert.Empty(Leftovers);
    }

    [Theory]
    [InlineData("../../x")]
    [InlineData("nightly")]
    [InlineData("")]
    public async Task OddVersionIsRefused(string tag)
    {
        Assert.Equal(YtdlpUpdateOutcome.Failed, (await Updater(new GitHub(tag, GoodZip)).RunAsync()).Outcome);
        Assert.Equal(Shipped, Current);
    }

    [Fact]
    public async Task NewOneBlockedKeepsTheOldAndIsNotRetriedDaily()
    {
        var github = new GitHub("2026.12.20", GoodZip);
        var r = await Updater(github, fails: HelperProblem.FromStartError("yt-dlp.exe", 4551).ToException()).RunAsync();
        Assert.Equal(YtdlpUpdateOutcome.Rejected, r.Outcome);
        Assert.Contains("Windows blocked yt-dlp.exe", r.Message);
        Assert.Equal(Shipped, Current);
        Assert.Empty(Leftovers);
        File.SetLastWriteTimeUtc(Path.Combine(Updates, "checked.txt"), DateTime.UtcNow.AddDays(-2));
        Assert.Equal(YtdlpUpdateOutcome.Rejected, (await Updater(github).RunAsync()).Outcome);
        Assert.Equal(1, github.Asked.Count(u => u.EndsWith(".zip")));
        // After a week it may be allowed.
        File.SetLastWriteTimeUtc(Path.Combine(Updates, "checked.txt"), DateTime.UtcNow.AddDays(-8));
        File.SetLastWriteTimeUtc(YtdlpInstall.RejectedFile(Updates, "2026.12.20"), DateTime.UtcNow.AddDays(-8));
        Assert.Equal(YtdlpUpdateOutcome.Updated, (await Updater(github).RunAsync()).Outcome);
    }

    [Fact]
    public async Task OtherVersionThanAnnouncedIsRejected() =>
        Assert.Equal(YtdlpUpdateOutcome.Rejected, (await Updater(new GitHub("2026.12.20", GoodZip), says: "2020.01.01").RunAsync()).Outcome);

    [Fact]
    public async Task InterruptedUpdatesAreNeverUsedAndAreCleanedUp()
    {
        // Stopped while unpacking, and stopped just before the marker.
        Directory.CreateDirectory(Path.Combine(Updates, ".tmp-123", "new"));
        Directory.CreateDirectory(Path.Combine(Updates, "2026.12.20"));
        File.WriteAllText(Path.Combine(Updates, "2026.12.20", Exe), "half");
        Assert.Equal(Shipped, Current);
        Assert.Equal(YtdlpUpdateOutcome.Updated, (await Updater(new GitHub("2026.12.20", GoodZip)).RunAsync()).Outcome);
        Assert.Equal("new", File.ReadAllText(Current!));
        YtdlpInstall.CleanUp(Bin, Updates, Bundled);
        Assert.Equal(["2026.12.20"], Directory.GetDirectories(Updates).Select(Path.GetFileName));
    }

    [Fact]
    public async Task CancelledDownloadLeavesTheOldOne()
    {
        using var stop = new CancellationTokenSource();
        var github = new GitHub("2026.12.20", GoodZip) { BeforeZip = () => { stop.Cancel(); return Task.Delay(Timeout.Infinite); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Updater(github).RunAsync(cancellationToken: stop.Token));
        Assert.Equal(Shipped, Current);
        Assert.Empty(Leftovers);
    }

    [Fact]
    public async Task NoSwapWhileInUse()
    {
        var inUse = YtdlpInstall.Enter();
        var update = Updater(new GitHub("2026.12.20", GoodZip)).RunAsync();
        await Task.Delay(800);
        Assert.False(update.IsCompleted);
        Assert.Equal(Shipped, Current);
        inUse.Dispose();
        Assert.Equal(YtdlpUpdateOutcome.Updated, (await update.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
        Assert.NotEqual(Shipped, Current);
    }

    [Fact]
    public async Task NeverTwoAtOnce()
    {
        var go = new TaskCompletionSource();
        var first = Updater(new GitHub("2026.12.20", GoodZip) { BeforeZip = () => go.Task }).RunAsync();
        await Task.Delay(200);
        Assert.Equal(YtdlpUpdateOutcome.Busy, (await Updater(new GitHub("2026.12.20", GoodZip)).RunAsync()).Outcome);
        go.SetResult();
        Assert.Equal(YtdlpUpdateOutcome.Updated, (await first).Outcome);
    }

    void AddVersion(string version)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Updates, version)).FullName;
        File.WriteAllText(Path.Combine(folder, Exe), version);
        File.WriteAllText(Path.Combine(folder, "haul-verified.txt"), "");
    }

    [Fact]
    public void OldVersionsAreRemovedAndTheShippedOneWinsWhenNewer()
    {
        AddVersion("2026.12.13");
        AddVersion("2026.12.20.1");
        AddVersion("2026.11.01");
        Assert.EndsWith(Path.Combine("2026.12.20.1", Exe), Current);
        YtdlpInstall.CleanUp(Bin, Updates, Bundled);
        Assert.Equal(["2026.12.20.1"], Directory.GetDirectories(Updates).Select(Path.GetFileName));
        File.WriteAllText(Path.Combine(Bundled, "VERSION.txt"), "2027.01.05");   // a newer Haul was installed
        Assert.Equal(Shipped, Current);
        YtdlpInstall.CleanUp(Bin, Updates, Bundled);
        Assert.Empty(Directory.GetDirectories(Updates));
    }

    [Fact]
    public void OldOneFileCopyNeverWins()
    {
        string old = Path.Combine(Bin, "yt-dlp.exe");
        File.WriteAllText(old, "one-file");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddYears(1));
        Assert.Equal(Shipped, Current);
        YtdlpInstall.CleanUp(Bin, Updates, Bundled);
        if (OperatingSystem.IsWindows()) Assert.False(File.Exists(old));
    }

    [Fact]
    public void UpdateThatStopsWorkingFallsBack()
    {
        AddVersion("2026.12.20");
        string exe = Current!;
        Assert.False(YtdlpInstall.Reject(Shipped, "x", Updates));
        Assert.True(YtdlpInstall.Reject(exe, "blocked", Updates));
        Assert.Equal(Shipped, Current);
        Assert.False(YtdlpInstall.Reject(exe, "blocked", Updates));
        Assert.True(File.Exists(YtdlpInstall.RejectedFile(Updates, "2026.12.20")));
    }

    [Fact]
    public void UnpackedFolderInHaulToolsDirIsFound()
    {
        string? saved = Environment.GetEnvironmentVariable("HAUL_TOOLS_DIR");
        Environment.SetEnvironmentVariable("HAUL_TOOLS_DIR", Path.Combine(_root, "tools"));
        try { Assert.Equal(Shipped, Tools.Find("yt-dlp")); }
        finally { Environment.SetEnvironmentVariable("HAUL_TOOLS_DIR", saved); }
    }

    [Fact]
    public async Task ARunningYtdlpCountsAsInUse()
    {
        if (OperatingSystem.IsWindows()) return;   // a script can't be an .exe
        string exe = Path.Combine(_root, "yt-dlp");
        File.WriteAllText(exe, "#!/bin/sh\nsleep 1\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);
        var run = new ChildProcess(exe, []).RunAsync();
        await Task.Delay(200);
        bool runDone = false;
        await YtdlpInstall.WhenIdleAsync(() => runDone = run.IsCompleted || run.Wait(500), CancellationToken.None);
        Assert.True(runDone);
    }
}
