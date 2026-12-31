using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Haul.Core.App;
using Haul.Core.Net;

namespace Haul.App;

/// <summary>
/// Settings › Network: proxy (Windows settings / none / manual HTTP, SOCKS5, SOCKS4 with optional login and
/// exceptions) and a button to the site logins. Edits a copy; <see cref="Validate"/> then <see cref="Save"/> apply it.
/// Passwords go to Windows Credential Manager, never into settings files.
/// </summary>
public sealed class NetworkPage : StackPanel
{
    readonly NetworkSettingsStore _store;
    readonly NetworkSettings _s;
    readonly RadioButton _system, _none, _manual;
    readonly ComboBox _kind = new() { MinWidth = 120, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBox _host = new() { MinWidth = 220, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBox _port = new() { Width = 70, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    readonly TextBox _user = new() { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
    readonly PasswordBox _password = new() { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBox _bypass = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 54, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly StackPanel _manualPanel = new() { Margin = new Thickness(24, 4, 0, 0) };
    readonly TextBox _userAgent = new() { MinWidth = 300 };
    readonly CheckBox _ignoreDate = new() { Content = "Ignore the file's date when resuming", Margin = new Thickness(0, 4, 0, 4) };
    bool _passwordTyped;

    public NetworkPage(NetworkSettingsStore? store = null)
    {
        _store = store ?? NetworkSettingsStore.Shared ?? NetworkSettingsStore.Initialize();
        _s = _store.Current;

        Children.Add(Heading("Proxy"));
        _system = Radio("Use Windows' proxy settings (recommended)", _s.Mode == ProxyMode.System);
        _none = Radio("Don't use a proxy", _s.Mode == ProxyMode.None);
        _manual = Radio("Use this proxy:", _s.Mode == ProxyMode.Manual);
        Children.Add(_system);
        Children.Add(_none);
        Children.Add(_manual);

        foreach (var (label, kind) in new[] { ("HTTP", ProxyKind.Http), ("SOCKS5", ProxyKind.Socks5), ("SOCKS4", ProxyKind.Socks4) })
            _kind.Items.Add(new ComboBoxItem { Content = label, Tag = kind });
        _kind.SelectedItem = _kind.Items.OfType<ComboBoxItem>().First(i => (ProxyKind)i.Tag == _s.Kind);
        _manualPanel.Children.Add(Row("Type", _kind));

        _host.Text = _s.ProxyHost;
        _port.Text = _s.ProxyPort.ToString(CultureInfo.InvariantCulture);
        System.Windows.Automation.AutomationProperties.SetName(_port, "Port");
        System.Windows.Automation.AutomationProperties.SetName(_host, "Address");
        var address = new DockPanel();
        DockPanel.SetDock(_port, Dock.Right);
        address.Children.Add(_port);
        address.Children.Add(_host);
        _manualPanel.Children.Add(Row("Address and port", address));

        _user.Text = _s.ProxyUserName;
        _manualPanel.Children.Add(Row("User name (if needed)", _user));
        bool hasSaved = _s.ProxyUserName.Length > 0 && SafeRead(SecretTargets.Proxy) is { Secret.Length: > 0 };
        _password.ToolTip = hasSaved ? "A password is saved. Type a new one to replace it." : null;
        _password.PasswordChanged += (_, _) => _passwordTyped = true;
        _manualPanel.Children.Add(Row(hasSaved ? "Password (saved)" : "Password", _password));

        _bypass.Text = string.Join("; ", _s.Bypass);
        _manualPanel.Children.Add(Row("Don't use the proxy for", _bypass));
        _manualPanel.Children.Add(Note("Separate with ; or new lines. \"example.com\" also covers its subdomains; * works as a wildcard; " +
                                       "<local> means names without a dot and this computer."));
        Children.Add(_manualPanel);
        Children.Add(Note("Videos use the same proxy. FTP downloads use a proxy only when it is set here (not Windows' settings)."));

        foreach (var r in new[] { _system, _none, _manual })
        {
            r.Checked += (_, _) => UpdateEnabled();
        }
        UpdateEnabled();

        Children.Add(Heading("Requests"));
        _userAgent.Text = _s.UserAgent;
        Children.Add(Row("User agent", _userAgent));
        Children.Add(Note("Leave empty for Haul's own. Sent when a download has none from the browser; videos use it too. " +
                          "Some sites only serve browsers: copy your browser's user agent here."));
        _ignoreDate.IsChecked = _s.IgnoreModifiedTimeOnResume;
        Children.Add(_ignoreDate);
        Children.Add(Note("For servers that change a file's date although the file stays the same, so a paused download would " +
                          "start over. Haul then checks only the size (and the server's file tag, if it sends a strong one)."));

        Children.Add(Heading("Site logins"));
        Children.Add(Note("User names and passwords for sites and FTP servers that ask for a login. Haul sends them only to the " +
                          "site they belong to. Passwords are kept in Windows Credential Manager."));
        var logins = Shell.Button("Site logins…", () => new LoginsWindow(_store) { Owner = Window.GetWindow(this) }.ShowDialog());
        logins.HorizontalAlignment = HorizontalAlignment.Left;
        logins.Margin = new Thickness(0, 8, 0, 0);
        Children.Add(logins);
    }

    void UpdateEnabled() => _manualPanel.IsEnabled = _manual.IsChecked == true;

    StoredSecret? SafeRead(string target)
    {
        try { return _store.Secrets.Read(target); } catch (Exception) { return null; }
    }

    /// <summary>Takes the page's values; a message for the user when they can't work, else null.</summary>
    public string? Validate()
    {
        _s.Mode = _manual.IsChecked == true ? ProxyMode.Manual : _none.IsChecked == true ? ProxyMode.None : ProxyMode.System;
        _s.Kind = _kind.SelectedItem is ComboBoxItem { Tag: ProxyKind k } ? k : ProxyKind.Http;
        _s.ProxyHost = _host.Text.Trim();
        _s.ProxyUserName = _user.Text.Trim();
        _s.Bypass = _bypass.Text.Split([';', ',', '\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _s.UserAgent = _userAgent.Text.Trim();
        _s.IgnoreModifiedTimeOnResume = _ignoreDate.IsChecked == true;
        if (_s.ValidateUserAgent() is { } uaProblem) return uaProblem;
        if (!int.TryParse(_port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
        {
            if (_s.Mode == ProxyMode.Manual) return "The proxy port must be a number from 1 to 65535.";
        }
        else
        {
            _s.ProxyPort = port;
        }
        return _s.Validate();
    }

    /// <summary>Saves the proxy settings (keeping site logins as the logins window left them) and applies them at once.</summary>
    public void Save()
    {
        try
        {
            if (_s.ProxyUserName.Length == 0) _store.Secrets.Delete(SecretTargets.Proxy);
            else if (_passwordTyped) _store.Secrets.Write(SecretTargets.Proxy, _s.ProxyUserName, _password.Password);
        }
        catch (Exception e)
        {
            MessageBox.Show(Window.GetWindow(this)!, "The proxy password could not be saved.\n\n" + e.Message, "Haul",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        var current = _store.Current;
        current.Mode = _s.Mode;
        current.Kind = _s.Kind;
        current.ProxyHost = _s.ProxyHost;
        current.ProxyPort = _s.ProxyPort;
        current.ProxyUserName = _s.ProxyUserName;
        current.Bypass = _s.Bypass;
        current.UserAgent = _s.UserAgent;
        current.IgnoreModifiedTimeOnResume = _s.IgnoreModifiedTimeOnResume;
        _store.Replace(current);
    }

    // MARK: Building blocks (same look as SettingsWindow)

    RadioButton Radio(string label, bool value) => new() { Content = label, IsChecked = value, GroupName = "haul-proxy-mode", Margin = new Thickness(0, 4, 0, 4) };

    static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 14, 0, 6) };

    static TextBlock Note(string text)
    {
        var t = Shell.Text(text, 12, subtle: true);
        t.Margin = new Thickness(0, 2, 0, 4);
        return t;
    }

    static Grid Row(string label, UIElement control)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(188) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) });
        Grid.SetColumn((FrameworkElement)control, 1);
        g.Children.Add(control);
        Shell.NameAfterLabel(control, label);
        return g;
    }
}
