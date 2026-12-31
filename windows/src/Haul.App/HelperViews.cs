using System.Windows;
using System.Windows.Controls;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

public partial class App
{
    /// <summary>
    /// In the background, after the helpers were copied: can Windows start each of them? Cheap (three tiny programs, and
    /// yt-dlp at most once a day unless it had a problem) and offline. The result is in Settings › Video, a strip in the
    /// main window, and helpers.json in Haul's data folder.
    /// </summary>
    async Task CheckHelpersAsync()
    {
        string file = Path.Combine(AppPaths.DataDirectory, "helpers.json");
        var monitor = HelperMonitor.Shared;
        monitor.Load(file);
        // What the last run already told; only new problems pop up, the strip in the window stays either way.
        var told = monitor.Problems.ToHashSet();
        monitor.Changed += () =>
        {
            monitor.Save(file);
            Dispatcher.BeginInvoke(() =>
            {
                var problems = monitor.Problems;
                var news = problems.Where(told.Add).ToList();
                told.IntersectWith(problems);
                // Windows cuts notifications at 255 characters: the reason first, all of it one click away.
                if (news.Count > 0) Tray.Notify("Some video features won't work", $"{news[0].FileName}: {news[0].Loss} Normal file downloads still work. Click for details.",
                    error: true, onClick: () => ShowSettings("video"));
            });
        };
        try { await monitor.CheckAllAsync(cancellationToken: _exitToken.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception e) { LogError("Checking the helper programs", e); }
        monitor.Save(file);
        await KeepYtdlpUpdatedAsync().ConfigureAwait(false);
    }

    /// <summary>What the last yt-dlp update did, for Settings › Video.</summary>
    public static YtdlpUpdateResult? LastYtdlpUpdate { get; private set; }

    /// <summary>Video sites change often, so yt-dlp is kept current: once a day, in the background, never while Haul starts.</summary>
    async Task KeepYtdlpUpdatedAsync()
    {
        if (!YtdlpUpdater.Allowed) return;
        try
        {
            for (var wait = TimeSpan.FromMinutes(2); ; wait = TimeSpan.FromHours(6))
            {
                await Task.Delay(wait, _exitToken.Token).ConfigureAwait(false);
                if (!Settings.Current.AutoUpdateTools) continue;
                var result = await new YtdlpUpdater().RunAsync(cancellationToken: _exitToken.Token).ConfigureAwait(false);
                if (result.Outcome is not (YtdlpUpdateOutcome.NotDue or YtdlpUpdateOutcome.Busy)) LastYtdlpUpdate = result;
                if (result.Outcome == YtdlpUpdateOutcome.Updated) await HelperMonitor.Shared.CheckAsync("yt-dlp", force: true, _exitToken.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { LogError("Updating yt-dlp", e); }
    }
}

/// <summary>The strip in the main window while a helper can't run. Takes no space otherwise.</summary>
public sealed class HelperNotice : Border
{
    readonly TextBlock _text = Shell.Text("");
    IReadOnlyList<HelperProblem> _hidden = [];

    public HelperNotice()
    {
        Visibility = Visibility.Collapsed;
        Padding = new Thickness(10, 6, 10, 6);
        BorderThickness = new Thickness(0, 0, 0, 1);
        SetResourceReference(BorderBrushProperty, "Line");
        SetResourceReference(BackgroundProperty, "PanelBg");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_text, "HelperNoticeText");
        _text.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(Shell.Button("Details", () => App.Current.ShowSettings("video")));
        buttons.Children.Add(Shell.Button("Hide", () => { _hidden = HelperMonitor.Shared.Problems; Update(); }));
        DockPanel.SetDock(buttons, Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(_text);
        Child = row;
        HelperMonitor.Shared.Changed += () => Dispatcher.BeginInvoke(Update);
        Update();
    }

    void Update()
    {
        var problems = HelperMonitor.Shared.Problems;
        bool show = problems.Any(p => !_hidden.Contains(p));
        Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) _text.Text = "⚠ " + (problems.Count == 1
            ? problems[0].Message
            : $"{string.Join(", ", problems.Select(p => p.FileName))} can't run on this PC. {problems[^1].Loss} Normal file downloads still work.");
    }
}

/// <summary>Settings › Video: every helper program and whether Windows lets it run.</summary>
public sealed class HelperStatusPanel : StackPanel
{
    readonly StackPanel _list = new();
    readonly Button _again;

    public HelperStatusPanel()
    {
        _again = Shell.Button("Check again", CheckAgain);
        _again.HorizontalAlignment = HorizontalAlignment.Left;
        _again.Margin = new Thickness(0, 8, 0, 0);
        Children.Add(_list);
        Children.Add(_again);
        Action changed = () => Dispatcher.BeginInvoke(Update);
        Loaded += (_, _) => { HelperMonitor.Shared.Changed -= changed; HelperMonitor.Shared.Changed += changed; Update(); };
        Unloaded += (_, _) => HelperMonitor.Shared.Changed -= changed;
        Update();
    }

    async void CheckAgain()
    {
        _again.IsEnabled = false;
        _again.Content = "Checking…";
        try { await Task.Run(() => HelperMonitor.Shared.CheckAllAsync(force: true)); }
        catch (Exception e) { App.LogError("Checking the helper programs", e); }
        _again.Content = "Check again";
        _again.IsEnabled = true;
        Update();
    }

    void Update()
    {
        _list.Children.Clear();
        var statuses = HelperMonitor.Shared.Statuses;
        if (statuses.Count == 0) _list.Children.Add(Shell.Text("Not checked yet.", subtle: true));
        foreach (var s in statuses)
        {
            var line = Shell.Text(s.State switch
            {
                HelperState.Working => $"✓ {s.Name}.exe works{(s.Version is { } v ? $" ({v})" : "")}",
                HelperState.Unsure => $"{s.Name}.exe didn't answer in time. Try “Check again”.",
                _ => $"⚠ {s.Problem!.Message}",
            });
            line.Margin = new Thickness(0, 4, 0, 0);
            System.Windows.Automation.AutomationProperties.SetAutomationId(line, "Helper-" + s.Name);
            _list.Children.Add(line);
        }
        if (App.LastYtdlpUpdate is { Message: { Length: > 0 } message })
            _list.Children.Add(Shell.Text("The last yt-dlp update didn't work: " + message, subtle: true));
    }
}
