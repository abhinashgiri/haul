using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Haul.Core.App;

/// <summary>What to do once a queue has finished (IDM's "when done"). RunProgram runs the queue's program.</summary>
public enum WhenDoneAction { Nothing, Sleep, Hibernate, Shutdown, Exit, RunProgram }

/// <summary>A named download queue with its own schedule. The main queue (<see cref="MainId"/>) always exists.</summary>
public sealed class QueueSettings
{
    public const string MainId = "main";

    public string Id { get; set; } = MainId;
    public string Name { get; set; } = "Main queue";
    /// <summary>
    /// Most downloads of this queue at once. 0 = the queue shares the global "files at a time" with the main queue;
    /// above 0 = the queue has its own slots (like IDM's queues), independent of the global setting.
    /// </summary>
    public int MaxSimultaneous { get; set; }
    public QueueSchedule Schedule { get; set; } = new();
    /// <summary>
    /// How often a download that failed for a reason that may pass (network, timeouts, server errors) is tried again
    /// by itself; 0 = never. IDM tries queue files again too.
    /// </summary>
    public int RetryCount { get; set; } = 5;
    /// <summary>Seconds between those tries.</summary>
    public int RetryDelaySeconds { get; set; } = 30;
    /// <summary>
    /// What to do when this queue has finished. Null = the main queue uses <see cref="AppSettings.WhenDone"/> (the
    /// setting from before queues had their own), other queues do nothing.
    /// </summary>
    public WhenDoneAction? WhenDone { get; set; }
    /// <summary>For <see cref="WhenDoneAction.RunProgram"/>: the program and its arguments.</summary>
    public string? WhenDoneProgram { get; set; }
    public string? WhenDoneArguments { get; set; }

    /// <summary>What screen readers say for the queue in a list.</summary>
    public override string ToString() => Name;
}

/// <summary>IDM's download quota: at most <see cref="MegaBytes"/> in each <see cref="Minutes"/>; then wait.</summary>
public sealed class QuotaSettings
{
    public bool Enabled { get; set; }
    public int MegaBytes { get; set; } = 500;
    public int Minutes { get; set; } = 60;
    public long Bytes => MegaBytes * 1_000_000L;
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
    /// <summary>Sites whose files always go to this category ("example.com" covers its subdomains); checked before extensions.</summary>
    public List<string> Sites { get; set; } = [];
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
/// The synchronization queue (IDM's "periodic synchronization"): downloads marked "Keep this file up to date" are
/// checked on the server from time to time and downloaded again when they changed.
/// </summary>
public sealed class SyncSettings
{
    /// <summary>Master switch: off = no checks at all (items keep their "keep up to date" mark).</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Minutes between checks for items without their own interval (default: once a day).</summary>
    public int IntervalMinutes { get; set; } = 24 * 60;
    /// <summary>true = items without their own interval are checked at <see cref="Schedule"/>'s start times instead.</summary>
    public bool UseSchedule { get; set; }
    /// <summary>Check times when <see cref="UseSchedule"/> is on (only StartTime and Days are used).</summary>
    public QueueSchedule Schedule { get; set; } = new() { Enabled = true, StartTime = new TimeOnly(3, 0) };
    /// <summary>Keep the previous version as "name (previous).ext" when a changed file replaces it.</summary>
    public bool KeepBackup { get; set; }

    /// <summary>Choices offered in the UI (minutes).</summary>
    public static readonly (string Label, int Minutes)[] IntervalChoices =
    [
        ("Every 15 minutes", 15), ("Every 30 minutes", 30), ("Every hour", 60), ("Every 3 hours", 180), ("Every 6 hours", 360),
        ("Every 12 hours", 720), ("Every day", 1440), ("Every 2 days", 2880), ("Every week", 10080), ("Every 30 days", 43200),
    ];
}

/// <summary>Sounds per event: "" = none, "default" = a Windows sound, else the path of a .wav file.</summary>
public sealed class SoundSettings
{
    public string Complete { get; set; } = "default";
    public string Failed { get; set; } = "default";
    public string Added { get; set; } = "";
    public string AllDone { get; set; } = "";
}

/// <summary>Where the main window was, so it opens there again.</summary>
public sealed class WindowBounds
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    /// <summary>The scaling of the monitor it was on (1.5 = 150%); the other values are in its DIPs. 0 = not known (older Haul).</summary>
    public double Scale { get; set; }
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
    /// <summary>Sound per event (only when <see cref="PlaySound"/> is on).</summary>
    public SoundSettings Sounds { get; set; } = new();
    /// <summary>Unfinished data (name.haul + name.haul-state) goes here; null/empty = next to the final file.</summary>
    public string? TempFolder { get; set; }
    /// <summary>Downloads that were waiting or running when Haul closed start again when it starts. Off = they wait (Paused).</summary>
    public bool StartQueuedOnLaunch { get; set; } = true;
    /// <summary>Ask before exiting while downloads are running.</summary>
    public bool ConfirmExit { get; set; } = true;
    public SyncSettings Sync { get; set; } = new();
    /// <summary>The total limit the tray's "Speed limiter" toggle turns back on (KB/s).</summary>
    public int LastTotalSpeedLimitKB { get; set; } = 1000;
    public QuotaSettings Quota { get; set; } = new();
    /// <summary>Antivirus program to check finished files with; empty = Windows' own check (Attachment Services).</summary>
    public string? AntivirusProgram { get; set; }
    /// <summary>Its arguments; "[File]" is replaced by the file's path (quoted when needed).</summary>
    public string AntivirusArguments { get; set; } = "[File]";
    /// <summary>Folders recently saved into (newest first, at most 10), offered in the Add dialog.</summary>
    public List<string> RecentFolders { get; set; } = [];
    /// <summary>The folder last chosen per category in the Add dialog.</summary>
    public Dictionary<string, string> LastFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Look for a newer Haul once a week (never installs anything by itself).</summary>
    public bool CheckForUpdates { get; set; } = true;
    public DateTimeOffset? LastUpdateCheck { get; set; }

    // Window state (remembered between runs)
    public WindowBounds? MainWindowBounds { get; set; }
    /// <summary>Download list column widths by column key.</summary>
    public Dictionary<string, double> ColumnWidths { get; set; } = [];
    /// <summary>Column keys in the order the user dragged them to; empty = the usual order.</summary>
    public List<string> ColumnOrder { get; set; } = [];
    /// <summary>Column key the list is sorted by; null = queue order.</summary>
    public string? SortColumn { get; set; }
    public bool SortDescending { get; set; }
    /// <summary>Show videos of one playlist as a collapsible group in the list.</summary>
    public bool GroupPlaylists { get; set; } = true;
    /// <summary>List columns not shown (by column key). The usual ones fit the window; a right-click on the titles shows the rest.</summary>
    public List<string> HiddenColumns { get; set; } = [.. UsuallyHidden];
    static readonly string[] UsuallyHidden = ["group", "sync", "added"];
    /// <summary>The widths of Haul 0.1, wider together than the window. Saved when it closed, also if nobody changed them.</summary>
    static readonly Dictionary<string, double> FirstWidths = new()
    {
        ["name"] = 300, ["size"] = 85, ["progress"] = 190, ["speed"] = 90, ["eta"] = 75, ["status"] = 200, ["group"] = 120, ["sync"] = 110, ["added"] = 110,
    };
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

    /// <summary>
    /// The category for a file: a category listing the link's site wins, then the extension decides
    /// ("Other" when nothing matches).
    /// </summary>
    public CategoryDefinition CategoryFor(string fileName, string? host = null)
    {
        if (!string.IsNullOrEmpty(host))
        {
            host = host.ToLowerInvariant();
            foreach (var c in Categories)
                if (c.Sites.Any(site => SiteMatches(host, site))) return c;
        }
        string ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (ext.Length > 0)
            foreach (var c in Categories)
                if (c.Extensions.Any(e => string.Equals(e.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase))) return c;
        return Categories.FirstOrDefault(c => c.Name == "Other") ?? new CategoryDefinition { Name = "Other" };
    }

    static bool SiteMatches(string host, string site)
    {
        site = site.Trim().ToLowerInvariant();
        if (site.Contains("://") && Uri.TryCreate(site, UriKind.Absolute, out var u)) site = u.Host;
        site = site.Trim('/', '.');
        if (site.StartsWith("www.")) site = site[4..];
        return site.Length > 0 && (host == site || host.EndsWith("." + site, StringComparison.Ordinal));
    }

    /// <summary>What a queue does when it has finished (see <see cref="QueueSettings.WhenDone"/>).</summary>
    public WhenDoneAction WhenDoneFor(QueueSettings queue) =>
        queue.WhenDone ?? (queue.Id == QueueSettings.MainId ? WhenDone : WhenDoneAction.Nothing);

    /// <summary>The Add dialog saved into <paramref name="folder"/>: remember it for the category and as a recent folder.</summary>
    public void RememberFolder(string? category, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        folder = folder.Trim();
        RecentFolders.RemoveAll(f => string.Equals(f.TrimEnd('\\', '/'), folder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        RecentFolders.Insert(0, folder);
        if (RecentFolders.Count > MaxRecentFolders) RecentFolders.RemoveRange(MaxRecentFolders, RecentFolders.Count - MaxRecentFolders);
        if (!string.IsNullOrEmpty(category)) LastFolders[category] = folder;
    }

    public const int MaxRecentFolders = 10;

    /// <summary>Where the Add dialog suggests saving a category: the folder last chosen for it, else <see cref="FolderFor"/>.</summary>
    public string SuggestedFolder(string categoryName) =>
        LastFolders.TryGetValue(categoryName, out var last) && !string.IsNullOrWhiteSpace(last) ? last : FolderFor(categoryName);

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
            q.RetryCount = Math.Clamp(q.RetryCount, 0, 100);
            q.RetryDelaySeconds = Math.Clamp(q.RetryDelaySeconds, 1, 24 * 3600);
            if (string.IsNullOrWhiteSpace(q.WhenDoneProgram)) q.WhenDoneProgram = null;
            if (string.IsNullOrWhiteSpace(q.WhenDoneArguments)) q.WhenDoneArguments = null;
        }
        Categories = (Categories ?? []).Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Name)).ToList();
        if (Categories.Count == 0) Categories = DefaultCategories();
        foreach (var c in Categories) { c.Extensions ??= []; c.Sites ??= []; }
        if (!Categories.Any(c => c.Name == "Other")) Categories.Add(new CategoryDefinition { Name = "Other" });
        Skip ??= new SkipRules();
        Skip.Extensions ??= [];
        Skip.SiteExceptions ??= [];
        Skip.MinSizeKB = Math.Max(0, Skip.MinSizeKB);
        Sounds ??= new SoundSettings();
        Sounds.Complete ??= ""; Sounds.Failed ??= ""; Sounds.Added ??= ""; Sounds.AllDone ??= "";
        Sync ??= new SyncSettings();
        Sync.IntervalMinutes = Math.Clamp(Sync.IntervalMinutes, 1, 60 * 24 * 365);
        Sync.Schedule ??= new QueueSchedule { Enabled = true, StartTime = new TimeOnly(3, 0) };
        Sync.Schedule.Days ??= [];
        if (string.IsNullOrWhiteSpace(TempFolder)) TempFolder = null;
        LastTotalSpeedLimitKB = LastTotalSpeedLimitKB > 0 ? LastTotalSpeedLimitKB : 1000;
        ColumnWidths ??= [];
        HiddenColumns ??= [];
        ColumnOrder ??= [];
        if (HiddenColumns.Count == 0 && ColumnOrder.Count == 0 && ColumnWidths.Count == FirstWidths.Count
            && FirstWidths.All(w => ColumnWidths.TryGetValue(w.Key, out double saved) && saved == w.Value))
        {
            // Never touched: the new, fitting layout.
            ColumnWidths = [];
            HiddenColumns = [.. UsuallyHidden];
        }
        // Too narrow for its title "Time left".
        else if (ColumnWidths.TryGetValue("eta", out double eta) && eta == FirstWidths["eta"]) ColumnWidths["eta"] = 95;
        Quota ??= new QuotaSettings();
        Quota.MegaBytes = Math.Clamp(Quota.MegaBytes, 1, 10_000_000);
        Quota.Minutes = Math.Clamp(Quota.Minutes, 1, 60 * 24 * 31);
        if (string.IsNullOrWhiteSpace(AntivirusProgram)) AntivirusProgram = null;
        if (string.IsNullOrWhiteSpace(AntivirusArguments)) AntivirusArguments = "[File]";
        RecentFolders = (RecentFolders ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Take(MaxRecentFolders).ToList();
        if (LastFolders is null || LastFolders.Comparer != StringComparer.OrdinalIgnoreCase)
            LastFolders = new Dictionary<string, string>(LastFolders ?? [], StringComparer.OrdinalIgnoreCase);
        if (HostConnections is null || HostConnections.Comparer != StringComparer.OrdinalIgnoreCase)
            HostConnections = new Dictionary<string, int>(HostConnections ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(this, AppJson.Default.AppSettings), AppJson.Default.AppSettings)!;

    /// <summary>
    /// What Save in the Settings window writes: the settings the user changed there (<paramref name="edited"/> differs from
    /// <paramref name="opened"/>, the copy from when the window opened), everything else as it is now. While the window is
    /// open Haul keeps saving things of its own (recent folders, the extension's check-in, the tray's speed limiter, the
    /// window layout); those must not be undone.
    /// </summary>
    public static AppSettings Merge(AppSettings opened, AppSettings edited, AppSettings now)
    {
        static JsonObject Json(AppSettings s) => JsonSerializer.SerializeToNode(s, AppJson.Default.AppSettings)!.AsObject();
        JsonObject before = Json(opened), mine = Json(edited), result = Json(now);
        foreach (string key in before.Select(p => p.Key).Union(mine.Select(p => p.Key)).ToList())
        {
            before.TryGetPropertyValue(key, out var was);
            mine.TryGetPropertyValue(key, out var value);   // left out of the JSON = null
            if (JsonNode.DeepEquals(was, value)) continue;
            result.Remove(key);
            if (value is not null) result[key] = value.DeepClone();
        }
        return result.Deserialize(AppJson.Default.AppSettings)!;
    }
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

    /// <summary>Saves what the Settings window changed, keeping what Haul saved meanwhile (<see cref="AppSettings.Merge"/>).</summary>
    public void Apply(AppSettings opened, AppSettings edited)
    {
        lock (_lock)
        {
            edited.Normalize();
            var merged = AppSettings.Merge(opened, edited, _current);
            merged.Normalize();
            _current = merged;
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
