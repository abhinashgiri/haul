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
