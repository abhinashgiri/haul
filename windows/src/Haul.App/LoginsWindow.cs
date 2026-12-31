using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Haul.Core.App;
using Haul.Core.Net;

namespace Haul.App;

/// <summary>
/// Site logins (IDM's "Site logins"): a list of sites with user names; add, edit, remove. Each change is saved at
/// once: the list in network.json, the password in Windows Credential Manager (target "Haul:&lt;site&gt;").
/// </summary>
public sealed class LoginsWindow : Window
{
    readonly NetworkSettingsStore _store;
    readonly ListView _list = new() { MinHeight = 110 };

    sealed record Row(string Site, string UserName, string Connections)
    {
        public override string ToString() => $"{Site}, {UserName}";   // for screen readers
    }

    readonly TextBox _windowsSites = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 48, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    public LoginsWindow(NetworkSettingsStore? store = null)
    {
        _store = store ?? NetworkSettingsStore.Shared ?? NetworkSettingsStore.Initialize();
        Theme.Attach(this);
        Title = "Site logins";
        Width = 620;
        Height = 560;
        MinWidth = 420;
        MinHeight = 470;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var grid = new GridView();
        grid.Columns.Add(new GridViewColumn { Header = "Site", Width = 260, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.Site)) });
        grid.Columns.Add(new GridViewColumn { Header = "User name", Width = 150, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.UserName)) });
        grid.Columns.Add(new GridViewColumn { Header = "Sent over", Width = 130, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.Connections)) });
        _list.View = grid;
        Shell.FillWithFirstColumn(_list, grid, 120);
        System.Windows.Automation.AutomationProperties.SetAutomationId(_list, "LoginsList");
        System.Windows.Automation.AutomationProperties.SetName(_list, "Site logins");
        _list.MouseDoubleClick += (_, _) => Edit();
        _list.KeyDown += (_, e) => { if (e.Key == Key.Delete) Remove(); };

        var root = new DockPanel { Margin = new Thickness(16) };
        var intro = Shell.Text("Haul uses these when a site or FTP server asks for a login. A login for \"example.com\" is " +
                               "used only there (any page; add a path like example.com/members to narrow it).", 12, subtle: true);
        intro.Margin = new Thickness(0, 0, 0, 10);
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);

        var buttons = Shell.ButtonRow(
            Shell.Button("Add…", Add),
            Shell.Button("Edit…", Edit),
            Shell.Button("Remove", Remove),
            Shell.Button("Close", Close, isCancel: true));
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        // Windows (integrated) login: opt-in per site, saved when the window closes.
        var windows = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        windows.Children.Add(Shell.Text("Use my Windows login for these sites", 13, bold: true));
        var windowsNote = Shell.Text("For company intranet servers that sign you in automatically in Edge (NTLM / Kerberos). " +
                                     "One per line or separated by ;. \"intranet.corp\" also covers its subdomains; *.corp and <local> work too. " +
                                     "Other sites never get it.", 12, subtle: true);
        windowsNote.Margin = new Thickness(0, 2, 0, 4);
        windows.Children.Add(windowsNote);
        _windowsSites.Text = string.Join(Environment.NewLine, _store.Current.IntegratedLoginSites);
        windows.Children.Add(_windowsSites);
        DockPanel.SetDock(windows, Dock.Bottom);
        root.Children.Add(windows);
        Closing += (_, _) => SaveWindowsSites();
        root.Children.Add(_list);
        Content = root;
        Refresh();
    }

    void Refresh(string? select = null)
    {
        var rows = _store.Current.Logins.OrderBy(l => l.Site, StringComparer.OrdinalIgnoreCase)
            .Select(l => new Row(l.Site, l.UserName, l.AllowUnencrypted ? "any connection" : "encrypted only")).ToList();
        _list.ItemsSource = rows;
        if (select is not null) _list.SelectedItem = rows.FirstOrDefault(r => r.Site == select);
    }

    void Add()
    {
        var editor = new LoginEditor(null, null, hasPassword: false, allowUnencrypted: false) { Owner = this };
        if (editor.ShowDialog() != true) return;
        Store(null, editor.Site, editor.UserName, editor.Password, editor.AllowUnencrypted);
    }

    void Edit()
    {
        if (_list.SelectedItem is not Row row) return;
        bool hasPassword;
        try { hasPassword = _store.Secrets.Read(SecretTargets.Site(row.Site)) is not null; } catch (Exception) { hasPassword = false; }
        bool allow = _store.Current.Logins.FirstOrDefault(l => l.Site == row.Site)?.AllowUnencrypted ?? false;
        var editor = new LoginEditor(row.Site, row.UserName, hasPassword, allow) { Owner = this };
        if (editor.ShowDialog() != true) return;
        Store(row.Site, editor.Site, editor.UserName, editor.Password, editor.AllowUnencrypted);
    }

    /// <summary>Adds or replaces a login. <paramref name="password"/> null = keep the saved one.</summary>
    void Store(string? oldSite, string site, string user, string? password, bool allowUnencrypted)
    {
        try
        {
            string target = SecretTargets.Site(site);
            string? keep = null;
            if (password is null && oldSite is not null) keep = _store.Secrets.Read(SecretTargets.Site(oldSite))?.Secret;
            _store.Secrets.Write(target, user, password ?? keep ?? "");
            if (oldSite is not null && !string.Equals(SecretTargets.Site(oldSite), target, StringComparison.OrdinalIgnoreCase))
                _store.Secrets.Delete(SecretTargets.Site(oldSite));
            _store.UpdateLogins(list =>
            {
                list.RemoveAll(l => SiteLogin.NormalizeSite(l.Site) == site || (oldSite is not null && l.Site == oldSite));
                list.Add(new SiteLogin { Site = site, UserName = user, AllowUnencrypted = allowUnencrypted });
            });
            Refresh(site);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "The login could not be saved.\n\n" + e.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void SaveWindowsSites()
    {
        var sites = _windowsSites.Text.Split([';', ',', '\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (sites.SequenceEqual(_store.Current.IntegratedLoginSites)) return;
        try { _store.Update(s => s.IntegratedLoginSites = sites); }
        catch (Exception e)
        {
            MessageBox.Show(this, "The list could not be saved.\n\n" + e.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void Remove()
    {
        if (_list.SelectedItem is not Row row) return;
        if (MessageBox.Show(this, $"Remove the login for {row.Site}?", "Haul", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            _store.Secrets.Delete(SecretTargets.Site(row.Site));
            _store.UpdateLogins(list => list.RemoveAll(l => l.Site == row.Site));
            Refresh();
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "The login could not be removed.\n\n" + e.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>The add/edit box: site, user name, password (left empty when editing = keep the saved one).</summary>
    sealed class LoginEditor : Window
    {
        readonly TextBox _site = new() { MinWidth = 260 };
        readonly TextBox _user = new() { MinWidth = 260 };
        readonly PasswordBox _password = new() { MinWidth = 260 };
        readonly CheckBox _unencrypted = new()
        {
            Content = "Also send it over unencrypted http:// and ftp:// (others on the network could read it)",
            Margin = new Thickness(0, 0, 0, 6),
        };
        readonly bool _editing;
        bool _typed;

        public string Site { get; private set; } = "";
        public string UserName { get; private set; } = "";
        /// <summary>Null when editing and the password box was left alone.</summary>
        public string? Password { get; private set; }
        public bool AllowUnencrypted { get; private set; }

        public LoginEditor(string? site, string? user, bool hasPassword, bool allowUnencrypted)
        {
            Theme.Attach(this);
            _editing = site is not null;
            Title = _editing ? "Edit login" : "Add login";
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            _site.Text = site ?? "";
            _user.Text = user ?? "";
            _password.PasswordChanged += (_, _) => _typed = true;
            System.Windows.Automation.AutomationProperties.SetAutomationId(_site, "LoginSite");
            System.Windows.Automation.AutomationProperties.SetName(_site, "Site");
            System.Windows.Automation.AutomationProperties.SetAutomationId(_user, "LoginUserName");
            System.Windows.Automation.AutomationProperties.SetName(_user, "User name");
            System.Windows.Automation.AutomationProperties.SetAutomationId(_password, "LoginPassword");
            System.Windows.Automation.AutomationProperties.SetName(_password, "Password");

            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(Field("Site (e.g. files.example.com or ftp.example.com:2121/private)", _site));
            panel.Children.Add(Field("User name", _user));
            panel.Children.Add(Field(_editing && hasPassword ? "Password (leave empty to keep the saved one)" : "Password", _password));
            _unencrypted.IsChecked = allowUnencrypted;
            panel.Children.Add(_unencrypted);
            panel.Children.Add(Shell.ButtonRow(Shell.Button("Save", Ok, isDefault: true), Shell.Button("Cancel", Close, isCancel: true)));
            Content = panel;
            Loaded += (_, _) => (_editing ? (Control)_user : _site).Focus();
        }

        static StackPanel Field(string label, Control box)
        {
            var p = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            p.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4) });
            p.Children.Add(box);
            return p;
        }

        void Ok()
        {
            string site = SiteLogin.NormalizeSite(_site.Text);
            var (host, _, _) = ParseOrEmpty(site);
            if (host.Length == 0 || host.Any(char.IsWhiteSpace))
            {
                MessageBox.Show(this, "Enter the site's address, for example files.example.com.", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_user.Text.Trim().Length == 0)
            {
                MessageBox.Show(this, "Enter the user name for this site.", "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Site = site;
            UserName = _user.Text.Trim();
            Password = _editing && !_typed ? null : _password.Password;
            AllowUnencrypted = _unencrypted.IsChecked == true;
            DialogResult = true;
        }

        static (string Host, int? Port, string Path) ParseOrEmpty(string site)
        {
            int slash = site.IndexOf('/');
            string authority = slash >= 0 ? site[..slash] : site;
            int colon = authority.LastIndexOf(':');
            string host = colon > 0 && authority.IndexOf(':') == colon ? authority[..colon] : authority;
            return (host.Trim('[', ']'), null, slash >= 0 ? site[slash..] : "");
        }
    }
}
