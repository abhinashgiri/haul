using Haul.Core;
using Xunit;

namespace Haul.Core.Tests;

/// <summary>Blocked, removed and broken helper programs, with injected failures (the real thing: tests/blocked_helpers_e2e.py).</summary>
public class HelperTests
{
    const string Ytdlp = @"C:\Users\me\AppData\Local\Haul\bin\yt-dlp.exe";

    static ChildProcess.Result Failed(string stderr, int code = 1) => new(code, "", stderr);

    static string PythonDll(string windowsText) =>
        $"[PYI-4242:ERROR] Failed to load Python DLL 'C:\\Users\\me\\AppData\\Local\\Temp\\_MEI42\\python313.dll'.\r\nLoadLibrary: {windowsText}\r\n";

    static string Import(string windowsText) =>
        "Traceback (most recent call last):\r\n  File \"__main__.py\", line 1, in <module>\r\n" +
        $"ImportError: DLL load failed while importing _ssl: {windowsText}\r\n[PYI-77:ERROR] Failed to execute script '__main__' due to unhandled exception!\r\n";

    [Theory]
    [InlineData(4551, HelperCause.BlockedByPolicy)]
    [InlineData(4556, HelperCause.BlockedByPolicy)]
    [InlineData(4557, HelperCause.BlockedByPolicy)]
    [InlineData(4559, HelperCause.BlockedByPolicy)]
    [InlineData(4580, HelperCause.BlockedByPolicy)]
    [InlineData(4582, HelperCause.BlockedByPolicy)]
    [InlineData(1260, HelperCause.BlockedByPolicy)]
    [InlineData(577, HelperCause.BlockedByPolicy)]
    [InlineData(225, HelperCause.BlockedByAntivirus)]
    [InlineData(226, HelperCause.BlockedByAntivirus)]
    [InlineData(5, HelperCause.AccessDenied)]
    [InlineData(2, HelperCause.Missing)]
    [InlineData(193, HelperCause.Broken)]
    public void StartErrorsAreRecognised(int code, HelperCause cause)
    {
        var p = HelperProblem.FromStartError(Ytdlp, code, "windows text");
        Assert.Equal(("yt-dlp", cause), (p.Helper, p.Cause));
        Assert.Contains("yt-dlp.exe", p.Message);
        Assert.Contains("video pages can't be downloaded", p.Message);
        Assert.Contains("Normal file downloads still work", p.Message);
    }

    [Fact]
    public void MessagesNeverSuggestSwitchingProtectionOff()
    {
        foreach (string helper in HelperMonitor.Names)
            foreach (var cause in Enum.GetValues<HelperCause>())
                foreach (string? part in new[] { null, "python313.dll" })
                    foreach (int code in new[] { 0, 4551, 4556, 4559 })
                    {
                        string m = new HelperProblem(helper, cause, part, code).Message;
                        Assert.Contains(helper + ".exe", m);
                        foreach (string word in new[] { "turn off", "switch off", "disable", "exclusion", "Run anyway" })
                            Assert.DoesNotContain(word, m, StringComparison.OrdinalIgnoreCase);
                    }
    }

    [Theory]
    [InlineData("An Application Control policy has blocked this file.", HelperCause.BlockedByPolicy)]
    [InlineData("This program is blocked by group policy. For more information, contact your system administrator.", HelperCause.BlockedByPolicy)]
    [InlineData("Operation did not complete successfully because the file contains a virus or potentially unwanted software.", HelperCause.BlockedByAntivirus)]
    [InlineData("Access is denied.", HelperCause.AccessDenied)]
    [InlineData("The specified module could not be found.", HelperCause.Broken)]
    public void UnpackedPartOfYtdlpBlocked(string windowsText, HelperCause cause)
    {
        var dll = HelperProblem.FromRun(Ytdlp, Failed(PythonDll(windowsText)));
        Assert.Equal((cause, "python313.dll"), (dll!.Cause, dll.Part));
        Assert.Contains("python313.dll", dll.Message);
        var pyd = HelperProblem.FromRun(Ytdlp, Failed(Import(windowsText)));
        Assert.Equal((cause, "_ssl.pyd"), (pyd!.Cause, pyd.Part));
    }

    [Fact]
    public void WindowsTextInAnotherLanguageIsRecognised()
    {
        const string hindi = "किसी अनुप्रयोग नियंत्रण नीति ने इस फ़ाइल को अवरोधित किया है";
        var p = HelperProblem.FromRun(Ytdlp, Failed(PythonDll(hindi + "।")), code => code == 4551 ? hindi + "." : null);
        Assert.Equal((HelperCause.BlockedByPolicy, 4551L), (p!.Cause, p.Code));
    }

    [Theory]
    [InlineData(0xC0E90002, HelperCause.BlockedByPolicy)]
    [InlineData(0xC0000428, HelperCause.BlockedByPolicy)]
    [InlineData(0xC0000906, HelperCause.BlockedByAntivirus)]
    [InlineData(0xC0000022, HelperCause.AccessDenied)]
    [InlineData(0xC0000135, HelperCause.Broken)]
    public void ExitStatusFromWindowsLoader(uint status, HelperCause cause) =>
        Assert.Equal(cause, HelperProblem.FromRun(@"C:\x\ffmpeg.exe", Failed("", unchecked((int)status)))!.Cause);

    [Theory]
    [InlineData("ERROR: [youtube] abc: Video unavailable", 1)]
    [InlineData("ERROR: Unsupported URL: https://example.com/", 1)]
    [InlineData("Traceback (most recent call last):\nKeyError: 'x'\n[PYI-9:ERROR] Failed to execute script '__main__' due to unhandled exception!", 1)]
    [InlineData("ERROR: unable to download: [WinError 10061] No connection could be made", 1)]
    [InlineData("", -1)]
    public void OrdinaryFailuresAreNotHelperProblems(string stderr, int code) =>
        Assert.Null(HelperProblem.FromRun(Ytdlp, Failed(stderr, code)));

    [Fact]
    public void UnpackedLayoutWithPartsBlockedOrRemoved()
    {
        string dir = Directory.CreateTempSubdirectory("haul-onedir").FullName;
        try
        {
            string dll = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "_internal")).FullName, "python313.dll");
            string Says(string why) => $"[PYI-5:ERROR] Failed to load Python DLL '{dll}'.\r\nLoadLibrary: {why}\r\n";
            var gone = HelperProblem.FromRun(Ytdlp, Failed(Says("The specified module could not be found.")));
            Assert.Equal((HelperCause.Missing, "python313.dll"), (gone!.Cause, gone.Part));
            Assert.Contains("python313.dll) is missing", gone.Message);
            File.WriteAllText(dll, "x");
            var blocked = HelperProblem.FromRun(Ytdlp, Failed(Says("An Application Control policy has blocked this file.")));
            Assert.Equal((HelperCause.BlockedByPolicy, "python313.dll"), (blocked!.Cause, blocked.Part));
        }
        finally { Directory.Delete(dir, true); }
        var module = HelperProblem.FromRun(Ytdlp, Failed("Traceback (most recent call last):\r\n  File \"ssl.py\", line 100, in <module>\r\n" +
            "ModuleNotFoundError: No module named '_ssl'\r\n[PYI-5:ERROR] Failed to execute script '__main__' due to unhandled exception!\r\n"));
        Assert.Equal((HelperCause.Missing, "_ssl"), (module!.Cause, module.Part));
        Assert.Equal(HelperCause.Broken, HelperProblem.FromRun(Ytdlp, Failed("Fatal Python error: init_fs_encoding: failed to get the Python codec\n"))!.Cause);
    }

    [Fact]
    public async Task PartRemovedFromUnpackedYtdlpIsNoticed()
    {
        string dir = Directory.CreateTempSubdirectory("haul-onedir").FullName;
        try
        {
            string exe = Path.Combine(dir, "yt-dlp.exe"), part = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "_internal")).FullName, "_ssl.pyd");
            File.WriteAllText(exe, "x");
            File.WriteAllText(part, "x");
            int runs = 0;
            var m = new HelperMonitor(_ => exe, (_, _, _) => { runs++; return Task.FromResult(Works("yt-dlp")); });
            await m.CheckAsync("yt-dlp");
            await m.CheckAsync("yt-dlp");
            Assert.Equal(1, runs);
            File.Delete(part);
            await m.CheckAsync("yt-dlp");
            Assert.Equal(2, runs);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LoaderThatCannotUnpack()
    {
        var p = HelperProblem.FromRun(Ytdlp, Failed("[PYI-9:ERROR] Could not create temporary directory!\n"));
        Assert.Equal(HelperCause.Broken, p!.Cause);
        Assert.Contains("Could not create temporary directory!", p.Message);
    }

    [Fact]
    public void SuccessfulRunIsNeverAProblem() =>
        Assert.Null(HelperProblem.FromRun(Ytdlp, new(0, "", PythonDll("Access is denied."))));

    // The monitor

    static HelperMonitor Monitor(Func<string, ChildProcess.Result> run, Func<string, string?>? find = null, List<string>? started = null) =>
        new(find ?? (n => $"/tools/{n}.exe"), (path, _, _) =>
        {
            string name = Path.GetFileNameWithoutExtension(path);
            started?.Add(name);
            return Task.FromResult(run(name));
        });

    static ChildProcess.Result Works(string name) => new(0, name == "yt-dlp" ? "2026.12.06\n" : $"{name} version 8.1.4 Copyright\nmore\n", "");

    [Fact]
    public async Task AllWorking()
    {
        var m = Monitor(Works);
        await m.CheckAllAsync();
        Assert.Empty(m.Problems);
        Assert.Equal(HelperMonitor.Names, m.Statuses.Select(s => s.Name));
        Assert.Equal("8.1.4", m.Statuses[0].Version);
        Assert.Equal("2026.12.06", m.Statuses[3].Version);
    }

    [Theory]
    [InlineData("yt-dlp")]
    [InlineData("ffmpeg")]
    [InlineData("ffprobe")]
    [InlineData("qjs")]
    public async Task OneBlockedAtATime(string blocked)
    {
        var m = Monitor(n => n == blocked ? throw HelperProblem.FromStartError(n + ".exe", 4551).ToException() : Works(n));
        int changes = 0;
        m.Changed += () => changes++;
        await m.CheckAllAsync();
        Assert.Equal(blocked, Assert.Single(m.Problems).Helper);
        Assert.Equal(4, changes);
        var e = await Assert.ThrowsAsync<HaulException>(() => m.RequireAsync(blocked));
        Assert.Equal(HaulErrorKind.Tool, e.Kind);
        Assert.Contains(blocked + ".exe", e.Message);
        Assert.Equal(blocked, HelperProblem.In(new AggregateException(e))!.Helper);
    }

    [Fact]
    public async Task MissingHelper()
    {
        var m = Monitor(Works, n => n == "ffmpeg" ? null : "/tools/" + n);
        await m.CheckAllAsync();
        Assert.Equal(HelperCause.Missing, Assert.Single(m.Problems).Cause);
    }

    [Fact]
    public async Task WorkingHelpersAreNotStartedAgainButBlockedOnesAre()
    {
        bool blocked = true;
        List<string> started = [];
        var m = Monitor(n => n == "qjs" && blocked ? throw HelperProblem.FromStartError("qjs.exe", 4551).ToException() : Works(n), started: started);
        await m.CheckAllAsync();
        started.Clear();
        await m.CheckAllAsync();
        Assert.Equal(["qjs"], started);
        blocked = false;   // Windows allows it now
        await m.CheckAllAsync();
        Assert.Empty(m.Problems);
        started.Clear();
        await m.CheckAllAsync(force: true);
        Assert.Equal(4, started.Count);
    }

    [Fact]
    public async Task SavedResultsAreReusedForYtdlp()
    {
        string file = Path.Combine(Path.GetTempPath(), $"haul-helpers-{Guid.NewGuid():N}.json");
        try
        {
            var first = Monitor(n => n == "ffmpeg" ? throw HelperProblem.FromStartError("ffmpeg.exe", 4551).ToException() : Works(n));
            await first.CheckAllAsync();
            first.Save(file);
            Assert.Contains("\"message\": \"Windows blocked ffmpeg.exe", File.ReadAllText(file));

            List<string> started = [];
            var second = Monitor(Works, started: started);
            second.Load(file);
            Assert.Equal(first.Problems, second.Problems);
            await second.CheckAllAsync();
            Assert.DoesNotContain("yt-dlp", started);
            Assert.Contains("ffmpeg", started);
            Assert.Empty(second.Problems);

            File.WriteAllText(file, "{ broken");
            new HelperMonitor().Load(file);   // ignored
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task SlowCheckIsNotAProblem()
    {
        var m = new HelperMonitor(n => "/tools/" + n, async (_, _, token) => { await Task.Delay(Timeout.Infinite, token); return new(0, "", ""); }, TimeSpan.FromMilliseconds(50));
        Assert.Equal(HelperState.Unsure, (await m.CheckAsync("yt-dlp")).State);
        Assert.Empty(m.Problems);
    }

    [Fact]
    public async Task YtdlpFailureNamesTheHelperItCouldNotStart()
    {
        var m = Monitor(n => n == "qjs" ? throw HelperProblem.FromStartError("qjs.exe", 4551).ToException() : Works(n));
        var e = await m.ExplainAsync("Requested format is not available", "ffmpeg", "qjs");
        Assert.StartsWith("Requested format is not available. Also: Windows blocked qjs.exe", e.Message);
        Assert.Equal("qjs", HelperProblem.In(e)!.Helper);
        Assert.Null(HelperProblem.In(await m.ExplainAsync("Video unavailable", "ffmpeg")));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=x", true)]
    [InlineData("https://youtu.be/x", true)]
    [InlineData("https://notyoutube.com/x", false)]
    [InlineData("https://vimeo.com/1", false)]
    public void OnlyYouTubeNeedsJavaScript(string url, bool needs) => Assert.Equal(needs, MediaDownload.NeedsJavaScript(new Uri(url)));

    [Fact]
    public async Task RealProcessThatCannotStart()
    {
        // A real refusal from the operating system: a file that isn't a program.
        string dir = Directory.CreateTempSubdirectory("haul-helper").FullName;
        try
        {
            string path = Path.Combine(dir, "ffmpeg.exe");
            File.WriteAllText(path, "not a program");
            var e = await Assert.ThrowsAsync<HaulException>(() => new ChildProcess(path, []).RunAsync());
            Assert.Equal("ffmpeg", HelperProblem.In(e)!.Helper);
            File.Delete(path);
            e = await Assert.ThrowsAsync<HaulException>(() => new ChildProcess(path, []).RunAsync());
            Assert.Equal(HelperCause.Missing, HelperProblem.In(e)!.Cause);
        }
        finally { Directory.Delete(dir, true); }
    }
}
