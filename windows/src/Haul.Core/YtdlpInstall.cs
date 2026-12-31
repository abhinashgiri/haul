namespace Haul.Core;

/// <summary>
/// Where yt-dlp is. Haul ships it unpacked (<c>tools\yt-dlp\yt-dlp.exe</c> + <c>_internal</c>): the one-file yt-dlp.exe
/// unpacks itself to %TEMP% on every start, which costs seconds. Updates go to
/// <c>%LOCALAPPDATA%\Haul\bin\ytdlp\VERSION\</c>, one folder per version (see <see cref="YtdlpUpdater"/>); a folder
/// counts only once it holds <see cref="Marker"/>, written last, so an interrupted update is never used.
/// </summary>
public static class YtdlpInstall
{
    internal const string Marker = "haul-verified.txt";
    internal const string VersionFile = "VERSION.txt";
    internal const string TempPrefix = ".tmp-";

    internal static string ExeName => OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";

    public static string UpdatesDirectory => Path.Combine(Tools.BinDirectory, "ytdlp");
    internal static string BundledFolder => Path.Combine(Tools.BundledDirectory, "yt-dlp");

    /// <summary>The unpacked yt-dlp in a tools folder, or null.</summary>
    internal static string? Unpacked(string toolsFolder)
    {
        string exe = Path.Combine(toolsFolder, "yt-dlp", ExeName);
        return File.Exists(exe) ? exe : null;
    }

    /// <summary>The newest of the updated versions and the one that came with Haul; null if there is neither.</summary>
    internal static string? Newest(string updates, string bundled)
    {
        string? best = null;
        var version = new Version(0, 0);
        string shipped = Path.Combine(bundled, ExeName);
        if (File.Exists(shipped)) (best, version) = (shipped, BundledVersion(bundled) ?? version);
        foreach (var (folder, v) in Verified(updates))
            if (best is null || v > version) (best, version) = (Path.Combine(folder, ExeName), v);
        return best;
    }

    internal static Version? BundledVersion(string bundled)
    {
        try { return ParseVersion(File.ReadAllText(Path.Combine(bundled, VersionFile))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static IEnumerable<(string Folder, Version Version)> Verified(string updates)
    {
        foreach (string folder in Folders(updates))
            if (ParseVersion(Path.GetFileName(folder)) is { } v && File.Exists(Path.Combine(folder, Marker)) && File.Exists(Path.Combine(folder, ExeName)))
                yield return (folder, v);
    }

    static string[] Folders(string updates)
    {
        try { return Directory.Exists(updates) ? Directory.GetDirectories(updates) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>"2026.12.12" or "2026.12.12.232901"; anything else (also as a folder name) is null.</summary>
    internal static Version? ParseVersion(string text)
    {
        text = text.Trim();
        string[] parts = text.Split('.');
        return parts.Length is 3 or 4 && parts.All(p => p.Length is > 0 and <= 9 && p.All(char.IsAsciiDigit)) && Version.TryParse(text, out var v) ? v : null;
    }

    // In use

    static readonly object Gate = new();
    static int _running;

    internal static bool IsYtdlp(string program) => Path.GetFileName(program).Equals(ExeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Held while a yt-dlp of this Haul runs.</summary>
    internal static IDisposable Enter()
    {
        lock (Gate) _running++;
        return new Lease();
    }

    sealed class Lease : IDisposable
    {
        int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) lock (Gate) _running--; }
    }

    /// <summary>Runs <paramref name="action"/> at a moment when no yt-dlp of this Haul runs, and none starts meanwhile.</summary>
    internal static async Task WhenIdleAsync(Action action, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (Gate) if (_running == 0) { action(); return; }
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    // Setting versions aside

    internal static string RejectedFile(string updates, string version) => Path.Combine(updates, $"rejected-{version}.txt");

    /// <summary>
    /// An updated yt-dlp that worked no longer runs (blocked, or a part was removed): go back to the previous or the
    /// shipped one. False if <paramref name="exe"/> isn't an update, so there is nothing to go back to.
    /// </summary>
    internal static bool Reject(string? exe, string reason, string? updates = null)
    {
        updates ??= UpdatesDirectory;
        if (exe is null || Path.GetDirectoryName(exe) is not { } folder || !string.Equals(Path.GetDirectoryName(folder), updates, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            string marker = Path.Combine(folder, Marker);
            if (!File.Exists(marker)) return false;
            File.WriteAllText(RejectedFile(updates, Path.GetFileName(folder)), reason);
            File.Delete(marker);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// At start-up: removes the one-file yt-dlp.exe that Haul 0.1.1 kept in bin (it would never be used again), versions that
    /// aren't used any more and leftovers of interrupted updates. What is still locked stays for next time.
    /// </summary>
    public static void CleanUp() => CleanUp(Tools.BinDirectory, UpdatesDirectory, BundledFolder);

    internal static void CleanUp(string bin, string updates, string bundled)
    {
        if (OperatingSystem.IsWindows() && Newest(updates, bundled) is not null)
            foreach (string old in new[] { "yt-dlp.exe", "yt-dlp.exe.new" })
                try { File.Delete(Path.Combine(bin, old)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (!Directory.Exists(updates)) return;
        using var alone = YtdlpUpdater.TryLock(updates);
        if (alone is null) return;   // an update is running (perhaps in another Haul)
        string? current = Newest(updates, bundled);
        foreach (string folder in Folders(updates))
            if (current is null || !string.Equals(Path.GetDirectoryName(current), folder, StringComparison.OrdinalIgnoreCase)) Remove(folder, updates);
    }

    /// <summary>Removes a version, unless a program still runs from it. Never leaves a half-deleted one that looks usable.</summary>
    internal static void Remove(string folder, string updates)
    {
        try
        {
            string exe = Path.Combine(folder, ExeName);
            // Windows refuses to open a running program for writing.
            if (File.Exists(exe)) using (File.Open(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            string doomed = folder;
            if (!Path.GetFileName(folder).StartsWith(TempPrefix, StringComparison.Ordinal))
            {
                File.Delete(Path.Combine(folder, Marker));
                doomed = Path.Combine(updates, TempPrefix + Guid.NewGuid().ToString("N"));
                Directory.Move(folder, doomed);
            }
            Directory.Delete(doomed, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* locked: next time */ }
    }
}
