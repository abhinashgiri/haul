using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Haul.Core.Tests;

/// <summary>Firefox detection and copying only the extension itself (not its tools or notes).</summary>
public class AppCoreTestsExtensionSetup
{
    static BrowserLookup Fake(Dictionary<string, string> appPaths, HashSet<string> files) =>
        new(appPaths.GetValueOrDefault, p => files.Contains(p, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>
            {
                ["ProgramFiles"] = @"C:\Program Files", ["ProgramW6432"] = @"C:\Program Files",
                ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["LOCALAPPDATA"] = @"C:\Users\Ana\AppData\Local",
            }.GetValueOrDefault);

    [Fact]
    public void FindsFirefoxFromAppPathsOrTheUsualFolder()
    {
        Assert.Equal(@"D:\Apps\Firefox\firefox.exe",
            ExtensionSetup.FindFirefox(Fake(new() { ["firefox.exe"] = "\"D:\\Apps\\Firefox\\firefox.exe\"" }, [@"D:\Apps\Firefox\firefox.exe"])));
        // Stale App Paths entry: falls back to Program Files.
        Assert.Equal(@"C:\Program Files\Mozilla Firefox\firefox.exe",
            ExtensionSetup.FindFirefox(Fake(new() { ["firefox.exe"] = @"C:\Gone\firefox.exe" }, [@"C:\Program Files\Mozilla Firefox\firefox.exe"])));
        Assert.Null(ExtensionSetup.FindFirefox(Fake([], [])));
        // Firefox is not a Chromium browser: it never shows up in that list.
        Assert.Empty(ExtensionSetup.FindBrowsers(Fake([], [@"C:\Program Files\Mozilla Firefox\firefox.exe"])));
    }

    [Fact]
    public void SyncCopiesOnlyTheExtension()
    {
        string root = Path.Combine(Path.GetTempPath(), "haul-ext-" + Guid.NewGuid().ToString("N"));
        try
        {
            string source = Path.Combine(root, "src"), target = Path.Combine(root, "dst");
            foreach (var f in new[] { "manifest.json", "background.js", "icons/16.png", "FIREFOX.md", "tools/package.mjs", "dist/haul-firefox.xpi" })
            {
                string path = Path.Combine(source, f);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f);
            }
            Assert.Equal(3, ExtensionSetup.Sync(source, target));
            Assert.True(File.Exists(Path.Combine(target, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(target, "icons", "16.png")));
            Assert.False(File.Exists(Path.Combine(target, "FIREFOX.md")));
            Assert.False(Directory.Exists(Path.Combine(target, "tools")));
            Assert.False(Directory.Exists(Path.Combine(target, "dist")));
            Assert.Equal(0, ExtensionSetup.Sync(source, target));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}

/// <summary>Is the folder for "Load unpacked" complete, and repaired (or explained) when it isn't?</summary>
public sealed class ExtensionFolderCheckTests : IDisposable
{
    // Spaces and non-ASCII letters everywhere, like C:\Users\Zoë Nuñez 東京\AppData\Local\Haul\Browser Extension.
    readonly string _root = Path.Combine(Path.GetTempPath(), "haul-ext-" + Guid.NewGuid().ToString("N"), "Zoë Nuñez 東京");
    string Source => Path.Combine(_root, "Program Files", "BrowserExtension");
    string Target => Path.Combine(_root, "AppData Local", "Browser Extension");

    const string Manifest = """
        {"manifest_version":3,"name":"x","version":"1","icons":{"16":"icons/16.png"},"background":{"service_worker":"background.js"},
         "action":{"default_popup":"popup.html","default_icon":{"16":"icons/16.png","48":"icons/48.png"}},"options_ui":{"page":"popup.html"},
         "content_scripts":[{"matches":["http://*/*"],"js":["content.js"],"css":["content.css"]},{"js":["catch.js"]}]}
        """;
    static readonly string[] Files = ["background.js", "rules.js", "popup.html", "content.js", "content.css", "catch.js", "icons/16.png", "icons/48.png"];

    public ExtensionFolderCheckTests()
    {
        Write(Source, "manifest.json", Manifest);
        foreach (string f in Files) Write(Source, f, "content of " + f);
        Write(Source, "FIREFOX.md", "notes, not part of the extension");
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_root)!, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void Write(string folder, string file, string text)
    {
        string path = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    ExtensionFolderState Prepare() => ExtensionSetup.Prepare(Source, Target, attempts: 2, pause: TimeSpan.Zero);

    void AssertReady()
    {
        Assert.Null(Prepare().Problem);
        Assert.True(ExtensionSetup.Check(Source, Target).Ready);
        foreach (string f in Files) Assert.Equal("content of " + f, File.ReadAllText(Path.Combine(Target, f)));
        Assert.Empty(Directory.GetFiles(Target, "*.haul-new", SearchOption.AllDirectories));
    }

    [Fact]
    public void AMissingFolderIsReportedByCheckAndMadeByPrepare()
    {
        Assert.Contains("doesn't exist", ExtensionSetup.Check(Source, Target).Problem);
        Assert.False(Directory.Exists(Target));   // checking changes nothing
        AssertReady();
    }

    [Fact]
    public void AMissingBundledCopyIsSaidPlainlyEvenIfTheFolderLooksFine()
    {
        AssertReady();
        Directory.Delete(Source, true);
        var state = Prepare();
        Assert.False(state.Ready);
        Assert.Contains("missing from Haul's own folder", state.Problem);
        Assert.Contains("Install Haul again", state.Problem);
    }

    [Fact]
    public void ADamagedBundledCopyIsNotInstalled()
    {
        File.Delete(Path.Combine(Source, "catch.js"));
        Assert.Contains("Missing: catch.js", Prepare().Problem);
        Write(Source, "catch.js", "back");
        foreach (string bad in new[] { "", "{ not json", "[]", "{}" })
        {
            Write(Source, "manifest.json", bad);
            Assert.Contains("manifest.json can't be read", Prepare().Problem);
        }
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void AHalfCopiedFolderIsFinished()
    {
        Write(Target, "manifest.json", Manifest);
        Write(Target, "background.js", "content of");        // cut short
        Write(Target, "rules.js.haul-new", "left behind");   // Haul was killed while copying
        var state = ExtensionSetup.Check(Source, Target);
        Assert.Contains("background.js: not the same", state.Problem);
        Assert.Contains("missing", state.Problem);
        AssertReady();
    }

    [Fact]
    public void ATamperedFileIsRestoredAndExtraFilesStay()
    {
        AssertReady();
        Write(Target, "background.js", "CONTENT of background.js");   // same length
        Write(Target, "notes.txt", "mine");
        Assert.False(ExtensionSetup.Check(Source, Target).Ready);
        AssertReady();
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Target, "notes.txt")));
    }

    [Fact]
    public void ReadOnlyFilesAreReplaced()
    {
        // Read-only in the installed copy as well: the attribute must not stick to the user's copy.
        foreach (string f in Files) File.SetAttributes(Path.Combine(Source, f), FileAttributes.ReadOnly);
        AssertReady();
        string file = Path.Combine(Target, "background.js");
        Assert.False(new FileInfo(file).IsReadOnly);
        File.WriteAllText(file, "old version");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        AssertReady();
        foreach (string f in Files) File.SetAttributes(Path.Combine(Source, f), FileAttributes.Normal);
    }

    [Fact]
    public void AFileThatCannotBeReplacedIsNamedWithTheReasonAndRetryWorks()
    {
        AssertReady();
        string file = Path.Combine(Target, "background.js");
        File.WriteAllText(file, "old version");
        ExtensionFolderState state;
        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) state = Prepare();
        }
        else
        {
            var mode = File.GetUnixFileMode(Target);
            File.SetUnixFileMode(Target, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { state = Prepare(); }
            finally { File.SetUnixFileMode(Target, mode); }
        }
        Assert.False(state.Ready);
        Assert.Contains("background.js", state.Problem);
        Assert.Contains("in use", state.Problem);   // Windows says "sharing violation" or "access denied", depending on the call
        Assert.DoesNotContain("rules.js", state.Problem);
        AssertReady();
    }

    [Fact]
    public void AFileWhereTheFolderShouldBeIsExplained()
    {
        Write(Path.GetDirectoryName(Target)!, Path.GetFileName(Target), "in the way");
        var state = Prepare();
        Assert.False(state.Ready);
        Assert.Contains(Target, state.Problem);
    }

    [Fact]
    public void ManyBadFilesAreSummedUp()
    {
        Directory.CreateDirectory(Target);
        Assert.Contains("and 5 more", ExtensionSetup.Check(Source, Target).Problem);
    }

    [Fact]
    public async Task SyncingFromSeveralPlacesAtOnceIsFine()
    {
        var states = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(Prepare)));
        Assert.All(states, s => Assert.Null(s.Problem));
        AssertReady();
    }

    [Fact]
    public void ManifestFilesListsEverythingTheBrowserLoads()
    {
        string[] expected = ["icons/16.png", "background.js", "popup.html", "icons/48.png", "content.js", "content.css", "catch.js"];
        Assert.Equal(expected, ExtensionSetup.ManifestFiles(Encoding.UTF8.GetBytes(Manifest)));
        Assert.Equal(expected, ExtensionSetup.ManifestFiles(Encoding.UTF8.GetBytes("\uFEFF" + Manifest)));   // saved with a BOM
    }

    [Fact]
    public void TheRealExtensionIsComplete()
    {
        string real = Path.Combine(Repo(), "BrowserExtension");
        if (!Directory.Exists(real)) return;
        Assert.Null(ExtensionSetup.Prepare(real, Target).Problem);
    }

    [Fact]
    public async Task CopyingTriesAgainWhileTheClipboardIsBusy()
    {
        int calls = 0;
        string? clipboard = null;
        void Copy() { if (++calls < 3) throw new InvalidOperationException("CLIPBRD_E_CANT_OPEN"); clipboard = "x"; }
        Assert.True(await ExtensionSetup.CopyWithRetryAsync(Copy, () => clipboard == "x", 4, TimeSpan.Zero));
        Assert.Equal(3, calls);

        calls = 0;
        Assert.False(await ExtensionSetup.CopyWithRetryAsync(() => { calls++; throw new InvalidOperationException(); }, () => false, 4, TimeSpan.Zero));
        Assert.Equal(4, calls);
        // No error, but something else is on the clipboard: not "Copied".
        Assert.False(await ExtensionSetup.CopyWithRetryAsync(() => { }, () => false, 2, TimeSpan.Zero));
        // An error although it was copied (WPF does that).
        Assert.True(await ExtensionSetup.CopyWithRetryAsync(() => throw new InvalidOperationException(), () => true, 2, TimeSpan.Zero));
    }

    static string Repo([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", ".."));

    [Fact]
    public void TheGuidesSayTheSameAsTheSetupWindow()
    {
        string windows = Path.Combine(Repo(), "windows");
        if (!File.Exists(Path.Combine(windows, "GUIDE.md"))) return;
        // Same words; the guides may add bold, line breaks and other quotation marks.
        static string Plain(string text) => Regex.Replace(Regex.Replace(text, "[*`>“”\"]", ""), @"\s+", " ");
        string guide = Plain(File.ReadAllText(Path.Combine(windows, "GUIDE.md")));
        string byHand = Plain(File.ReadAllText(Path.Combine(windows, "TESTING-BY-HAND.md")));
        foreach (string step in new[] { ExtensionSetupText.Step1, ExtensionSetupText.Step2, ExtensionSetupText.Step3, ExtensionSetupText.Step4 })
        {
            Assert.Contains(Plain(step), guide);
            Assert.Contains(Plain(step), byHand);
        }
        foreach (string trouble in new[] { ExtensionSetupText.NoItems, ExtensionSetupText.ManifestMissing })
            Assert.Contains(Plain(trouble[(trouble.IndexOf('?') + 1)..]), guide);
    }
}
