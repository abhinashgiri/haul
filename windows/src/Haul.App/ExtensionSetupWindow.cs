using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Haul.Core;

namespace Haul.App;

/// <summary>
/// "Set up the browser extension" (port of ExtensionSetup.swift): open the browser's extensions page, show the
/// extension folder in Explorer and copy its path; the light turns green once the extension talks to Haul.
/// </summary>
public sealed class ExtensionSetupWindow : Window
{
    readonly TextBlock _status = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    public ExtensionSetupWindow()
    {
        Theme.Attach(this);
        Title = "Set up the browser extension";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(Shell.Text("Catch downloads from your browser", 18, bold: true));
        panel.Children.Add(Spacer(6));
        panel.Children.Add(Shell.Text("With Haul's extension, files you download in Edge, Chrome, Brave, Opera or Vivaldi go to Haul (faster, and they can be paused and resumed), and videos get a “Download” button. It takes about a minute, once per browser.", subtle: true));
        panel.Children.Add(Spacer(14));

        panel.Children.Add(Shell.Text("1.  Click your browser below. Haul opens its extensions page, opens the extension folder, and copies the folder's location.", 13));
        panel.Children.Add(Spacer(8));
        var buttons = new WrapPanel();
        var browsers = ExtensionSetup.FindBrowsers();
        foreach (var b in browsers)
        {
            var button = Shell.Button($"Open in {b.Name}", () => OpenIn(b));
            button.Margin = new Thickness(0, 0, 8, 8);
            buttons.Children.Add(button);
        }
        string? firefox = ExtensionSetup.FindFirefox();
        if (browsers.Count == 0 && firefox is null) buttons.Children.Add(Shell.Text("No supported browser found. Install Microsoft Edge or Google Chrome, then open this window again (Settings › Browser).", subtle: true));
        panel.Children.Add(buttons);
        if (firefox is not null)
        {
            // Firefox installs only add-ons signed by Mozilla, so "Load unpacked" doesn't apply there.
            panel.Children.Add(Spacer(4));
            panel.Children.Add(Shell.Text("Firefox: support is coming soon. Firefox only installs add-ons signed by Mozilla, so it needs a signed Haul add-on (.xpi) that you'll be able to install with one click. Until then, use Edge or Chrome for downloads you want Haul to catch, or copy links (Haul offers copied links).", 12, subtle: true));
            panel.Children.Add(Spacer(6));
        }
        panel.Children.Add(Spacer(6));
        panel.Children.Add(Shell.Text("2.  On the extensions page, turn on “Developer mode” (a switch at the top right, or bottom left in Edge).", 13));
        panel.Children.Add(Spacer(6));
        panel.Children.Add(Shell.Text("3.  Click “Load unpacked”. In the window that opens, paste the location (Ctrl+V) into the folder box at the top and press Enter, then click “Select Folder”.", 13));
        panel.Children.Add(Spacer(10));

        var folderRow = new DockPanel();
        var copy = Shell.Button("Copy location", CopyPath);
        DockPanel.SetDock(copy, Dock.Right);
        folderRow.Children.Add(copy);
        folderRow.Children.Add(new TextBox { Text = ExtensionSetup.Folder, IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center });
        panel.Children.Add(folderRow);
        panel.Children.Add(Spacer(16));
        panel.Children.Add(_status);
        panel.Children.Add(Spacer(4));
        panel.Children.Add(Shell.Text("Browsers may show a note about developer-mode extensions when they start; that's expected. If the browser is open while Haul is updated, restart it to update the extension too.", 12, subtle: true));
        panel.Children.Add(Shell.ButtonRow(Shell.Button("Done", Close, isDefault: true, isCancel: true)));
        Content = panel;

        UpdateStatus();
        App.Current.ExtensionSeen += UpdateStatus;
        _timer.Tick += (_, _) => UpdateStatus();
        _timer.Start();
        Closed += (_, _) => { _timer.Stop(); App.Current.ExtensionSeen -= UpdateStatus; };
    }

    static Border Spacer(double h) => new() { Height = h };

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

    void OpenIn(ChromiumBrowser browser)
    {
        CopyPath();
        ExtensionSetup.RevealFolder();
        if (!ExtensionSetup.OpenExtensionsPage(browser))
            MessageBox.Show(this, $"Haul couldn't start {browser.Name}. Open it yourself and go to {browser.ExtensionsPage}", "Haul", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void CopyPath()
    {
        try { ExtensionSetup.Sync(); } catch (Exception) { }
        try { Clipboard.SetText(ExtensionSetup.Folder); } catch (Exception) { }
    }
}
