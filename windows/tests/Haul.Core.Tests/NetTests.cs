using Haul.Core.App;
using Haul.Core.Net;

namespace Haul.Core.Tests;

/// <summary>Base for tests that change the global network settings: each starts and ends with the defaults.</summary>
public abstract class NetTestBase : IDisposable
{
    protected readonly TestFiles Files = new();
    protected readonly InMemorySecretStore Secrets = new();

    protected NetTestBase() => Http.Configure(new NetworkSettings(), Secrets);

    protected void Configure(Action<NetworkSettings> change)
    {
        var s = new NetworkSettings { Bypass = [] };
        change(s);
        Http.Configure(s, Secrets);
    }

    protected static SegmentedDownload.Options Fixed(int n) => new() { Connections = n, Adaptive = false, MinSegmentSize = 64 * 1024 };

    protected async Task<string> Download(Uri url, SegmentedDownload.Options? options = null, string? name = null)
    {
        var d = new SegmentedDownload(url, Path.Combine(Files.Out, name ?? Prober.LastPathComponent(url)), options ?? Fixed(4));
        return await d.RunAsync().WaitAsync(TimeSpan.FromSeconds(120));
    }

    public virtual void Dispose()
    {
        Http.Configure(new NetworkSettings(), new InMemorySecretStore());
        FtpSession.CertificateValidation = null;
        Files.Dispose();
        GC.SuppressFinalize(this);
    }
}

public sealed class NetSettingsTests : NetTestBase
{
    [Theory]
    [InlineData("example.com", "http://example.com/a", true)]
    [InlineData("example.com", "http://files.example.com/a", true)]
    [InlineData("example.com", "http://notexample.com/a", false)]
    [InlineData("*.corp", "http://build.corp/a", true)]
    [InlineData(".corp", "http://build.corp/a", true)]
    [InlineData("10.0.*", "http://10.0.3.4/a", true)]
    [InlineData("10.0.*", "http://10.1.3.4/a", false)]
    [InlineData("host:8080", "http://host:8080/a", true)]
    [InlineData("host:8080", "http://host/a", false)]
    [InlineData("<local>", "http://intranet/a", true)]
    [InlineData("<local>", "http://127.0.0.1:99/a", true)]
    [InlineData("<local>", "http://[::1]/a", true)]
    [InlineData("<local>", "http://localhost/a", true)]
    [InlineData("<local>", "http://example.com/a", false)]
    [InlineData("https://Example.com/", "ftp://example.com/a", true)]
    public void BypassList(string entry, string url, bool bypassed) =>
        Assert.Equal(bypassed, new BypassList([entry]).Matches(new Uri(url)));

    [Fact]
    public void FindsTheMostSpecificLogin()
    {
        var s = new NetworkSettings
        {
            Logins =
            [
                new() { Site = "files.example.com", UserName = "all" },
                new() { Site = "files.example.com/private", UserName = "private" },
                new() { Site = "files.example.com:2121", UserName = "port" },
                new() { Site = "HTTPS://Other.example.com/", UserName = "other" },
            ],
        };
        Assert.Equal("all", s.FindLogin(new Uri("http://files.example.com/pub/a.zip"))?.UserName);
        Assert.Equal("private", s.FindLogin(new Uri("http://files.example.com/private/a.zip"))?.UserName);
        Assert.Equal("all", s.FindLogin(new Uri("http://files.example.com/privateer/a.zip"))?.UserName);
        Assert.Equal("port", s.FindLogin(new Uri("ftp://files.example.com:2121/a.zip"))?.UserName);
        Assert.Equal("other", s.FindLogin(new Uri("ftp://other.example.com/x"))?.UserName);
        Assert.Null(s.FindLogin(new Uri("http://example.com/a.zip")));
        Assert.Equal("Haul:other.example.com", s.Logins[3].Target);
    }

    [Fact]
    public void ValidatesManualProxy()
    {
        var s = new NetworkSettings { Mode = ProxyMode.Manual };
        Assert.NotNull(s.Validate());
        s.ProxyHost = "http://proxy";
        Assert.NotNull(s.Validate());
        s.ProxyHost = "proxy.example.com";
        s.ProxyPort = 0;
        Assert.NotNull(s.Validate());
        s.ProxyPort = 3128;
        Assert.Null(s.Validate());
    }

    [Fact]
    public void YtdlpGetsTheSameProxy()
    {
        Assert.Empty(Http.YtdlpProxyArguments()); // System: yt-dlp reads Windows' settings itself
        Configure(s => s.Mode = ProxyMode.None);
        Assert.Equal(["--proxy", ""], Http.YtdlpProxyArguments());
        Secrets.Write(SecretTargets.Proxy, "me", "p@ss:word");
        Configure(s => { s.Mode = ProxyMode.Manual; s.Kind = ProxyKind.Socks5; s.ProxyHost = "proxy.lan"; s.ProxyPort = 1080; s.ProxyUserName = "me"; });
        Assert.Equal(["--proxy", "socks5://me:p%40ss%3Aword@proxy.lan:1080"], Http.YtdlpProxyArguments());
        Configure(s => { s.Mode = ProxyMode.Manual; s.Kind = ProxyKind.Http; s.ProxyHost = "::1"; s.ProxyPort = 3128; });
        Assert.Equal(["--proxy", "http://[::1]:3128"], Http.YtdlpProxyArguments());
    }

    [Fact]
    public void SettingsFileHasNoPasswords()
    {
        string path = Path.Combine(Files.Root, "network.json");
        var store = new NetworkSettingsStore(path, Secrets);
        var s = store.Current;
        s.Mode = ProxyMode.Manual;
        s.Kind = ProxyKind.Socks4;
        s.ProxyHost = "proxy.lan";
        s.ProxyPort = 1080;
        s.Logins.Add(new SiteLogin { Site = "ftp.example.com", UserName = "ann" });
        Secrets.Write(s.Logins[0].Target, "ann", "hunter2-secret");
        store.Replace(s);

        string json = File.ReadAllText(path);
        Assert.DoesNotContain("hunter2", json);
        Assert.Contains("\"socks4\"", json, StringComparison.OrdinalIgnoreCase);
        var again = new NetworkSettingsStore(path, Secrets).Current;
        Assert.Equal(ProxyMode.Manual, again.Mode);
        Assert.Equal(ProxyKind.Socks4, again.Kind);
        Assert.Equal("ann", again.Logins.Single().UserName);
        Assert.Equal(ProxyMode.Manual, Http.CurrentNetwork.Mode); // Replace applies at once
        Assert.Equal("hunter2-secret", NetworkConfig.Current.LoginFor(new Uri("ftps://ftp.example.com/a"))?.Password);

        File.WriteAllText(path, "{ broken");
        Assert.Equal(ProxyMode.System, new NetworkSettingsStore(path, Secrets).Current.Mode);
    }

    [Fact]
    public void InMemorySecretStore()
    {
        var store = new InMemorySecretStore();
        Assert.Null(store.Read("Haul:x"));
        store.Write("Haul:x", "u", "p");
        Assert.Equal(new StoredSecret("u", "p"), store.Read("haul:X"));
        store.Delete("Haul:x");
        store.Delete("Haul:x");
        Assert.Null(store.Read("Haul:x"));
    }

    [Fact]
    public void LinkLoginWinsAndIsKeptOutOfTheStateFile()
    {
        Assert.Equal("ftp://host/a.bin", SegmentedDownload.SafeUrl(new Uri("ftp://bob:secret@host/a.bin")));
        Assert.Equal("ftps://host:2121/a.bin", SegmentedDownload.SafeUrl(new Uri("ftps://bob:secret@host:2121/a.bin")));
        var login = NetworkConfig.Current.LoginFor(new Uri("ftp://bob:s%40cret@host/a.bin"));
        Assert.Equal(("bob", "s@cret"), (login!.UserName, login.Password));
        Assert.Equal("dir/file name.bin", FtpSession.PathOf(new Uri("ftp://host/dir/file%20name.bin;type=i")));
        Assert.Equal("/etc/abs.bin", FtpSession.PathOf(new Uri("ftp://host/%2Fetc/abs.bin")));
    }

    [Fact]
    public void SupportedSchemes()
    {
        Assert.True(Http.IsSupported(new Uri("ftp://a/b")));
        Assert.True(Http.IsSupported(new Uri("ftps://a/b")));
        Assert.True(Http.IsSupported(new Uri("https://a/b")));
        Assert.False(Http.IsSupported(new Uri("file:///c:/b")));
    }
}

public sealed class NetTestsFtp : NetTestBase
{
    PyServer Ftp(params string[] extra) => new("ftpserver.py", [Files.Served, .. extra]);

    static Uri Url(PyServer s, string name, string? login = null) => new($"ftp://{(login is null ? "" : login + "@")}127.0.0.1:{s.Port}/{name}");

    [Fact]
    public async Task ProbeReportsSizeDateAndRanges()
    {
        Files.Make("p.bin", 123_456);
        File.SetLastWriteTimeUtc(Path.Combine(Files.Served, "p.bin"), new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc));
        using var server = Ftp();
        var info = await Prober.ProbeAsync(Url(server, "p.bin"));
        Assert.Equal(123_456, info.Size);
        Assert.True(info.AcceptsRanges);
        Assert.Equal("Tue, 04 Mar 2025 05:06:07 GMT", info.LastModified);
        Assert.Equal("p.bin", info.SuggestedFilename);
        Assert.Contains("LOGIN anonymous", server.LogLines());
    }

    [Fact]
    public async Task SingleConnection()
    {
        string source = Files.Make("one.bin", 3_000_017);
        using var server = Ftp();
        string saved = await Download(Url(server, "one.bin"), Fixed(1));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task ManyConnectionsSplitTheFile()
    {
        string source = Files.Make("many.bin", 6_000_001, seed: 3);
        using var server = Ftp("--per-conn", "2M");
        string saved = await Download(Url(server, "many.bin"), Fixed(4));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        var offsets = server.LogLines().Where(l => l.StartsWith("RETR ")).Select(l => long.Parse(l.Split(' ')[2])).Distinct().ToList();
        Assert.True(offsets.Count >= 4, string.Join(",", offsets));
        Assert.False(File.Exists(saved + ".haul-state"));
    }

    [Fact]
    public async Task AdaptiveDefaultsAndUtf8Names()
    {
        string source = Files.Make("Ünïcødé файл.bin", 2_500_000, seed: 9);
        using var server = Ftp("--per-conn", "2M");
        var url = new Uri($"ftp://127.0.0.1:{server.Port}/{Uri.EscapeDataString("Ünïcødé файл.bin")}");
        var info = await Prober.ProbeAsync(url);
        Assert.Equal("Ünïcødé файл.bin", info.SuggestedFilename);
        string saved = await Download(url, new SegmentedDownload.Options(), name: info.SuggestedFilename);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task ResumesAfterPause()
    {
        string source = Files.Make("resume.bin", 8_000_000, seed: 5);
        using var server = Ftp("--per-conn", "1M", "--user", "bob", "--password", "pa ss:wörd");
        var url = Url(server, "resume.bin", "bob:" + Uri.EscapeDataString("pa ss:wörd"));
        string dest = Path.Combine(Files.Out, "resume.bin");

        var first = new SegmentedDownload(url, dest, Fixed(4));
        var run = first.RunAsync();
        long received = 0;
        first.OnProgress = p => Interlocked.Exchange(ref received, p.Received);
        while (Interlocked.Read(ref received) < 2_000_000 && !run.IsCompleted) await Task.Delay(50);
        first.Pause();
        var paused = await Assert.ThrowsAsync<HaulException>(() => run);
        Assert.Equal(HaulErrorKind.Paused, paused.Kind);
        string state = File.ReadAllText(dest + ".haul-state");
        Assert.DoesNotContain("pa ss", state);
        Assert.DoesNotContain("bob", state);

        File.WriteAllText(server.LogPath!, "");
        var second = new SegmentedDownload(url, dest, Fixed(4));
        string saved = await second.RunAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        // The second run only asked for what was missing.
        var offsets = server.LogLines().Where(l => l.StartsWith("RETR ")).Select(l => long.Parse(l.Split(' ')[2])).ToList();
        Assert.DoesNotContain(0L, offsets);
    }

    [Fact]
    public async Task WrongPasswordSaysSo()
    {
        Files.Make("secret.bin", 1000);
        using var server = Ftp("--user", "bob", "--password", "right");
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(server, "secret.bin", "bob:wrong-pw")));
        Assert.Equal(HaulErrorKind.LoginFailed, e.Kind);
        Assert.Contains("did not accept the user name or password", e.Message);
        Assert.DoesNotContain("wrong-pw", e.Message);

        // Anonymous is refused too.
        var anon = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(server, "secret.bin")));
        Assert.Equal(HaulErrorKind.LoginFailed, anon.Kind);

        // The engine fails at once (no minutes of retries) when given the info directly.
        var info = new RemoteInfo { OriginalUrl = Url(server, "secret.bin", "bob:wrong-pw"), FinalUrl = Url(server, "secret.bin", "bob:wrong-pw"), Size = 1000, AcceptsRanges = true, SuggestedFilename = "secret.bin" };
        var d = new SegmentedDownload(info.FinalUrl, Path.Combine(Files.Out, "secret.bin"), Fixed(2));
        var engine = await Assert.ThrowsAsync<HaulException>(() => d.RunAsync(info).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(HaulErrorKind.LoginFailed, engine.Kind);
    }

    [Fact]
    public async Task SavedSiteLoginIsUsed()
    {
        string source = Files.Make("site.bin", 1_500_000);
        using var server = Ftp("--user", "carol", "--password", "s3cret");
        var login = new SiteLogin { Site = $"127.0.0.1:{server.Port}", UserName = "carol", AllowUnencrypted = true };
        Secrets.Write(login.Target, "carol", "s3cret");
        Configure(s => s.Logins.Add(login));
        string saved = await Download(Url(server, "site.bin"), Fixed(3));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.Contains("LOGIN carol", server.LogLines());
        Assert.DoesNotContain(server.LogLines(), l => l.StartsWith("LOGIN-FAILED"));
    }

    [Fact]
    public async Task MissingFile()
    {
        using var server = Ftp();
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(server, "nope.bin")));
        Assert.Equal(550, e.StatusCode);
        Assert.Contains("isn't there", e.Message);
    }

    [Fact]
    public async Task OldServerWithoutEpsvRestOrSize()
    {
        string source = Files.Make("old.bin", 2_000_003);
        using var server = Ftp("--no-epsv", "--no-rest", "--no-size");
        var info = await Prober.ProbeAsync(Url(server, "old.bin"));
        Assert.Null(info.Size);
        Assert.False(info.AcceptsRanges);
        string saved = await Download(Url(server, "old.bin"), Fixed(4));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.Single(server.LogLines(), l => l.StartsWith("RETR "));
    }

    [Fact]
    public async Task PasvWithoutRestStillSplitsWhenSizeKnown()
    {
        string source = Files.Make("pasv.bin", 3_000_000);
        using var server = Ftp("--no-epsv", "--per-conn", "2M");
        string saved = await Download(Url(server, "pasv.bin"), Fixed(3));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task ServerConnectionLimitIsRespected()
    {
        string source = Files.Make("limit.bin", 4_000_000);
        using var server = Ftp("--max-conns", "2", "--per-conn", "2M");
        string saved = await Download(Url(server, "limit.bin"), Fixed(6));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task SpeedLimitApplies()
    {
        string source = Files.Make("slow.bin", 2_000_000);
        using var server = Ftp();
        var options = Fixed(2);
        options.SpeedLimit = 800_000;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string saved = await Download(Url(server, "slow.bin"), options);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(clock.Elapsed.TotalSeconds >= 1.7, $"took {clock.Elapsed.TotalSeconds:F2} s");
    }

    [Fact]
    public async Task ExplicitFtps()
    {
        string source = Files.Make("tls.bin", 3_000_000, seed: 11);
        var (cert, key) = TestCertificate.WritePem(Files.Root);
        using var server = Ftp("--tls-cert", cert, "--tls-key", key, "--per-conn", "2M");
        var url = new Uri($"ftps://127.0.0.1:{server.Port}/tls.bin");

        // A self-signed certificate is refused by default.
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(url));
        Assert.Contains("could not be trusted", e.Message);

        FtpSession.CertificateValidation = (_, _, _, _) => true;
        string saved = await Download(url, Fixed(3));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));

        // Plain ftps:// against a server without TLS says so.
        using var plain = Ftp();
        var noTls = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(new Uri($"ftps://127.0.0.1:{plain.Port}/tls.bin")));
        Assert.Contains("FTPS", noTls.Message);
    }

    [Fact]
    public async Task FtpThroughSocks5Proxy()
    {
        string source = Files.Make("viasocks.bin", 2_000_000);
        using var server = Ftp();
        using var proxy = new PyServer("proxyserver.py", ["--mode", "socks", "--user", "px", "--password", "py"]);
        Secrets.Write(SecretTargets.Proxy, "px", "py");
        Configure(s => { s.Mode = ProxyMode.Manual; s.Kind = ProxyKind.Socks5; s.ProxyHost = "127.0.0.1"; s.ProxyPort = proxy.Port; s.ProxyUserName = "px"; });
        string saved = await Download(Url(server, "viasocks.bin"), Fixed(2));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        var lines = proxy.LogLines();
        Assert.Contains($"SOCKS5 127.0.0.1:{server.Port}", lines);
        Assert.True(lines.Count(l => l.StartsWith("SOCKS5 ") && !l.EndsWith($":{server.Port}")) >= 2, string.Join("\n", lines)); // data connections
    }
}

public sealed class NetTestsProxy : NetTestBase
{
    PyServer Web(params string[] extra) => new("netserver.py", [Files.Served, .. extra]);

    static Uri Url(PyServer s, string name) => new($"http://127.0.0.1:{s.Port}/{name}");

    void UseProxy(ProxyKind kind, PyServer proxy, string? user = null, string? password = null)
    {
        if (user is not null) Secrets.Write(SecretTargets.Proxy, user, password ?? "");
        Configure(s =>
        {
            s.Mode = ProxyMode.Manual;
            s.Kind = kind;
            s.ProxyHost = "127.0.0.1";
            s.ProxyPort = proxy.Port;
            s.ProxyUserName = user ?? "";
        });
    }

    [Fact]
    public async Task HttpProxyCarriesEveryConnection()
    {
        string source = Files.Make("p.bin", 3_000_000);
        using var web = Web();
        using var proxy = new PyServer("proxyserver.py", ["--mode", "http"]);
        UseProxy(ProxyKind.Http, proxy);
        string saved = await Download(Url(web, "p.bin"), Fixed(3));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(proxy.LogLines().Count(l => l == $"HTTP http://127.0.0.1:{web.Port}/p.bin") >= 3, string.Join("\n", proxy.LogLines()));
    }

    [Fact]
    public async Task HttpProxyWithLogin()
    {
        string source = Files.Make("pa.bin", 1_000_000);
        using var web = Web();
        using var proxy = new PyServer("proxyserver.py", ["--mode", "http", "--user", "pu", "--password", "pp"]);
        UseProxy(ProxyKind.Http, proxy, "pu", "pp");
        string saved = await Download(Url(web, "pa.bin"), Fixed(2));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.Contains(proxy.LogLines(), l => l.StartsWith("HTTP "));

        UseProxy(ProxyKind.Http, proxy, "pu", "wrong");
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(web, "pa.bin")));
        Assert.Equal(407, e.StatusCode);
    }

    [Theory]
    [InlineData(ProxyKind.Socks5, null)]
    [InlineData(ProxyKind.Socks5, "su")]
    [InlineData(ProxyKind.Socks4, null)]
    public async Task SocksProxy(ProxyKind kind, string? user)
    {
        string source = Files.Make("s.bin", 2_000_000);
        using var web = Web();
        using var proxy = new PyServer("proxyserver.py", user is null ? ["--mode", "socks"] : ["--mode", "socks", "--user", user, "--password", "sp"]);
        UseProxy(kind, proxy, user, "sp");
        string saved = await Download(Url(web, "s.bin"), Fixed(2));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        string tag = kind == ProxyKind.Socks5 ? "SOCKS5" : "SOCKS4";
        Assert.Contains($"{tag} 127.0.0.1:{web.Port}", proxy.LogLines());
        Assert.DoesNotContain("AUTH-FAILED", proxy.LogLines());
    }

    [Fact]
    public async Task BypassAndNoneGoDirect()
    {
        string source = Files.Make("d.bin", 500_000);
        using var web = Web();
        using var proxy = new PyServer("proxyserver.py", ["--mode", "http"]);
        Configure(s => { s.Mode = ProxyMode.Manual; s.ProxyHost = "127.0.0.1"; s.ProxyPort = proxy.Port; s.Bypass = ["<local>"]; });
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(Url(web, "d.bin"), Fixed(1), "d1.bin")));
        Configure(s => { s.Mode = ProxyMode.None; s.ProxyHost = "127.0.0.1"; s.ProxyPort = proxy.Port; });
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(Url(web, "d.bin"), Fixed(1), "d2.bin")));
        Assert.Empty(proxy.LogLines());
    }

    [Fact]
    public async Task DeadProxyFailsClearly()
    {
        using var web = Web();
        Files.Make("x.bin", 10);
        Configure(s => { s.Mode = ProxyMode.Manual; s.Kind = ProxyKind.Socks5; s.ProxyHost = "127.0.0.1"; s.ProxyPort = 1; });
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(web, "x.bin"), timeout: TimeSpan.FromSeconds(5)));
        Assert.Equal(HaulErrorKind.Network, e.Kind);
    }
}

public sealed class NetTestsAuth : NetTestBase
{
    PyServer Web(params string[] extra) => new("netserver.py", [Files.Served, .. extra]);

    static Uri Url(PyServer s, string name) => new($"http://127.0.0.1:{s.Port}/{name}");

    void Login(PyServer server, string user, string password, string path = "")
    {
        var login = new SiteLogin { Site = $"127.0.0.1:{server.Port}{path}", UserName = user, AllowUnencrypted = true };
        Secrets.Write(login.Target, user, password);
        Configure(s => s.Logins.Add(login));
    }

    [Theory]
    [InlineData("basic")]
    [InlineData("digest")]
    public async Task SiteLoginAnswersTheChallenge(string scheme)
    {
        string source = Files.Make("a.bin", 2_000_000);
        using var web = Web("--auth", scheme, "--user", "dora", "--password", "explorer");

        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(web, "a.bin")));
        Assert.Equal(401, e.StatusCode);

        Login(web, "dora", "explorer");
        string saved = await Download(Url(web, "a.bin"), Fixed(3));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));

        Login(web, "dora", "wrong");
        var wrong = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(web, "a.bin")));
        Assert.Equal(401, wrong.StatusCode);
    }

    [Fact]
    public async Task PathPrefixLimitsTheLogin()
    {
        Directory.CreateDirectory(Path.Combine(Files.Served, "members"));
        string source = Files.Make(Path.Combine("members", "m.bin"), 100_000);
        using var web = Web("--auth", "basic", "--user", "u", "--password", "p", "--protect", "/members");
        Login(web, "u", "p", "/members");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(Url(web, "members/m.bin"), Fixed(1))));
        Login(web, "u", "p", "/other");
        await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(web, "members/m.bin")));
    }

    [Fact]
    public async Task LoginFollowsRedirectsOnlyToTheSameSite()
    {
        string source = Files.Make("r.bin", 300_000);
        using var other = Web("--auth", "basic", "--user", "u", "--password", "p");
        using var jumpAway = Web("--redirect-to", $"http://127.0.0.1:{other.Port}/");
        // Login only for the first server: its redirect to another site (port) must not carry the password.
        Login(jumpAway, "u", "p");
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(jumpAway, "r/r.bin")));
        Assert.Equal(401, e.StatusCode);
        Assert.NotEmpty(other.LogLines());
        Assert.All(other.LogLines(), l => Assert.EndsWith("auth=no", l));

        // A redirect within the same site keeps the login.
        using var same = Web("--auth", "basic", "--user", "u", "--password", "p", "--protect", "/r.bin", "--redirect-to", "self");
        Login(same, "u", "p");
        var info = await Prober.ProbeAsync(Url(same, "r/r.bin"));
        Assert.Equal(300_000, info.Size);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(Url(same, "r/r.bin"), Fixed(2))));
        Assert.Contains(same.LogLines(), l => l.StartsWith("GET /r.bin ") && l.EndsWith("auth=yes"));
    }
}

public sealed class NetTestsAdaptive : IDisposable
{
    readonly TestFiles _files = new();

    [Theory]
    [InlineData("0.6", "1")]
    // The probe's and the first download connection answer at once, every later one lags 1.5 s: the old ramp
    // (measuring about 0.25–1 s after a change) saw no gain from the 2nd connection and stayed at 1.
    [InlineData("1.5", "3")]
    public async Task RampReachesFourWhenNewConnectionsStartSlowly(string delay, string delayFrom)
    {
        // New connections wait this long for their first byte (a far-away server); each connection gets 500 KB/s,
        // slow enough that the Python server is never the bottleneck on small CI machines. Reaching 4 takes about
        // 7 s and 6–7 MB, so 16 MB leaves room.
        string source = _files.Make("far.bin", 16_000_000);
        using var server = new PyServer("netserver.py",
            [_files.Served, "--per-conn", "500K", "--first-byte-delay", delay, "--delay-from", delayFrom], withLog: false);
        var d = new SegmentedDownload(new Uri($"http://127.0.0.1:{server.Port}/far.bin"), Path.Combine(_files.Out, "far.bin"));
        string saved = await d.RunAsync().WaitAsync(TimeSpan.FromSeconds(120));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        Assert.True(d.BestConnections >= 4, $"learned {d.BestConnections} connections");
    }

    public void Dispose() => _files.Dispose();
}
