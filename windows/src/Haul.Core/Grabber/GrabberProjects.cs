using System.Text.Json;
using System.Text.Json.Serialization;
using Haul.Core.App;

namespace Haul.Core.Grabber;

public enum GrabberScheduleKind { Off, Daily, Weekly, EveryHours }

/// <summary>When a saved grabber project runs by itself (IDM's scheduled grabber projects).</summary>
public sealed class GrabberSchedule
{
    public GrabberScheduleKind Kind { get; set; }
    /// <summary>Daily/Weekly: local time of day.</summary>
    public TimeOnly Time { get; set; } = new(3, 0);
    /// <summary>Weekly: the days; empty = every day.</summary>
    public List<DayOfWeek> Days { get; set; } = [];
    /// <summary>EveryHours: hours between runs (1–720).</summary>
    public int Hours { get; set; } = 24;
}

/// <summary>
/// A saved grab: the grabber's choices, where new files go, an optional schedule, and every file address already
/// found (so a scheduled run only adds what is new). Saved as JSON in <c>&lt;data folder&gt;\Grabber projects\</c>.
/// Cookies are not saved (they are private and expire).
/// </summary>
public sealed class GrabberProject
{
    public string Id { get; set; } = "g-" + Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "Grabber project";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;

    // What to grab (GrabberOptions, as plain values).
    public string StartUrl { get; set; } = "";
    public int Depth { get; set; } = 1;
    public GrabberScope Scope { get; set; }
    public bool ExternalPagesOneLevel { get; set; }
    public bool FilesFromOtherSites { get; set; } = true;
    public List<string> Extensions { get; set; } = [];
    public long? MinSize { get; set; }
    public long? MaxSize { get; set; }
    public bool LookUpSizes { get; set; }
    public List<string> Include { get; set; } = [];
    public List<string> Exclude { get; set; } = [];
    public int MaxPages { get; set; } = 200;
    public int MaxFiles { get; set; } = 1000;
    public bool RespectRobots { get; set; } = true;
    public int Parallel { get; set; } = 3;
    public int PerHostDelayMs { get; set; } = 250;

    // Where new files go.
    /// <summary>Null = Haul's download folder (by category).</summary>
    public string? Folder { get; set; }
    /// <summary>Null = main queue.</summary>
    public string? QueueId { get; set; }
    /// <summary>Null = by file type.</summary>
    public string? Category { get; set; }
    /// <summary>Scheduled runs: start the new downloads (true) or leave them waiting in the queue (false).</summary>
    public bool StartDownloads { get; set; }

    public GrabberSchedule Schedule { get; set; } = new();
    public DateTimeOffset? LastRun { get; set; }
    /// <summary>One line about the last run, for the window.</summary>
    public string? LastResult { get; set; }
    /// <summary>File addresses found by earlier runs (added, or already in the list); never added again.</summary>
    public HashSet<string> Seen { get; set; } = new(StringComparer.Ordinal);

    public GrabberOptions ToOptions(string? cookies = null) => new()
    {
        StartUrl = new Uri(StartUrl),
        Depth = Depth,
        Scope = Scope,
        ExternalPagesOneLevel = ExternalPagesOneLevel,
        FilesFromOtherSites = FilesFromOtherSites,
        Extensions = new HashSet<string>(Extensions, StringComparer.OrdinalIgnoreCase),
        MinSize = MinSize,
        MaxSize = MaxSize,
        LookUpSizes = LookUpSizes,
        Include = [.. Include],
        Exclude = [.. Exclude],
        MaxPages = MaxPages,
        MaxFiles = MaxFiles,
        RespectRobots = RespectRobots,
        Parallel = Parallel,
        PerHostDelay = TimeSpan.FromMilliseconds(Math.Max(0, PerHostDelayMs)),
        Cookies = cookies,
    };

    /// <summary>Copies the grabber's choices into the project (not cookies, not where files go).</summary>
    public void SetOptions(GrabberOptions o)
    {
        StartUrl = o.StartUrl.AbsoluteUri;
        Depth = o.Depth;
        Scope = o.Scope;
        ExternalPagesOneLevel = o.ExternalPagesOneLevel;
        FilesFromOtherSites = o.FilesFromOtherSites;
        Extensions = o.Extensions.Order(StringComparer.Ordinal).ToList();
        MinSize = o.MinSize;
        MaxSize = o.MaxSize;
        LookUpSizes = o.LookUpSizes;
        Include = [.. o.Include];
        Exclude = [.. o.Exclude];
        MaxPages = o.MaxPages;
        MaxFiles = o.MaxFiles;
        RespectRobots = o.RespectRobots;
        Parallel = o.Parallel;
        PerHostDelayMs = (int)o.PerHostDelay.TotalMilliseconds;
    }

    /// <summary>
    /// The first scheduled time after the last run (or after the project was made, if it never ran); null when
    /// there's no schedule. Missed runs (PC off) are not repeated: one catch-up run, then the normal rhythm.
    /// </summary>
    public DateTimeOffset? NextRun(TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var after = LastRun ?? Created;
        var s = Schedule;
        switch (s.Kind)
        {
            case GrabberScheduleKind.EveryHours:
                return after + TimeSpan.FromHours(Math.Clamp(s.Hours, 1, 720));
            case GrabberScheduleKind.Daily:
            case GrabberScheduleKind.Weekly:
                var local = TimeZoneInfo.ConvertTime(after, zone);
                for (int d = 0; d <= 8; d++)
                {
                    var date = DateOnly.FromDateTime(local.Date).AddDays(d);
                    if (s.Kind == GrabberScheduleKind.Weekly && s.Days.Count > 0 && !s.Days.Contains(date.DayOfWeek)) continue;
                    var wall = date.ToDateTime(s.Time);
                    if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);   // skipped by a clock change
                    var at = new DateTimeOffset(wall, zone.GetUtcOffset(wall));
                    if (at > after) return at;
                }
                return null;
            default:
                return null;
        }
    }

    public bool IsDue(DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Uri.TryCreate(StartUrl, UriKind.Absolute, out _) && NextRun(zone) is { } next && next <= now;
}

/// <summary>What one run of a project did.</summary>
public sealed record GrabberProjectRun(string ProjectId, string ProjectName, int Found, int Added, bool Cancelled, string Summary, string? Error = null);

/// <summary>
/// Saved grabber projects: list, save, rename, delete, and run them — by hand or on their schedule.
/// The app calls <see cref="TickAsync"/> about once a minute; due projects run one after another in the background
/// and add only files no earlier run has seen.
/// </summary>
public sealed class GrabberProjects
{
    /// <summary>Most file addresses remembered per project (oldest are forgotten first… in practice, never reached).</summary>
    public const int MaxSeen = 200_000;

    readonly TimeProvider _time;
    readonly Func<GrabberOptions, SiteGrabber> _newGrabber;
    readonly object _lock = new();
    readonly HashSet<string> _running = [];

    public string Folder { get; }

    static readonly Lazy<GrabberProjects> _default = new(() => new GrabberProjects());

    /// <summary>
    /// The app's one instance (data folder, system clock). The Grabber window and the periodic tick should both use
    /// it, so a project being run by the schedule isn't started twice.
    /// </summary>
    public static GrabberProjects Default => _default.Value;

    /// <summary>A project started or finished a run (raised on a background thread).</summary>
    public event EventHandler<GrabberProjectRun>? RunFinished;

    /// <param name="folder">Default: <c>&lt;AppPaths.DataDirectory&gt;\Grabber projects</c> (follows HAUL_DATA_DIR).</param>
    public GrabberProjects(string? folder = null, TimeProvider? time = null, Func<GrabberOptions, SiteGrabber>? newGrabber = null)
    {
        Folder = folder ?? Path.Combine(AppPaths.DataDirectory, "Grabber projects");
        _time = time ?? TimeProvider.System;
        _newGrabber = newGrabber ?? (o => new SiteGrabber(o));
    }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    string PathFor(string id) => Path.Combine(Folder, FileNames.Sanitize(id) + ".json");

    /// <summary>All saved projects, by name. Broken files are skipped.</summary>
    public IReadOnlyList<GrabberProject> List()
    {
        if (!Directory.Exists(Folder)) return [];
        var list = new List<GrabberProject>();
        foreach (var file in Directory.EnumerateFiles(Folder, "*.json"))
            if (Load(file) is { } p) list.Add(p);
        return list.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public GrabberProject? Get(string id) => File.Exists(PathFor(id)) ? Load(PathFor(id)) : null;

    static GrabberProject? Load(string file)
    {
        try
        {
            var p = JsonSerializer.Deserialize<GrabberProject>(File.ReadAllText(file), Json);
            if (p is null || string.IsNullOrWhiteSpace(p.Id)) return null;
            p.Seen = new HashSet<string>(p.Seen ?? [], StringComparer.Ordinal);
            p.Schedule ??= new GrabberSchedule();
            p.Schedule.Days ??= [];
            p.Extensions ??= [];
            p.Include ??= [];
            p.Exclude ??= [];
            return p;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Saves (creates or replaces) a project. Written to a temp file first, so a crash never leaves half a file.</summary>
    public void Save(GrabberProject project)
    {
        Directory.CreateDirectory(Folder);
        string path = PathFor(project.Id);
        string temp = path + ".tmp";
        lock (_lock)
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(project, Json));
            File.Move(temp, path, overwrite: true);
        }
    }

    public GrabberProject? Rename(string id, string name)
    {
        if (Get(id) is not { } p || string.IsNullOrWhiteSpace(name)) return null;
        p.Name = name.Trim();
        Save(p);
        return p;
    }

    public bool Delete(string id)
    {
        string path = PathFor(id);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    /// <summary>Projects whose scheduled time has come (and that aren't running now).</summary>
    public IReadOnlyList<GrabberProject> DueProjects(DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        lock (_lock)
            return List().Where(p => p.IsDue(now, zone) && !_running.Contains(p.Id)).ToList();
    }

    public bool IsRunning(string id) { lock (_lock) return _running.Contains(id); }

    /// <summary>
    /// The periodic tick: runs every due project, one after another, and returns what each did.
    /// Safe to call again while a run is going on (running projects are skipped).
    /// </summary>
    public async Task<IReadOnlyList<GrabberProjectRun>> TickAsync(DateTimeOffset now, DownloadStore store, CancellationToken cancellationToken = default)
    {
        var runs = new List<GrabberProjectRun>();
        foreach (var p in DueProjects(now))
        {
            if (cancellationToken.IsCancellationRequested) break;
            runs.Add(await RunAsync(p, store, cancellationToken).ConfigureAwait(false));
        }
        return runs;
    }

    /// <summary>
    /// Runs a project without any window: grabs, adds files no earlier run has seen (and that aren't in the download
    /// list already) to the project's queue — started or waiting as the project says — then saves the project with
    /// the new seen addresses and the run time. Cancelling adds nothing and leaves the project as it was.
    /// </summary>
    public async Task<GrabberProjectRun> RunAsync(GrabberProject project, DownloadStore store, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_running.Add(project.Id))
                return new GrabberProjectRun(project.Id, project.Name, 0, 0, false, "Already running.");
        }
        try
        {
            // Work on the saved copy when there is one, so edits in an open window don't race with the run.
            var p = Get(project.Id) ?? project;
            GrabberProjectRun run;
            try
            {
                var result = await _newGrabber(p.ToOptions()).RunAsync(null, cancellationToken).ConfigureAwait(false);
                if (result.Cancelled || cancellationToken.IsCancellationRequested)
                    return Finish(new GrabberProjectRun(p.Id, p.Name, result.Files.Count, 0, true, "Stopped before it finished; nothing was added."));

                var fresh = result.Files.Where(f => !p.Seen.Contains(f.Url.AbsoluteUri)).ToList();
                var added = fresh.Count == 0 ? new LinkAddResult(0, 0, 0, []) : LinkLists.AddToStore(store, fresh.Select(f => new LinkEntry
                {
                    Url = f.Url.AbsoluteUri,
                    FileName = f.FileName,
                    Size = f.Size,
                    Referrer = f.FoundOn.AbsoluteUri,
                }), new LinkAddOptions
                {
                    Folder = p.Folder,
                    QueueId = p.QueueId,
                    Category = p.Category,
                    UseSavedFolders = false,
                    UseSavedQueues = false,
                    SkipExisting = true,
                    Start = p.StartDownloads,
                });
                foreach (var f in result.Files) p.Seen.Add(f.Url.AbsoluteUri);
                if (p.Seen.Count > MaxSeen) p.Seen = p.Seen.Skip(p.Seen.Count - MaxSeen).ToHashSet(StringComparer.Ordinal);
                string summary = $"{result.Files.Count:N0} file(s) found on {result.PagesRead:N0} page(s); {added.Added:N0} new added.";
                run = new GrabberProjectRun(p.Id, p.Name, result.Files.Count, added.Added, false, summary);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                run = new GrabberProjectRun(p.Id, p.Name, 0, 0, false, "The run failed: " + e.Message, e.Message);
            }
            catch (OperationCanceledException)
            {
                return Finish(new GrabberProjectRun(p.Id, p.Name, 0, 0, true, "Stopped before it finished; nothing was added."));
            }
            // Record the run even when it failed, so a broken site isn't retried every minute.
            p.LastRun = _time.GetLocalNow();
            p.LastResult = run.Summary;
            Save(p);
            return Finish(run);
        }
        finally
        {
            lock (_lock) _running.Remove(project.Id);
        }

        GrabberProjectRun Finish(GrabberProjectRun r)
        {
            try { RunFinished?.Invoke(this, r); } catch (Exception) { }
            return r;
        }
    }
}
