using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haul.Core.App;

/// <summary>What to do once every download has finished (IDM's "when done").</summary>
public enum WhenDoneAction { Nothing, Sleep, Hibernate, Shutdown, Exit }

/// <summary>A named download queue with its own schedule. The main queue (<see cref="MainId"/>) always exists.</summary>
public sealed class QueueSettings
{
    public const string MainId = "main";

    public string Id { get; set; } = MainId;
    public string Name { get; set; } = "Main queue";
    /// <summary>Most downloads of this queue at once; 0 = only the global "files at a time" applies.</summary>
    public int MaxSimultaneous { get; set; }
    public QueueSchedule Schedule { get; set; } = new();
}

/// <summary>Start (and optionally stop) a queue at set times on chosen days.</summary>
public sealed class QueueSchedule
{
    public bool Enabled { get; set; }
    /// <summary>Local time to start the queue (Mac default 02:00).</summary>
    public TimeOnly StartTime { get; set; } = new(2, 0);
    /// <summary>Local time to stop it; null = run until done.</summary>
    public TimeOnly? StopTime { get; set; }
    /// <summary>Days it applies to; empty = every day.</summary>
    public List<DayOfWeek> Days { get; set; } = [];

    public bool AppliesTo(DayOfWeek day) => Days.Count == 0 || Days.Contains(day);
}

/// <summary>A category: files with these extensions go to this folder when "sort into category folders" is on.</summary>
public sealed class CategoryDefinition
{
    public string Name { get; set; } = "";
    /// <summary>Folder for this category; null = "&lt;download folder&gt;\&lt;Name&gt;".</summary>
    public string? Folder { get; set; }
    /// <summary>Lower-case extensions without the dot.</summary>
    public List<string> Extensions { get; set; } = [];
}

/// <summary>Links Haul leaves alone (IDM's "don't catch" rules). Applied to copied links and browser downloads.</summary>
public sealed class SkipRules
{
    /// <summary>Files smaller than this (KB) are left to the browser; 0 = no minimum.</summary>
    public int MinSizeKB { get; set; }
    /// <summary>Extensions (without the dot) never caught, e.g. "jpg", "gif".</summary>
    public List<string> Extensions { get; set; } = [];
    /// <summary>Sites never caught; "example.com" also covers its subdomains.</summary>
    public List<string> SiteExceptions { get; set; } = [];
}

/// <summary>
/// Every setting, saved as JSON in <c>%LOCALAPPDATA%\Haul\settings.json</c>. Mirrors the Mac app's Prefs keys
/// (AGENTS.md §6.2) plus the IDM extras. Missing fields keep these defaults.
/// </summary>
public sealed class AppSettings
{
    public string DownloadFolder { get; set; } = AppPaths.DefaultDownloadsFolder();
    public int MaxSimultaneous { get; set; } = 3;
    public int Connections { get; set; } = 8;
    /// <summary>Per download, KB/s; 0 = no limit.</summary>
    public int SpeedLimitKB { get; set; }
    /// <summary>All downloads together, KB/s; 0 = no limit.</summary>
    public int TotalSpeedLimitKB { get; set; }
    public bool AdaptiveConnections { get; set; } = true;
    /// <summary>0 = no limit.</summary>
    public int MaxConnectionsPerServer { get; set; }
    public bool WatchClipboard { get; set; } = true;
    public bool BrowserIntegration { get; set; } = true;
    public bool AskBeforeBrowserDownloads { get; set; } = true;
    /// <summary>"1080", "720", "best", "audio", "mp3"…</summary>
    public string DefaultQuality { get; set; } = "1080";
    public bool SortIntoFolders { get; set; }
    public WhenDoneAction WhenDone { get; set; } = WhenDoneAction.Nothing;
    public bool AutoUpdateTools { get; set; } = true;
    public bool NotifyOnComplete { get; set; } = true;

    // IDM extras
    public bool StartWithWindows { get; set; }
    public bool PlaySound { get; set; } = true;
    /// <summary>Show the "Download complete" box (Open / Open folder / Close).</summary>
    public bool ShowCompleteDialog { get; set; } = true;
    /// <summary>Ask Windows' antivirus to check each finished file.</summary>
    public bool ScanAfterDownload { get; set; } = true;
    /// <summary>"system", "light" or "dark".</summary>
    public string Theme { get; set; } = "system";
    public List<QueueSettings> Queues { get; set; } = [new()];
    public List<CategoryDefinition> Categories { get; set; } = DefaultCategories();
    public SkipRules Skip { get; set; } = new();
    /// <summary>Connections that worked best per host (HostMemory), learned by adaptive downloads.</summary>
    public Dictionary<string, int> HostConnections { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Bookkeeping (Mac: extensionSetupShown, extensionLastSeen, toolsLastUpdateCheck)
    public bool ExtensionSetupShown { get; set; }
    public DateTimeOffset? ExtensionLastSeen { get; set; }
    public DateTimeOffset? ToolsLastUpdateCheck { get; set; }

    /// <summary>Speed-limit choices offered in Settings and the Add dialog, KB/s.</summary>
    public static readonly int[] SpeedLimitChoicesKB = [100, 250, 500, 1000, 2000, 5000, 10000, 20000, 50000];

    public static List<CategoryDefinition> DefaultCategories() =>
    [
        new() { Name = "Video", Extensions = ["mp4", "mkv", "webm", "mov", "avi", "m4v", "flv", "wmv", "ts", "3gp"] },
        new() { Name = "Music", Extensions = ["mp3", "m4a", "aac", "flac", "wav", "ogg", "opus", "wma", "aiff", "alac"] },
        new() { Name = "Programs", Extensions = ["exe", "msi", "msix", "appx", "bat", "dmg", "pkg", "deb", "rpm", "apk", "ipa"] },
        new() { Name = "Documents", Extensions = ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "rtf", "epub", "csv", "odt", "ods", "odp"] },
        new() { Name = "Compressed", Extensions = ["zip", "rar", "7z", "tar", "gz", "tgz", "bz2", "xz", "zst", "iso", "cab"] },
        new() { Name = "Images", Extensions = ["jpg", "jpeg", "png", "gif", "webp", "heic", "svg", "tiff", "bmp", "avif"] },
        new() { Name = "Other", Extensions = [] },
    ];

    public QueueSettings MainQueue => Queues.First(q => q.Id == QueueSettings.MainId);
    public QueueSettings? Queue(string? id) => Queues.FirstOrDefault(q => q.Id == id);

    /// <summary>The category for a file name ("Other" when no extension matches).</summary>
    public CategoryDefinition CategoryFor(string fileName)
    {
        string ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (ext.Length > 0)
            foreach (var c in Categories)
                if (c.Extensions.Any(e => string.Equals(e.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase))) return c;
        return Categories.FirstOrDefault(c => c.Name == "Other") ?? new CategoryDefinition { Name = "Other" };
    }

    public CategoryDefinition? Category(string name) =>
        Categories.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Where files of a category go: the download folder, or the category's folder when sorting is on.</summary>
    public string FolderFor(string categoryName)
    {
        if (!SortIntoFolders) return DownloadFolder;
        var c = Category(categoryName);
        return c?.Folder is { Length: > 0 } f ? f : Path.Combine(DownloadFolder, c?.Name ?? categoryName);
    }

    /// <summary>Repairs values a hand-edited or older file may hold, so the rest of the app can trust them.</summary>
    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(DownloadFolder)) DownloadFolder = AppPaths.DefaultDownloadsFolder();
        MaxSimultaneous = Math.Clamp(MaxSimultaneous, 1, 100);
        Connections = Math.Clamp(Connections, 1, 64);
        SpeedLimitKB = Math.Max(0, SpeedLimitKB);
        TotalSpeedLimitKB = Math.Max(0, TotalSpeedLimitKB);
        MaxConnectionsPerServer = Math.Max(0, MaxConnectionsPerServer);
        DefaultQuality ??= "1080";
        Theme ??= "system";
        Queues = (Queues ?? []).Where(q => q is not null && !string.IsNullOrEmpty(q.Id)).DistinctBy(q => q.Id).ToList();
        if (!Queues.Any(q => q.Id == QueueSettings.MainId)) Queues.Insert(0, new QueueSettings());
        foreach (var q in Queues)
        {
            q.Name ??= q.Id;
            q.MaxSimultaneous = Math.Max(0, q.MaxSimultaneous);
            q.Schedule ??= new QueueSchedule();
            q.Schedule.Days ??= [];
        }
        Categories = (Categories ?? []).Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Name)).ToList();
        if (Categories.Count == 0) Categories = DefaultCategories();
        foreach (var c in Categories) c.Extensions ??= [];
        if (!Categories.Any(c => c.Name == "Other")) Categories.Add(new CategoryDefinition { Name = "Other" });
        Skip ??= new SkipRules();
        Skip.Extensions ??= [];
        Skip.SiteExceptions ??= [];
        Skip.MinSizeKB = Math.Max(0, Skip.MinSizeKB);
        if (HostConnections is null || HostConnections.Comparer != StringComparer.OrdinalIgnoreCase)
            HostConnections = new Dictionary<string, int>(HostConnections ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(this, AppJson.Default.AppSettings), AppJson.Default.AppSettings)!;
}

/// <summary>Where Haul keeps its data. <c>HAUL_DATA_DIR</c> overrides it (tests never touch real settings).</summary>
public static partial class AppPaths
{
    public static string DataDirectory =>
        Environment.GetEnvironmentVariable("HAUL_DATA_DIR") is { Length: > 0 } custom ? custom : Tools.SupportDirectory;

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string DownloadsFile => Path.Combine(DataDirectory, "downloads.json");

    /// <summary>The user's Downloads folder (the Windows known folder, which the user may have moved).</summary>
    public static string DefaultDownloadsFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                if (SHGetKnownFolderPath(downloads, 0, IntPtr.Zero, out IntPtr path) == 0)
                {
                    try { if (Marshal.PtrToStringUni(path) is { Length: > 0 } p) return p; }
                    finally { Marshal.FreeCoTaskMem(path); }
                }
            }
            catch (Exception) { /* fall back below */ }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/>. Saving is atomic (temp file + replace). A file that can't be read is
/// kept as <c>settings.json.corrupt-…</c> and defaults are used. <see cref="Changed"/> fires after every change
/// (on the thread that made it), so running downloads pick up new limits at once.
/// </summary>
public sealed class SettingsStore
{
    readonly object _lock = new();
    AppSettings _current;

    public string Path { get; }
    /// <summary>Set when the last load found a broken file; where it was moved to.</summary>
    public string? CorruptBackupPath { get; private set; }
    public event EventHandler? Changed;

    public SettingsStore(string? path = null)
    {
        Path = path ?? AppPaths.SettingsFile;
        _current = Load();
    }

    /// <summary>The live settings. Read freely; change only through <see cref="Update"/> or <see cref="Replace"/>.</summary>
    public AppSettings Current { get { lock (_lock) return _current; } }

    /// <summary>Changes settings, saves them and raises <see cref="Changed"/>.</summary>
    public void Update(Action<AppSettings> change)
    {
        lock (_lock)
        {
            change(_current);
            _current.Normalize();
            Save(_current);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Replaces all settings (e.g. from a Settings window that edited a <see cref="AppSettings.Clone"/>).</summary>
    public void Replace(AppSettings settings)
    {
        lock (_lock)
        {
            settings.Normalize();
            _current = settings;
            Save(_current);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    AppSettings Load()
    {
        if (!File.Exists(Path)) return Fresh();
        try
        {
            var loaded = JsonSerializer.Deserialize(File.ReadAllBytes(Path), AppJson.Default.AppSettings)
                ?? throw new JsonException("empty");
            loaded.Normalize();
            return loaded;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException)
        {
            CorruptBackupPath = $"{Path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Move(Path, CorruptBackupPath, overwrite: true); } catch (Exception) { CorruptBackupPath = null; }
            var fresh = Fresh();
            try { Save(fresh); } catch (Exception) { }
            return fresh;
        }
    }

    static AppSettings Fresh()
    {
        var s = new AppSettings();
        s.Normalize();
        return s;
    }

    void Save(AppSettings settings) =>
        AtomicFile.Write(Path, JsonSerializer.SerializeToUtf8Bytes(settings, AppJson.Default.AppSettings));
}

/// <summary>Writes a whole file or nothing: a crash mid-save never leaves half a file behind.</summary>
public static class AtomicFile
{
    public static void Write(string path, byte[] bytes)
    {
        string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                f.Write(bytes);
                f.Flush(flushToDisk: true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temp, path, overwrite: true); return; }
                catch (IOException) when (attempt < 10) { Thread.Sleep(50); }   // antivirus or a reader holding it
                catch (UnauthorizedAccessException) when (attempt < 10) { Thread.Sleep(50); }
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
        }
    }
}

/// <summary>The saved download list.</summary>
public sealed class DownloadsFile
{
    public int Version { get; set; } = 1;
    public List<DownloadItem> Items { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(DownloadsFile))]
internal sealed partial class AppJson : JsonSerializerContext;
