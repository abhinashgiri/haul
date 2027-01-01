using System.Net;
using Haul.Core.App;
using Haul.Core.Net;

namespace Haul.Core.Tests;

/// <summary>Redirect header leaks, unencrypted logins, FTPS downgrade, FTP abort draining, per-download logins.</summary>
public sealed class NetTestsSecurity : NetTestBase
{
    PyServer Web(params string[] extra) => new("netserver.py", [Files.Served, .. extra]);
    PyServer Ftp(params string[] extra) => new("ftpserver.py", [Files.Served, .. extra]);
    static Uri Url(PyServer s, string name, string scheme = "http") => new($"{scheme}://127.0.0.1:{s.Port}/{name}");

    static Dictionary<string, string> BrowserHeaders() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cookie"] = "session=s3cr3t",
        ["Authorization"] = "Bearer tok3n",
        ["Referer"] = "http://page.test/",
    };

    // MARK: A. redirects

    [Fact]
    public async Task CookiesAndAuthorizationNeverFollowARedirectToAnotherSite()
    {
        string source = Files.Make("c.bin", 400_000);
        using var other = Web();
        using var jump = Web("--redirect-to", $"http://127.0.0.1:{other.Port}/");

        var info = await Prober.ProbeAsync(Url(jump, "r/c.bin"), BrowserHeaders());
        Assert.Equal($"http://127.0.0.1:{other.Port}/c.bin", info.FinalUrl.AbsoluteUri);
        var saved = await new SegmentedDownload(Url(jump, "r/c.bin"), Path.Combine(Files.Out, "c.bin"),
            new SegmentedDownload.Options { Connections = 2, Adaptive = false, MinSegmentSize = 64 * 1024, Headers = BrowserHeaders() }).RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));

        var lines = other.LogLines();
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.Contains("cookie=- ", l));
        Assert.All(lines, l => Assert.EndsWith("auth=no", l));
        // The first site saw them (they were meant for it).
        Assert.All(jump.LogLines(), l => Assert.Contains("cookie=session=s3cr3t ", l));
    }

    [Fact]
    public async Task SameSiteRedirectKeepsCookiesAndRangesReachTheFinalUrl()
    {
        string source = Files.Make("k.bin", 1_000_000);
        using var web = Web("--redirect-to", "self");
        var info = await Prober.ProbeAsync(Url(web, "r/k.bin"), BrowserHeaders());
        Assert.Equal($"http://127.0.0.1:{web.Port}/k.bin", info.FinalUrl.AbsoluteUri);
        Assert.True(info.AcceptsRanges);
        var saved = await new SegmentedDownload(Url(web, "r/k.bin"), Path.Combine(Files.Out, "k.bin"),
            new SegmentedDownload.Options { Connections = 3, Adaptive = false, MinSegmentSize = 64 * 1024, Headers = BrowserHeaders() }).RunAsync();
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
        var finalHits = web.LogLines().Where(l => l.StartsWith("GET /k.bin ")).ToList();
        Assert.True(finalHits.Count >= 3, string.Join("\n", web.LogLines()));
        Assert.All(finalHits, l => Assert.Contains("cookie=session=s3cr3t ", l));
        Assert.Contains(finalHits, l => l.Contains("range=bytes=") && !l.Contains("range=bytes=0-0 "));
    }

    [Fact]
    public async Task RedirectLoopsStopAfterTen()
    {
        Files.Make("x.bin", 10);
        using var web = Web("--redirect-to", "self");
        string path = string.Concat(Enumerable.Repeat("r/", 12)) + "x.bin";
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(web, path)));
        Assert.Equal(302, e.StatusCode);
        Assert.Equal(RedirectHandler.MaxRedirects + 1, web.LogLines().Length);
        // Ten hops are fine.
        var ok = await Prober.ProbeAsync(Url(web, string.Concat(Enumerable.Repeat("r/", 10)) + "x.bin"));
        Assert.Equal(10, ok.Size);
    }

    [Theory]
    [InlineData("http://a.test/x", "http://a.test:80/y", true)]
    [InlineData("http://a.test/x", "https://a.test/x", false)]
    [InlineData("https://a.test/x", "http://a.test/x", false)]
    [InlineData("http://a.test/x", "http://a.test:8080/x", false)]
    [InlineData("http://a.test/x", "http://b.a.test/x", false)]
    [InlineData("http://A.test/x", "http://a.TEST/x", true)]
    public void Origins(string a, string b, bool same) => Assert.Equal(same, RedirectHandler.SameOrigin(new Uri(a), new Uri(b)));

    // MARK: C. saved logins only over encrypted connections unless allowed

    [Fact]
    public async Task SavedLoginIsNotSentOverPlainHttpUnlessAllowed()
    {
        Files.Make("p.bin", 1000);
        using var web = Web("--auth", "basic", "--user", "u", "--password", "p");
        var login = new SiteLogin { Site = $"127.0.0.1:{web.Port}", UserName = "u" };
        Secrets.Write(login.Target, "u", "p");
        Configure(s => s.Logins.Add(login));
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(web, "p.bin")));
        Assert.Equal(401, e.StatusCode);
        Assert.All(web.LogLines(), l => Assert.EndsWith("auth=no", l));

        Assert.Null(NetworkConfig.Current.LoginFor(new Uri($"http://127.0.0.1:{web.Port}/p.bin")));
        Assert.Equal("p", NetworkConfig.Current.LoginFor(new Uri($"https://127.0.0.1:{web.Port}/p.bin"))?.Password);
        // A port in the entry must match.
        Assert.Null(NetworkConfig.Current.LoginFor(new Uri("https://127.0.0.1:1/p.bin")));

        login.AllowUnencrypted = true;
        Configure(s => s.Logins.Add(login));
        Assert.Equal(1000, (await Prober.ProbeAsync(Url(web, "p.bin"))).Size);
    }

    [Fact]
    public async Task SavedFtpLoginIsNotSentOverPlainFtpUnlessAllowed()
    {
        Files.Make("f.bin", 1000);
        using var server = Ftp("--user", "carol", "--password", "pw");
        var login = new SiteLogin { Site = $"127.0.0.1:{server.Port}", UserName = "carol" };
        Secrets.Write(login.Target, "carol", "pw");
        Configure(s => s.Logins.Add(login));
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(server, "f.bin", "ftp")));
        Assert.Equal(HaulErrorKind.LoginFailed, e.Kind);
        Assert.Contains("LOGIN-FAILED anonymous", server.LogLines());
    }

    // MARK: B. FTPS never falls back to plain data

    [Fact]
    public async Task FtpsRefusingProtectedDataFails()
    {
        Files.Make("t.bin", 1000);
        var (cert, key) = TestCertificate.WritePem(Files.Root);
        using var server = Ftp("--tls-cert", cert, "--tls-key", key, "--refuse-prot");
        FtpSession.CertificateValidation = (_, _, _, _) => true;
        var e = await Assert.ThrowsAsync<HaulException>(() => Prober.ProbeAsync(Url(server, "t.bin", "ftps")));
        Assert.Contains("won't download an ftps:// link unencrypted", e.Message);
        Assert.Equal(534, e.StatusCode);
    }

    // MARK: D. aborted transfers leave the session in sync

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 426 and then 226
    public async Task SessionIsReusableAfterAnAbortedTransfer(bool doubleReply)
    {
        string source = Files.Make("a.bin", 2_000_000, seed: 4);
        byte[] expected = File.ReadAllBytes(source);
        using var server = doubleReply ? Ftp("--per-conn", "1M", "--abort-double") : Ftp("--per-conn", "1M");
        var url = Url(server, "a.bin", "ftp");
        using var session = await FtpSession.OpenAsync(url, TimeSpan.FromSeconds(10), CancellationToken.None);
        var buffer = new byte[100_000];

        for (int round = 0; round < 3; round++)
        {
            var data = await session.RetrieveAsync("a.bin", round * 300_000, CancellationToken.None);
            await data.ReadExactlyAsync(buffer.AsMemory(0, 50_000));
            Assert.Equal(expected.AsSpan(round * 300_000, 50_000).ToArray(), buffer.AsSpan(0, 50_000).ToArray());
            await session.AbortTransferAsync();
            Assert.False(session.Broken, $"round {round}");
        }
        // A whole transfer afterwards reads the right bytes and the right final reply.
        var rest = await session.RetrieveAsync("a.bin", 1_900_000, CancellationToken.None);
        using var copy = new MemoryStream();
        await rest.CopyToAsync(copy);
        await session.FinishTransferAsync(CancellationToken.None);
        Assert.Equal(expected.AsSpan(1_900_000).ToArray(), copy.ToArray());
        Assert.Single(server.LogLines(), l => l.StartsWith("LOGIN "));
    }

    [Fact]
    public async Task EngineWithDoubleAbortRepliesStaysByteIdentical()
    {
        string source = Files.Make("d.bin", 3_000_000, seed: 8);
        using var server = Ftp("--per-conn", "1M", "--abort-double");
        var saved = await Download(Url(server, "d.bin", "ftp"), Fixed(4));
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    // MARK: per-download logins

    [Fact]
    public void StripUserInfoAndDownloadCredentials()
    {
        var clean = Http.StripUserInfo(new Uri("ftp://bob:p%40ss@host:2121/dir/a.bin"), out var credential);
        Assert.Equal("ftp://host:2121/dir/a.bin", clean.AbsoluteUri);
        Assert.Equal(("bob", "p@ss"), (credential!.UserName, credential.Password));
        Assert.Same(clean, Http.StripUserInfo(clean, out var none));
        Assert.Null(none);

        DownloadCredentials.Save("id-1", credential, Secrets);
        Assert.Equal("p@ss", DownloadCredentials.Load("id-1", Secrets)?.Password);
        Assert.Equal("p@ss", DownloadCredentials.Load("id-1")?.Password); // the configured store
        DownloadCredentials.Delete("id-1");
        Assert.Null(DownloadCredentials.Load("id-1", Secrets));
        Assert.Equal("Haul:download:id-1", SecretTargets.Download("id-1"));
    }

    [Fact]
    public async Task EngineUsesTheDownloadsOwnLogin()
    {
        string source = Files.Make("own.bin", 500_000);
        using var ftp = Ftp("--user", "dan", "--password", "pw1");
        var options = Fixed(2);
        options.Credential = new NetworkCredential("dan", "pw1");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(Url(ftp, "own.bin", "ftp"), options, "own-ftp.bin")));
        Assert.Contains("LOGIN dan", ftp.LogLines());

        using var web = Web("--auth", "digest", "--user", "dan", "--password", "pw1");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(await Download(Url(web, "own.bin"), options, "own-http.bin")));

        // Not for another site after a redirect.
        using var jump = Web("--redirect-to", $"http://127.0.0.1:{web.Port}/");
        var e = await Assert.ThrowsAsync<HaulException>(() =>
            Prober.ProbeAsync(Url(jump, "r/own.bin"), null, null, new NetworkCredential("dan", "pw1")));
        Assert.Equal(401, e.StatusCode);
    }

    // MARK: 6. user agent

    [Fact]
    public async Task CustomUserAgentUnlessTheBrowserSentOne()
    {
        Files.Make("u.bin", 1000);
        using var web = Web();
        await Prober.ProbeAsync(Url(web, "u.bin"));
        Assert.Contains("ua=Haul/", web.LogLines().Last());

        Configure(s => s.UserAgent = "Mozilla/5.0 Custom");
        Assert.Equal("Mozilla/5.0 Custom", Http.UserAgent);
        await Prober.ProbeAsync(Url(web, "u.bin"));
        Assert.Contains("ua=Mozilla/5.0_Custom ", web.LogLines().Last());

        await Prober.ProbeAsync(Url(web, "u.bin"), new Dictionary<string, string> { ["User-Agent"] = "BrowserUA" });
        Assert.Contains("ua=BrowserUA ", web.LogLines().Last());

        Assert.Equal(["--user-agent", "Mozilla/5.0 Custom"], Http.YtdlpNetworkArguments());
        Configure(s => { s.UserAgent = "bad\r\nX-Injected: 1"; s.Mode = ProxyMode.None; });
        Assert.Equal(Http.DefaultUserAgent, Http.UserAgent);
        Assert.Matches(@"^Haul/\d+\.\d+\.\d+$", Http.UserAgent);
        Assert.Equal(["--proxy", ""], Http.YtdlpNetworkArguments());
        Assert.NotNull(Http.CurrentNetwork.ValidateUserAgent());
    }

    // MARK: 14. Windows login only for listed sites

    [Fact]
    public void WindowsLoginOnlyForListedSites()
    {
        Configure(s => s.IntegratedLoginSites = ["intranet.corp", "*.lan", "<local>"]);
        var creds = NetworkConfig.Current.Credentials;
        Assert.Same(CredentialCache.DefaultNetworkCredentials, creds.GetCredential(new Uri("http://intranet.corp/a"), "Negotiate"));
        Assert.Same(CredentialCache.DefaultNetworkCredentials, creds.GetCredential(new Uri("https://wiki.intranet.corp/a"), "NTLM"));
        Assert.Same(CredentialCache.DefaultNetworkCredentials, creds.GetCredential(new Uri("http://nas.lan/a"), "Kerberos"));
        Assert.Same(CredentialCache.DefaultNetworkCredentials, creds.GetCredential(new Uri("http://fileserver/a"), "Negotiate"));
        Assert.Null(creds.GetCredential(new Uri("https://example.com/a"), "Negotiate"));
        Assert.Null(creds.GetCredential(new Uri("https://notintranet.corp/a"), "NTLM"));
        Assert.Null(creds.GetCredential(new Uri("http://intranet.corp/a"), "Basic")); // never as a password
        Assert.True(NetworkConfig.Current.UsesWindowsLogin(new Uri("http://intranet.corp/")));

        Configure(_ => { });
        Assert.Null(NetworkConfig.Current.Credentials.GetCredential(new Uri("http://intranet.corp/a"), "Negotiate"));
    }

    // MARK: 15. ignore the modification time when resuming

    async Task<(bool Resumed, string Saved)> PauseTouchResume(PyServer web, string name, bool? ignore, bool settingInstead = false)
    {
        string source = Path.Combine(Files.Served, name);
        string destination = Path.Combine(Files.Out, name);
        var first = new SegmentedDownload(Url(web, name), destination, Fixed(2));
        long got = 0;
        first.OnProgress = p => Interlocked.Exchange(ref got, p.Received);
        var run = first.RunAsync();
        while (Interlocked.Read(ref got) < 600_000)
        {
            Assert.False(run.IsCompleted, "finished before the pause");
            await Task.Delay(20);
        }
        first.Pause();
        await Assert.ThrowsAsync<HaulException>(() => run);

        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours(3)); // same bytes, new date
        File.WriteAllText(web.LogPath!, "");
        var options = Fixed(2);
        if (settingInstead) Configure(s => s.IgnoreModifiedTimeOnResume = true);
        else options.IgnoreModifiedTime = ignore;
        string saved = await new SegmentedDownload(Url(web, name), destination, options).RunAsync();
        // A restart asks for the file from byte 0 again (beyond the probe's single byte).
        bool restarted = web.LogLines().Any(l => l.Contains("range=bytes=0-") && !l.Contains("range=bytes=0-0 "));
        return (!restarted, saved);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("weak")]
    public async Task IgnoringTheModificationTimeResumes(string etag)
    {
        string source = Files.Make("m.bin", 3_000_000, seed: 6);
        using var web = Web("--etag", etag, "--per-conn", "500K");
        var (resumed, saved) = await PauseTouchResume(web, "m.bin", ignore: true);
        Assert.True(resumed, "should resume when only the date changed");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task IgnoringTheModificationTimeComesFromTheNetworkSetting()
    {
        string source = Files.Make("n.bin", 3_000_000, seed: 7);
        using var web = Web("--etag", "none", "--per-conn", "500K");
        var (resumed, saved) = await PauseTouchResume(web, "n.bin", ignore: null, settingInstead: true);
        Assert.True(resumed);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task ByDefaultAChangedDateStartsOver()
    {
        string source = Files.Make("o.bin", 3_000_000, seed: 2);
        using var web = Web("--etag", "none", "--per-conn", "500K");
        var (resumed, saved) = await PauseTouchResume(web, "o.bin", ignore: null);
        Assert.False(resumed, "a new Last-Modified must restart by default");
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }

    [Fact]
    public async Task AChangedStrongETagStillStartsOverWhenIgnoringTheDate()
    {
        string source = Files.Make("s.bin", 3_000_000, seed: 3);
        using var web = Web("--etag", "strong", "--per-conn", "500K"); // its ETag contains the date
        var (resumed, saved) = await PauseTouchResume(web, "s.bin", ignore: true);
        Assert.False(resumed);
        Assert.Equal(TestFiles.Sha(source), TestFiles.Sha(saved));
    }
}
