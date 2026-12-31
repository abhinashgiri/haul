using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Haul.Core;

namespace Haul.App;

/// <summary>
/// "Set up the browser extension" (port of ExtensionSetup.swift): checks that the extension folder is complete (and
/// repairs it), copies its path, opens the browser; the light turns green once the extension talks to Haul.
/// If the folder can't be made ready, the window says why instead of sending the user to the browser.
/// The words of the steps are in <see cref="ExtensionSetupText"/>.
/// </summary>
public sealed class ExtensionSetupWindow : Window
{
    readonly TextBlock _status = Id(new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }, "ExtSetupStatus");
    readonly TextBlock _copied = Id(new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) }, "ExtSetupCopyStatus");
    readonly TextBlock _problem = Id(new TextBlock { TextWrapping = TextWrapping.Wrap }, "ExtSetupProblem");
    readonly StackPanel _problemPanel = new() { Visibility = Visibility.Collapsed };
    readonly StackPanel _steps = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock _checking = Id(Shell.Text("Getting the extension ready…", subtle: true), "ExtSetupChecking");
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    public ExtensionSetupWindow()
    {
        Theme.Attach(this);
        Title = "Set up the browser extension";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 0) };
        panel.Children.Add(Shell.Text("Catch downloads from your browser", 18, bold: true));
        panel.Children.Add(Spacer(6));
        panel.Children.Add(Shell.Text("With Haul's extension, files you download in Edge, Chrome, Brave, Opera or Vivaldi go to Haul (faster, and they can be paused and resumed), and videos get a “Download” button. It takes about a minute, once per browser.", subtle: true));
        panel.Children.Add(Spacer(12));
        panel.Children.Add(_checking);
        BuildProblem();
        panel.Children.Add(_problemPanel);
        BuildSteps();
        panel.Children.Add(_steps);
        panel.Children.Add(Spacer(12));
        panel.Children.Add(_status);
        panel.Children.Add(Spacer(4));
        panel.Children.Add(Shell.Text("Browsers may show a note about developer-mode extensions when they start; that's expected. If the browser is open while Haul is updated, restart it to update the extension too.", 12, subtle: true));

        // On a low screen the steps scroll; "Done" stays visible.
        var done = Shell.ButtonRow(Id(Shell.Button("Done", Close, isDefault: true, isCancel: true), "ExtSetupDoneButton"));
        done.Margin = new Thickness(24, 12, 24, 20);
        DockPanel.SetDock(done, Dock.Bottom);
        var root = new DockPanel();
        root.Children.Add(done);
        root.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        UpdateStatus();
        App.Current.ExtensionSeen += UpdateStatus;
        _timer.Tick += (_, _) => UpdateStatus();
        _timer.Start();
        Closed += (_, _) => { _timer.Stop(); App.Current.ExtensionSeen -= UpdateStatus; };
        Loaded += async (_, _) => await PrepareAsync();
    }

    static Border Spacer(double h) => new() { Height = h };

    static T Id<T>(T element, string id) where T : DependencyObject
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    // MARK: Content

    void BuildProblem()
    {
        _problemPanel.Children.Add(Shell.Text("The extension isn't ready yet", 14, bold: true));
        _problemPanel.Children.Add(Spacer(4));
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "Bad");
        _problemPanel.Children.Add(_problem);
        _problemPanel.Children.Add(Spacer(8));
        var retry = Id(Shell.Button("Try again", async () => await PrepareAsync()), "ExtSetupRetryButton");
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        retry.Margin = new Thickness(0);
        _problemPanel.Children.Add(retry);
    }

    void BuildSteps()
    {
        AddStep(1, ExtensionSetupText.Step1);
        var buttons = new WrapPanel { Margin = new Thickness(20, 0, 0, 0) };
        var browsers = ExtensionSetup.FindBrowsers();
        foreach (var b in browsers)
        {
            var button = Id(Shell.Button($"Open in {b.Name}", async () => await OpenInAsync(b)), $"ExtSetupOpen{b.Name}Button");
            button.Margin = new Thickness(0, 0, 8, 4);
            buttons.Children.Add(button);
        }
        string? firefox = ExtensionSetup.FindFirefox();
        if (browsers.Count == 0 && firefox is null) buttons.Children.Add(Shell.Text("No supported browser found. Install Microsoft Edge or Google Chrome, then open this window again (Settings › Browser).", subtle: true));
        _steps.Children.Add(buttons);
        if (firefox is not null)
        {
            // Firefox installs only add-ons signed by Mozilla, so "Load unpacked" doesn't apply there.
            _steps.Children.Add(Shell.Text("Firefox: support is coming soon. Firefox only installs add-ons signed by Mozilla, so it needs a signed Haul add-on (.xpi) that you'll be able to install with one click. Until then, use Edge or Chrome for downloads you want Haul to catch, or copy links (Haul offers copied links).", 12, subtle: true));
            _steps.Children.Add(Spacer(6));
        }

        var folder = Id(new TextBox { Text = ExtensionSetup.Folder, IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center }, "ExtSetupFolderBox");
        AutomationProperties.SetName(folder, "Location of the extension folder");
        folder.GotKeyboardFocus += (_, _) => folder.SelectAll();
        var copy = Id(Shell.Button("Copy location", async () => await CopyAsync()), "ExtSetupCopyButton");
        var show = Id(Shell.Button("Show folder", ShowFolder), "ExtSetupShowFolderButton");
        DockPanel.SetDock(show, Dock.Right);
        DockPanel.SetDock(copy, Dock.Right);
        var row = new DockPanel { Margin = new Thickness(20, 0, 0, 0) };
        row.Children.Add(show);
        row.Children.Add(copy);
        row.Children.Add(folder);
        _steps.Children.Add(row);
        _copied.Margin = new Thickness(20, 4, 0, 0);
        _steps.Children.Add(_copied);
        _steps.Children.Add(Spacer(8));

        AddStep(2, ExtensionSetupText.Step2);
        AddStep(3, ExtensionSetupText.Step3);
        AddStep(4, ExtensionSetupText.Step4);
        _steps.Children.Add(PickerDrawing());
        _steps.Children.Add(Spacer(8));
        _steps.Children.Add(Shell.Text(ExtensionSetupText.NoItems, 12, subtle: true));
        _steps.Children.Add(Spacer(4));
        _steps.Children.Add(Shell.Text(ExtensionSetupText.ManifestMissing, 12, subtle: true));
    }

    void AddStep(int number, string text)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var n = new TextBlock { Text = $"{number}.", FontSize = 13, Width = 20 };
        DockPanel.SetDock(n, Dock.Left);
        row.Children.Add(n);
        row.Children.Add(Id(Shell.Text(text), $"ExtSetupStep{number}"));
        _steps.Children.Add(row);
    }

    /// <summary>A small sketch of Windows' folder window: which box to use, and which not.</summary>
    static Border PickerDrawing()
    {
        static Border Box(string text, string line, double thickness, string color, double width = double.NaN)
        {
            var label = Shell.Text(text, 11);
            label.TextWrapping = TextWrapping.NoWrap;
            label.SetResourceReference(TextBlock.ForegroundProperty, color);
            var box = new Border { Child = label, BorderThickness = new Thickness(thickness), Padding = new Thickness(6, 2, 6, 2), Width = width, Margin = new Thickness(4, 0, 0, 0) };
            box.SetResourceReference(Border.BorderBrushProperty, line);
            box.SetResourceReference(Border.BackgroundProperty, "Bg");
            return box;
        }
        static DockPanel Row(UIElement fill, params UIElement[] right)
        {
            var row = new DockPanel();
            foreach (var r in right.Reverse()) { DockPanel.SetDock(r, Dock.Right); row.Children.Add(r); }
            row.Children.Add(fill);
            return row;
        }

        var content = new StackPanel();
        content.Children.Add(Row(Box("›  This PC  ›  …", "Line", 1, "SubtleFg"), Box("✕  Search: not here", "Bad", 1, "Bad", 150)));
        var list = Shell.Text("Only folders are listed here, not files, so it can look empty. That's normal.", 11, subtle: true);
        list.HorizontalAlignment = HorizontalAlignment.Center;
        list.Margin = new Thickness(0, 12, 0, 12);
        content.Children.Add(list);
        var name = Shell.Text("Folder:", 11);
        name.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(name, Dock.Left);
        var bottom = new DockPanel();
        bottom.Children.Add(name);
        bottom.Children.Add(Box("Click here, then Ctrl+A, Ctrl+V", "Accent", 2, "Accent"));
        content.Children.Add(bottom);
        content.Children.Add(Spacer(6));
        content.Children.Add(Row(new Border(), Box("Select Folder", "Accent", 2, "Accent"), Box("Cancel", "Line", 1, "SubtleFg")));

        var frame = new Border { Child = content, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(20, 2, 0, 0) };
        frame.SetResourceReference(Border.BorderBrushProperty, "Line");
        frame.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        return frame;
    }

    // MARK: Actions

    /// <summary>Checks and repairs the folder; shows the steps, or what's wrong with a "Try again". True when it's ready.</summary>
    async Task<bool> PrepareAsync()
    {
        IsEnabled = false;
        ExtensionFolderState state;
        try { state = await Task.Run(() => ExtensionSetup.Prepare()); }
        catch (Exception e)
        {
            App.LogError("Extension folder", e);
            state = new ExtensionFolderState(e.Message);
        }
        finally { IsEnabled = true; }
        _checking.Visibility = Visibility.Collapsed;
        _problem.Text = state.Problem ?? "";
        _problemPanel.Visibility = state.Ready ? Visibility.Collapsed : Visibility.Visible;
        _steps.Visibility = state.Ready ? Visibility.Visible : Visibility.Collapsed;
        return state.Ready;
    }

    async Task OpenInAsync(ChromiumBrowser browser)
    {
        if (!await PrepareAsync() || !await CopyAsync()) return;   // both say what's wrong in the window
        if (ExtensionSetup.OpenExtensionsPage(browser))
            Say($"✓ Copied. Now in {browser.Name}: if you don't see the extensions page, type {browser.ExtensionsPage} in the address bar and press Enter.", good: true);
        else
            Say($"Haul couldn't start {browser.Name}. Open it yourself, type {browser.ExtensionsPage} in the address bar and press Enter. (The location is copied.)", good: false);
    }

    async Task<bool> CopyAsync()
    {
        string folder = ExtensionSetup.Folder;
        bool ok = await ExtensionSetup.CopyWithRetryAsync(() => Clipboard.SetText(folder), () => Clipboard.GetText() == folder);
        if (ok) Say("✓ Copied", good: true);
        else Say("Couldn't copy: another program is using the clipboard. Try again, or click the location above and press Ctrl+C.", good: false);
        return ok;
    }

    void ShowFolder()
    {
        if (!ExtensionSetup.RevealFolder()) Say("Couldn't open the folder in Explorer.", good: false);
    }

    void Say(string text, bool good)
    {
        _copied.Text = text;
        _copied.SetResourceReference(TextBlock.ForegroundProperty, good ? "Good" : "Bad");
        _copied.Visibility = Visibility.Visible;
    }

    void UpdateStatus()
    {
        var s = App.Current.Settings.Current;
        bool connected = s.ExtensionLastSeen is { } seen && DateTimeOffset.Now - seen < TimeSpan.FromMinutes(10);
        if (!s.BrowserIntegration)
        {
            _status.Text = "Browser downloads are turned off in Settings › Browser.";
            _status.SetResourceReference(TextBlock.ForegroundProperty, "SubtleFg");
        }
        else if (connected)
        {
            _status.Text = "● Connected — the extension is talking to Haul.";
            _status.SetResourceReference(TextBlock.ForegroundProperty, "Good");
        }
        else if (s.ExtensionLastSeen is { } last)
        {
            _status.Text = $"● The extension has worked with Haul before (last seen {last.LocalDateTime:d MMM, HH:mm}). Set it up again only for another browser.";
            _status.SetResourceReference(TextBlock.ForegroundProperty, "Good");
        }
        else
        {
            _status.Text = "○ Waiting for the extension… (this turns green once it's loaded)";
            _status.SetResourceReference(TextBlock.ForegroundProperty, "SubtleFg");
        }
    }
}
