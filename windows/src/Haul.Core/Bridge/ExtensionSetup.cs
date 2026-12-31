using System.Diagnostics;
using Microsoft.Win32;

namespace Haul.Core;

/// <summary>A Chromium browser found on this PC, and the page where "Load unpacked" lives.</summary>
public sealed record ChromiumBrowser(string Name, string ExePath, string ExtensionsPage);

/// <summary>
/// Where Haul looks for browsers. The default reads the registry and the disk; tests pass their own.
/// </summary>
/// <param name="AppPath">Path registered for an exe name under App Paths (HKCU, then HKLM), or null.</param>
/// <param name="FileExists">Whether a file exists.</param>
/// <param name="Environment">An environment variable (ProgramFiles, ProgramFiles(x86), ProgramW6432, LOCALAPPDATA), or null.</param>
public sealed record BrowserLookup(Func<string, string?> AppPath, Func<string, bool> FileExists, Func<string, string?> Environment)
{
    /// <summary>The real registry and disk (finds nothing off Windows).</summary>
    public static BrowserLookup System { get; } = new(RegisteredAppPath, File.Exists, global::System.Environment.GetEnvironmentVariable);

    static string? RegisteredAppPath(string exe)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe;
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.CurrentUser, RegistryView.Default),
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var sub = root.OpenSubKey(key);
                if (sub?.GetValue(null) is string path && path.Length > 0) return path;
            }
            catch (Exception) { /* no access or no 64-bit view: try the next */ }
        }
        return null;
    }
}

/// <summary>
/// The Windows side of setting up the browser extension. Port of the Mac's ExtensionSetup.swift (ExtensionInstaller).
/// Browsers remember the folder an unpacked extension came from, so Haul keeps it at one fixed place,
/// <c>%LOCALAPPDATA%\Haul\Browser Extension</c>, and refreshes its files from the copy next to Haul.exe on every
/// launch: the extension updates whenever Haul does (after a browser restart).
/// </summary>
public static partial class ExtensionSetup
{
    /// <summary>The fixed folder the user picks in "Load unpacked". Show it and copy it to the clipboard.</summary>
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Haul", "Browser Extension");

    /// <summary>The extension as installed with Haul (the installer puts it next to Haul.exe).</summary>
    public static string BundledFolder => Path.Combine(AppContext.BaseDirectory, "BrowserExtension");

    /// <summary>Refreshes <see cref="Folder"/> from <see cref="BundledFolder"/>. Returns the number of files copied.</summary>
    public static int Sync() => Sync(BundledFolder, Folder);

    /// <summary>
    /// Copies every file of the extension in <paramref name="source"/> into <paramref name="target"/> whose content
    /// differs. Only the extension itself: the packaging scripts (<c>tools\</c>) and notes (<c>*.md</c>) that live in
    /// the repository's extension folder are skipped. Never deletes anything: files the user (or an older Haul) left
    /// in the target stay. Returns the number of files copied; 0 when the source is missing or everything is current.
    /// </summary>
    public static int Sync(string source, string target) => Sync(source, target, null);

    // Start-up and the setup window may both sync at the same moment; they share the temporary file names.
    static readonly Lock SyncLock = new();

    /// <param name="failed">Told about each file that couldn't be copied, and why.</param>
    static int Sync(string source, string target, Action<string, Exception>? failed)
    {
        if (!Directory.Exists(source)) return 0;
        lock (SyncLock)
        {
            int copied = 0;
            Directory.CreateDirectory(target);
            foreach (string file in ExtensionFiles(source))
            {
                string destination = Path.Combine(target, file);
                string temp = destination + ".haul-new";
                try
                {
                    if (SameContent(Path.Combine(source, file), destination)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    ClearReadOnly(temp);
                    File.Copy(Path.Combine(source, file), temp, overwrite: true);
                    ClearReadOnly(temp);          // File.Copy copies the attribute too
                    ClearReadOnly(destination);   // Windows refuses to replace a read-only file
                    File.Move(temp, destination, overwrite: true);
                    copied++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    /* a browser may hold a file open: the next launch (or the setup window's check) tries again */
                    failed?.Invoke(file, e);
                    try { File.Delete(temp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
                }
            }
            return copied;
        }
    }

    /// <summary>The extension's own files in a folder, as relative paths.</summary>
    static IEnumerable<string> ExtensionFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f))
            .Where(f => IsPartOfExtension(f, isDirectory: false));

    static void ClearReadOnly(string file)
    {
        var info = new FileInfo(file);
        if (info.Exists && info.IsReadOnly) info.IsReadOnly = false;
    }

    /// <summary>Folders and files of the extension folder that are not part of the extension a browser loads.</summary>
    static readonly string[] NotExtensionFolders = ["tools", "node_modules", "dist", ".git"];

    /// <summary>True for the files a browser needs (manifest, scripts, icons…), false for tools and notes.</summary>
    public static bool IsPartOfExtension(string relativePath, bool isDirectory)
    {
        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        if (NotExtensionFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) return false;
        if (isDirectory) return true;
        string name = parts[^1];
        return !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && !name.StartsWith('.');
    }

    static bool SameContent(string a, string b)
    {
        if (!File.Exists(b)) return false;
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        return ReadShared(a).AsSpan().SequenceEqual(ReadShared(b));
    }

    /// <summary>Reads a file even while a browser or a virus scanner has it open.</summary>
    static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var content = new MemoryStream();
        file.CopyTo(content);
        return content.ToArray();
    }

    // Name, exe, extensions page, and where each installs when App Paths doesn't say (per machine and per user).
    static readonly (string Name, string Exe, string Page, string[] Places)[] Known =
    [
        ("Chrome", "chrome.exe", "chrome://extensions",
            [@"%ProgramW6432%\Google\Chrome\Application", @"%ProgramFiles%\Google\Chrome\Application",
             @"%ProgramFiles(x86)%\Google\Chrome\Application", @"%LOCALAPPDATA%\Google\Chrome\Application"]),
        ("Edge", "msedge.exe", "edge://extensions",
            [@"%ProgramFiles(x86)%\Microsoft\Edge\Application", @"%ProgramW6432%\Microsoft\Edge\Application",
             @"%ProgramFiles%\Microsoft\Edge\Application", @"%LOCALAPPDATA%\Microsoft\Edge\Application"]),
        ("Brave", "brave.exe", "brave://extensions",
            [@"%ProgramW6432%\BraveSoftware\Brave-Browser\Application", @"%ProgramFiles%\BraveSoftware\Brave-Browser\Application",
             @"%ProgramFiles(x86)%\BraveSoftware\Brave-Browser\Application", @"%LOCALAPPDATA%\BraveSoftware\Brave-Browser\Application"]),
        ("Opera", "opera.exe", "opera://extensions",
            [@"%LOCALAPPDATA%\Programs\Opera", @"%ProgramW6432%\Opera", @"%ProgramFiles%\Opera", @"%ProgramFiles(x86)%\Opera"]),
        ("Vivaldi", "vivaldi.exe", "vivaldi://extensions",
            [@"%LOCALAPPDATA%\Vivaldi\Application", @"%ProgramW6432%\Vivaldi\Application",
             @"%ProgramFiles%\Vivaldi\Application", @"%ProgramFiles(x86)%\Vivaldi\Application"]),
    ];

    /// <summary>Chromium browsers installed on this PC, most used first. Empty off Windows.</summary>
    public static IReadOnlyList<ChromiumBrowser> FindBrowsers() =>
        OperatingSystem.IsWindows() ? FindBrowsers(BrowserLookup.System) : [];

    /// <summary>Same, with injected registry/disk lookups (for tests).</summary>
    public static IReadOnlyList<ChromiumBrowser> FindBrowsers(BrowserLookup lookup)
    {
        var found = new List<ChromiumBrowser>();
        foreach (var (name, exe, page, places) in Known)
            if (FindExe(exe, places, lookup) is { } path) found.Add(new ChromiumBrowser(name, path, page));
        return found;
    }

    static readonly string[] FirefoxPlaces =
    [
        @"%ProgramW6432%\Mozilla Firefox", @"%ProgramFiles%\Mozilla Firefox", @"%ProgramFiles(x86)%\Mozilla Firefox",
        @"%LOCALAPPDATA%\Mozilla Firefox",
    ];

    /// <summary>
    /// Firefox's firefox.exe if installed, else null (null off Windows). Firefox installs only add-ons signed by
    /// Mozilla, so it can't use "Load unpacked"; the setup window explains instead (see BrowserExtension/FIREFOX.md).
    /// </summary>
    public static string? FindFirefox() => OperatingSystem.IsWindows() ? FindFirefox(BrowserLookup.System) : null;

    /// <summary>Same, with injected registry/disk lookups (for tests).</summary>
    public static string? FindFirefox(BrowserLookup lookup) => FindExe("firefox.exe", FirefoxPlaces, lookup);

    /// <summary>App Paths first (if it still points at that exe), then the usual install folders.</summary>
    static string? FindExe(string exe, string[] places, BrowserLookup lookup)
    {
        string? path = Clean(lookup.AppPath(exe));
        // App Paths sometimes points at an old version that was uninstalled.
        if (path is not null && (!lookup.FileExists(path) || !path[(path.LastIndexOfAny(['\\', '/']) + 1)..].Equals(exe, StringComparison.OrdinalIgnoreCase)))
            path = null;
        return path ?? places.Select(p => Expand(p, lookup.Environment)).OfType<string>()
            .Select(dir => dir.TrimEnd('\\') + @"\" + exe)
            .FirstOrDefault(lookup.FileExists);
    }

    /// <summary>Registry values may be quoted or contain %VARIABLES%.</summary>
    static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim().Trim('"').Trim();
        if (value.Contains('%')) value = Environment.ExpandEnvironmentVariables(value);
        return value.Length > 0 ? value : null;
    }

    /// <summary>Replaces one leading %NAME%; null if that variable isn't set (e.g. no ProgramW6432 on 32-bit Windows).</summary>
    static string? Expand(string pattern, Func<string, string?> environment)
    {
        if (!pattern.StartsWith('%')) return pattern;
        int end = pattern.IndexOf('%', 1);
        string? value = environment(pattern[1..end]);
        return string.IsNullOrEmpty(value) ? null : value.TrimEnd('\\') + pattern[(end + 1)..];
    }

    /// <summary>
    /// Starts the browser and asks for its extensions page. False if it couldn't be started. True doesn't mean the
    /// page shows: Chromium ignores chrome:// addresses on its command line (ValidateLaunchUrlWebUnsafe in
    /// chrome/browser/ui/startup/url_util.cc) and opens an empty tab, so the setup steps also say how to get there.
    /// </summary>
    public static bool OpenExtensionsPage(ChromiumBrowser browser)
    {
        try
        {
            var info = new ProcessStartInfo(browser.ExePath) { UseShellExecute = false };
            info.ArgumentList.Add(browser.ExtensionsPage);
            using var process = Process.Start(info);
            return process is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>Opens the extension folder itself in Explorer (its files, not the folder above it).</summary>
    public static bool RevealFolder()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(Folder)) return false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Folder}\"") { UseShellExecute = false });
            return process is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
