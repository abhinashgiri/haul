using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

/// <summary>
/// Starts Haul: one instance per user, the download store and queue scheduler, the browser bridge, the tray icon,
/// clipboard watching and the windows. Port of the Mac's HaulApp + AppServices.
/// </summary>
public partial class App : Application
{
    public static new App Current => (App)Application.Current;
    public static string Version { get; } = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    public SettingsStore Settings { get; private set; } = null!;
    public DownloadStore Store { get; private set; } = null!;
    public AppActions Actions { get; private set; } = null!;
    public QueueScheduler Scheduler { get; private set; } = null!;
    /// <summary>Checks files kept up to date ("Synchronization").</summary>
    public SyncManager Sync { get; private set; } = null!;
    public BrowserBridge? Bridge { get; private set; }
    public TrayIcon Tray { get; private set; } = null!;

    /// <summary>The extension pinged (raised on the UI thread), for the setup window's "Connected" light.</summary>
    public event Action? ExtensionSeen;
    /// <summary>Settings were saved (raised on the UI thread).</summary>
    public event Action? SettingsChanged;

    SingleInstance? _instance;
    MainWindow? _main;
    DropTargetWindow? _drop;
    ExtensionSetupWindow? _setup;
    SettingsWindow? _settingsWindow;
    ClipboardWatcher _clipboard = null!;
    HwndSource? _clipboardWindow;
    DateTimeOffset _lastSeenSaved;
    bool _exiting;

    public bool IsExiting => _exiting;

    /// <summary>Haul is about to copy a link itself ("Copy link"): don't offer it back.</summary>
    public void IgnoreNextClipboardChange() => _ignoreClipboardUntil = DateTime.UtcNow.AddSeconds(1);
    DateTime _ignoreClipboardUntil;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new SingleInstance();
        if (!_instance.IsFirst)
        {
            SingleInstance.Forward(e.Args.Length > 0 ? e.Args : ["--show"]);
            _instance.Dispose();
            _instance = null;
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;
        Directory.CreateDirectory(AppPaths.DataDirectory);

        Settings = new SettingsStore();
        // Proxy and site logins for every connection (HTTP, FTP, yt-dlp), before anything downloads.
        var network = Haul.Core.App.NetworkSettingsStore.Initialize();
        Theme.Apply(Settings.Current.Theme);

        var system = new SystemActions(Dispatcher, () => Settings.Current, ConfirmWhenDone,
            path => Dispatcher.BeginInvoke(() => Tray.Notify("File removed by your antivirus",
                $"Windows' antivirus found a problem with \"{Path.GetFileName(path)}\" and removed it.", error: true)),
            (title, message) => Dispatcher.BeginInvoke(() => Tray.Notify(title, message, error: true)));
        // Passwords from links ("ftp://user:password@…") are kept in Windows Credential Manager, not in downloads.json.
        Store = new DownloadStore(Settings, new EngineRunner(), system: system, secrets: network.Secrets);
        Actions = new AppActions(Store, Settings);
        Scheduler = new QueueScheduler(Store, Settings);
        Sync = new SyncManager(Store, Settings);
        _clipboard = new ClipboardWatcher(Settings);

        Tray = new TrayIcon(this);
        Store.DownloadCompleted += (_, item) => Dispatcher.BeginInvoke(() => { OnCompleted(item); QuitIfAsked(item.Id, succeeded: true); });
        Store.QuotaChanged += (_, until) => Dispatcher.BeginInvoke(() =>
        {
            if (until is { } at) Tray.Notify("Download quota reached", $"Downloads continue by themselves at {at.ToLocalTime():HH:mm}. (Settings › Connections)");
        });
        Store.QueueDone += (_, request) => Dispatcher.BeginInvoke(() =>
        {
            if (request.QueueId != QueueSettings.MainId) Tray.Notify($"{request.QueueName} is finished", "Every download of this queue has ended.");
        });
        Store.DownloadFailed += (_, item) => Dispatcher.BeginInvoke(() =>
        {
            QuitIfAsked(item.Id, succeeded: false);
            Sounds.Play(Settings.Current, Settings.Current.Sounds.Failed, System.Media.SystemSounds.Hand);
            Tray.Notify(item.Replace == ReplaceMode.SyncUpdate ? "Couldn't update a file" : "Download failed", $"{item.DisplayName}\n{item.Error}", error: true);
        });
        Store.Synchronized += (_, item) => Dispatcher.BeginInvoke(() =>
        {
            Sounds.Play(Settings.Current, Settings.Current.Sounds.Complete, System.Media.SystemSounds.Asterisk);
            Tray.Notify("File updated", $"A new version of {item.DisplayName} was downloaded.", onClick: () => Shell.ShowInFolder(item.SavedPath, item.Folder));
        });
        Store.ItemAdded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            // One sound for a whole playlist or batch, not one per item.
            if (DateTime.UtcNow - _lastAddSound < TimeSpan.FromSeconds(2)) return;
            _lastAddSound = DateTime.UtcNow;
            Sounds.Play(Settings.Current, Settings.Current.Sounds.Added, null);
        });
        Store.AllDone += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            Sounds.Play(Settings.Current, Settings.Current.Sounds.AllDone, null);
            if (_quitWhenIdle && _quitAfter.Count == 0) ExitHaul(confirm: false);
        });
        Scheduler.Fired += (_, ev) => Dispatcher.BeginInvoke(() =>
        {
            string name = Settings.Current.Queue(ev.QueueId)?.Name ?? "Queue";
            Tray.Notify(ev.Started ? $"{name} started" : $"{name} stopped",
                ev.Started ? "Scheduled downloads are starting." : "Scheduled stop time reached; downloads will continue next time.");
        });
        Settings.Changed += (_, _) => Dispatcher.BeginInvoke(OnSettingsChanged);

        Store.Start();
        Scheduler.Start();
        Sync.Start();
        UpdateBridge();
        StartClipboardWatcher();
        WindowsIntegration.RegisterProtocol();
        _appliedStartWithWindows = Settings.Current.StartWithWindows;
        WindowsIntegration.SetStartWithWindows(_appliedStartWithWindows);
        Task.Run(() =>
        {
            WindowsIntegration.InstallBundledTools();
            YtdlpInstall.CleanUp();
            try { ExtensionSetup.Sync(); } catch (Exception) { }
            _ = CheckHelpersAsync();
        });
        // The window comes last: catching browser downloads and the queue must work even if it fails to load.
        _main = new MainWindow();
        _instance.Listen(args => Dispatcher.BeginInvoke(() => HandleArguments(args, fromOtherLaunch: true)));

        var command = AppCommand.Parse(e.Args);
        // Started hidden (with Windows), or only to add a download without questions (/d … /n or /a).
        bool hidden = command.Hidden || (command.Url is not null && (command.Silent || command.AddToQueue));
        if (!hidden) ShowMain();
        if (Settings.CorruptBackupPath is not null || Store.CorruptBackupPath is not null)
            Tray.Notify("Haul started fresh", "A saved settings or download list file could not be read, so it was set aside.", error: true);
        if (!Settings.Current.ExtensionSetupShown)
        {
            Settings.Update(s => s.ExtensionSetupShown = true);
            ShowExtensionSetup();
        }
        HandleArguments(e.Args, fromOtherLaunch: false);
        StartUpdateChecks();
        StartGrabberProjects();
    }

    // MARK: Scheduled grabber projects

    DispatcherTimer? _grabberTimer;
    readonly CancellationTokenSource _exitToken = new();
    bool _grabberTicking;

    /// <summary>Once a minute: saved grabber projects whose schedule is due run in the background (Tasks › Grabber projects).</summary>
    void StartGrabberProjects()
    {
        Haul.Core.Grabber.GrabberProjects.Default.RunFinished += (_, run) => Dispatcher.BeginInvoke(() =>
        {
            if (run.Error is { } error) Tray.Notify($"Grabber: {run.ProjectName}", LinkCredentials.Redact(error), error: true);
            else if (run.Added > 0) Tray.Notify($"Grabber: {run.ProjectName}", run.Summary);
        });
        _grabberTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _grabberTimer.Tick += async (_, _) =>
        {
            if (_grabberTicking || _exiting) return;   // a long run is still going: the next tick picks up what's due
            _grabberTicking = true;
            try { await Haul.Core.Grabber.GrabberProjects.Default.TickAsync(DateTimeOffset.Now, Store, _exitToken.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LogError("Grabber projects", ex); }
            finally { _grabberTicking = false; }
        };
        _grabberTimer.Start();
    }

    /// <summary>Appends to errors.log in Haul's data folder (passwords in links are hidden).</summary>
    public static void LogError(string what, Exception e)
    {
        try { File.AppendAllText(Path.Combine(AppPaths.DataDirectory, "errors.log"), $"{DateTime.Now:u} {what}: {LinkCredentials.Redact(e.ToString())}\n\n"); }
        catch (Exception) { }
    }

    // MARK: Command line and links from outside

    /// <summary>
    /// Plain links and haul:// links open the Add dialog; IDM's <c>/d URL [/p folder] [/f name] [/a] [/n] [/q] [/s]</c>
    /// works too (see <see cref="AppCommand"/>). A second launch forwards its command line here.
    /// </summary>
    async void HandleArguments(string[] args, bool fromOtherLaunch)
    {
        var command = AppCommand.Parse(args);
        bool handled = false;
        if (command.Show) { ShowMain(); handled = true; }
        foreach (var arg in command.Links)
        {
            var result = arg.StartsWith("haul:", StringComparison.OrdinalIgnoreCase) ? Actions.OpenHaulUrl(arg) : Actions.LinkDropped(arg);
            if (result.Action == IncomingAction.ShowAddDialog && result.Pending is { } pending) { ShowAdd(pending); handled = true; }
        }
        if (command.Url is not null)
        {
            handled = true;
            try
            {
                var result = await Actions.FromCommandLineAsync(command);
                if (result.Action == IncomingAction.ShowAddDialog && result.Pending is { } pending) ShowAdd(pending, bringToFront: true);
                else if (result.Item is { } item)
                {
                    if (command.QuitWhenDone) _quitAfter.Add(item.Id);
                    if (item.State == DownloadState.Scheduled) Tray.Notify("Added to the main queue", $"{item.DisplayName} starts with the main queue.");
                    else Tray.Notify("Downloading", item.DisplayName);
                }
                else Tray.Notify("Couldn't add the download", result.Reason ?? LinkDetection.UnsupportedMessage, error: true);
            }
            catch (Exception ex) { Tray.Notify("Couldn't add the download", LinkCredentials.Redact(ex.Message), error: true); }
        }
        else if (command.Warnings.Count > 0 && (command.FileName is not null || command.Folder is not null || command.Silent))
            Tray.Notify("Haul's command line", string.Join(" ", command.Warnings) + " Use: Haul.exe /d <link> [/p folder] [/f name] [/a] [/n] [/q] [/s]", error: true);
        if (command.StartMainQueue) { Store.StartQueue(QueueSettings.MainId); handled = true; }
        if (fromOtherLaunch && !handled) ShowMain();
    }

    // /q: close Haul when these downloads have ended — finished, or failed for good (DownloadFailed only fires once
    // no automatic retry is left; while one waits, the item isn't done) — and nothing else is running or waiting.
    readonly HashSet<Guid> _quitAfter = [];
    bool _quitWhenIdle;

    void QuitIfAsked(Guid id, bool succeeded)
    {
        if (!_quitAfter.Remove(id)) return;
        _quitWhenIdle = true;
        if (_quitAfter.Count > 0) return;
        if (!Store.Items.Any(i => i.State is DownloadState.Running or DownloadState.Queued || i.WaitingToRetry)) ExitHaul(confirm: false);
        // otherwise AllDone closes Haul when the rest has finished
    }

    // MARK: Updates

    DispatcherTimer? _updateTimer;

    /// <summary>Weekly look for a newer Haul (Settings › General; never installs anything).</summary>
    void StartUpdateChecks()
    {
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _updateTimer.Tick += (_, _) => _ = CheckForUpdatesAsync(manual: false);
        _updateTimer.Start();
        _ = CheckForUpdatesAsync(manual: false);
    }

    /// <summary>
    /// Asks GitHub for the newest Haul for Windows. Automatic checks run weekly and only speak up when there is something new;
    /// "Check now" (<paramref name="manual"/>) always answers. Returns the newer release, if any.
    /// </summary>
    public async Task<UpdateInfo?> CheckForUpdatesAsync(bool manual)
    {
        var s = Settings.Current;
        if (!manual && (!s.CheckForUpdates || !UpdateChecker.IsDue(s.LastUpdateCheck, DateTimeOffset.Now))) return null;
        var update = await new UpdateChecker().CheckAsync(Version);
        Settings.Update(x => x.LastUpdateCheck = DateTimeOffset.Now);
        if (update is not null)
            Tray.Notify($"Haul {update.Version.ToString(3)} is available", "Click to open the download page. (You have " + Version + ".)",
                onClick: () => Shell.Open(update.PageUrl));
        return update;
    }

    /// <summary>A link dropped on a window or the drop target, or typed.</summary>
    public void LinkDropped(string text)
    {
        var result = Actions.LinkDropped(text);
        if (result.Pending is { } pending) ShowAdd(pending);
        else Tray.Notify("Not a link", LinkDetection.UnsupportedMessage, error: true);
    }

    Task OnBrowserAdd(BridgeAddRequest r)
    {
        // The extension waits for the answer, so decide in the background and answer at once.
        var link = new IncomingLink(r.Url, r.Filename, r.Referrer, r.Cookies, r.UserAgent, r.PageTitle, r.Direct);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await Actions.ReceivedFromBrowserAsync(link).ConfigureAwait(false);
                await Dispatcher.BeginInvoke(() =>
                {
                    if (result.Action == IncomingAction.ShowAddDialog && result.Pending is { } p) ShowAdd(p, bringToFront: true);
                    else if (result.Action == IncomingAction.Started && result.Item is { } item)
                        Tray.Notify("Downloading", item.DisplayName);
                });
            }
            catch (Exception) { }
        });
        return Task.CompletedTask;
    }

    // MARK: Windows

    public void ShowMain()
    {
        _main ??= new MainWindow();
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    public MainWindow? MainView => _main;

    public void ShowAdd(PendingAdd? pending = null, bool bringToFront = false)
    {
        var window = new AddDownloadWindow(pending);
        if (_main is { IsVisible: true }) window.Owner = _main;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Show();
        if (bringToFront) { window.Topmost = true; window.Activate(); window.Topmost = false; }
        else window.Activate();
    }

    public void ShowSettings(string? tab = null)
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow();
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            if (_main is { IsVisible: true }) _settingsWindow.Owner = _main;
            else _settingsWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        _settingsWindow.SelectTab(tab);
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    public void ShowExtensionSetup()
    {
        if (_setup is null)
        {
            _setup = new ExtensionSetupWindow();
            _setup.Closed += (_, _) => _setup = null;
        }
        _setup.Show();
        _setup.Activate();
    }

    public bool DropTargetVisible => _drop is { IsVisible: true };

    public void ToggleDropTarget()
    {
        if (_drop is { IsVisible: true }) { _drop.Close(); _drop = null; return; }
        _drop = new DropTargetWindow();
        _drop.Closed += (_, _) => _drop = null;
        _drop.Show();
    }

    void OnCompleted(DownloadItem item)
    {
        var s = Settings.Current;
        Sounds.Play(s, s.Sounds.Complete, System.Media.SystemSounds.Asterisk);
        if (s.ShowCompleteDialog) new CompleteWindow(item).Show();
        else if (s.NotifyOnComplete) Tray.Notify("Download complete", item.DisplayName);
    }

    void ConfirmWhenDone(WhenDoneRequest request) => new WhenDoneWindow(request).Show();

    DateTime _lastAddSound;

    /// <summary>"Check all now" (Synchronization): asks the server about every file kept up to date.</summary>
    public async Task CheckAllSyncNow()
    {
        int count = Store.Items.Count(SyncManager.IsEligible);
        if (count == 0)
        {
            Tray.Notify("Nothing to check", "No finished file is kept up to date. Right-click a file and choose “Keep this file up to date”.");
            return;
        }
        await Sync.CheckAllNowAsync();
        var kept = Store.Items.Where(i => i.KeepsInSync).ToList();
        int changed = kept.Count(i => i.Replace == ReplaceMode.SyncUpdate);
        int failed = kept.Count(i => i.Sync?.LastCheckFailed == true);
        Tray.Notify("Checked " + (count == 1 ? "1 file" : $"{count} files"),
            (changed > 0 ? $"{changed} changed and will be downloaded again. " : "Everything is up to date. ") + (failed > 0 ? $"{failed} couldn't be checked." : ""));
    }

    // MARK: Speed limiter (tray and Downloads menu)

    /// <summary>The choices: Off, then preset totals for all downloads; the current one is ticked.</summary>
    public List<(string Label, int KB, bool Checked)> SpeedLimiterChoices()
    {
        int current = Settings.Current.TotalSpeedLimitKB;
        var list = new List<(string, int, bool)> { ("Off (no limit)", 0, current == 0) };
        var presets = AppSettings.SpeedLimitChoicesKB.ToList();
        if (current > 0 && !presets.Contains(current)) presets.Add(current);
        foreach (int kb in presets.Order()) list.Add(($"Limit all downloads to {Format.Speed(kb * 1000.0)}", kb, kb == current));
        return list;
    }

    /// <summary>Sets the total limit (0 = off); remembers the last one for the on/off toggle. Applies to running downloads at once.</summary>
    public void SetSpeedLimiter(int kb) => Settings.Update(s =>
    {
        s.TotalSpeedLimitKB = Math.Max(0, kb);
        if (kb > 0) s.LastTotalSpeedLimitKB = kb;
    });

    /// <summary>IDM's "Speed limiter on/off".</summary>
    public void ToggleSpeedLimiter() =>
        SetSpeedLimiter(Settings.Current.TotalSpeedLimitKB > 0 ? 0 : Settings.Current.LastTotalSpeedLimitKB);

    // MARK: Settings, bridge, clipboard

    bool _appliedStartWithWindows;

    void OnSettingsChanged()
    {
        var s = Settings.Current;
        Theme.Apply(s.Theme);
        if (s.StartWithWindows != _appliedStartWithWindows)
        {
            _appliedStartWithWindows = s.StartWithWindows;
            WindowsIntegration.SetStartWithWindows(s.StartWithWindows);
        }
        UpdateBridge();
        SettingsChanged?.Invoke();
    }

    /// <summary>Browser integration on = the bridge listens; off = it stops, so the extension lets the browser download.</summary>
    void UpdateBridge()
    {
        bool want = Settings.Current.BrowserIntegration;
        if (want && Bridge is null)
        {
            var bridge = new BrowserBridge(Version, OnBrowserAdd);
            bridge.ExtensionSeen += OnExtensionSeen;
            // "Download all links" from the extension: pick which ones (each link gets only its own site's cookies).
            bridge.LinksReceived += request => Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    Extensions.PickPageLinks(_main is { IsVisible: true } main ? main : null, request);
                }
                catch (Exception ex) { LogError("Links from the browser", ex); }
            });
            if (bridge.Start()) Bridge = bridge;
            else
            {
                bridge.Dispose();
                Tray.Notify("Browser downloads unavailable",
                    $"Another program is using the connection Haul needs (port {BrowserBridge.DefaultPort}). Close it and restart Haul.", error: true);
            }
        }
        else if (!want && Bridge is not null)
        {
            Bridge.ExtensionSeen -= OnExtensionSeen;
            Bridge.Dispose();
            Bridge = null;
        }
    }

    void OnExtensionSeen() => Dispatcher.BeginInvoke(() =>
    {
        var now = DateTimeOffset.Now;
        if (now - _lastSeenSaved > TimeSpan.FromSeconds(30))
        {
            _lastSeenSaved = now;
            Settings.Update(s => s.ExtensionLastSeen = now);
        }
        ExtensionSeen?.Invoke();
    });

    const int WmClipboardUpdate = 0x031D;

    void StartClipboardWatcher()
    {
        try
        {
            var p = new HwndSourceParameters("HaulClipboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0 }; // message-only
            _clipboardWindow = new HwndSource(p);
            _clipboardWindow.AddHook(ClipboardHook);
            NativeMethods.AddClipboardFormatListener(_clipboardWindow.Handle);
        }
        catch (Exception) { }
    }

    IntPtr ClipboardHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && DateTime.UtcNow > _ignoreClipboardUntil)
        {
            // Read a little later: the copying app may still hold the clipboard.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                string? text = null;
                for (int i = 0; i < 3 && text is null; i++)
                {
                    try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
                    catch (Exception) { Thread.Sleep(50); }
                }
                if (text is { Length: > 0 and < 4096 } && _clipboard.Check(text) is { } url)
                    Tray.OfferLink(url);
            });
        }
        return IntPtr.Zero;
    }

    // MARK: Exit

    /// <param name="confirm">Ask first when downloads are running (Settings › General); false for "when done: close Haul".</param>
    public async void ExitHaul(bool confirm = true)
    {
        if (_exiting) return;
        int running = Store.RunningCount;
        if (confirm && running > 0 && Settings.Current.ConfirmExit)
        {
            string text = (running == 1 ? "1 download is" : $"{running} downloads are") +
                " still running. Exit Haul anyway?\n\nThey are paused and continue where they stopped the next time Haul starts.";
            var answer = _main is { IsVisible: true }
                ? MessageBox.Show(_main, text, "Exit Haul", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(text, "Exit Haul", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }
        _exiting = true;
        _updateTimer?.Stop();
        _grabberTimer?.Stop();
        try { _exitToken.Cancel(); } catch (Exception) { }
        try { _main?.SaveLayout(); } catch (Exception) { }
        try
        {
            Sync.Dispose();
            Scheduler.Dispose();
            Bridge?.Dispose();
            Bridge = null;
            if (_clipboardWindow is not null) { NativeMethods.RemoveClipboardFormatListener(_clipboardWindow.Handle); _clipboardWindow.Dispose(); }
            Tray.Dispose();
            foreach (Window w in Windows) w.Hide();
            await Store.PrepareForExitAsync(TimeSpan.FromSeconds(5));
            Store.Dispose();
        }
        catch (Exception) { }
        _instance?.Dispose();
        Shutdown();
    }

    void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Never write a password from a link into the log.
        try { File.AppendAllText(Path.Combine(AppPaths.DataDirectory, "errors.log"), $"{DateTime.Now:u} {LinkCredentials.Redact(e.Exception.ToString())}\n\n"); } catch (Exception) { }
        MessageBox.Show("Something went wrong in Haul:\n\n" + LinkCredentials.Redact(e.Exception.Message) + "\n\nHaul will keep running. Details were saved to errors.log in Haul's data folder.",
            "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}

static partial class NativeMethods
{
    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool AddClipboardFormatListener(IntPtr hwnd);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool RemoveClipboardFormatListener(IntPtr hwnd);
}

/// <summary>Event sounds: "" = none, "default" = the Windows sound for the event, else a .wav file.</summary>
static class Sounds
{
    public static void Play(AppSettings settings, string? choice, System.Media.SystemSound? fallback)
    {
        if (!settings.PlaySound || string.IsNullOrWhiteSpace(choice)) return;
        try
        {
            if (choice == "default") { (fallback ?? System.Media.SystemSounds.Asterisk).Play(); return; }
            if (!File.Exists(choice)) { fallback?.Play(); return; }
            var player = new System.Media.SoundPlayer(choice);
            player.Play();   // plays asynchronously
        }
        catch (Exception) { /* a broken sound file must not break anything */ }
    }
}
