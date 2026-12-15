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
    readonly ListView _list = new() { MinHeight = 180 };

    sealed record Row(string Site, string UserName);

    public LoginsWindow(NetworkSettingsStore? store = null)
    {
        _store = store ?? NetworkSettingsStore.Shared ?? NetworkSettingsStore.Initialize();
        Theme.Attach(this);
        Title = "Site logins";
        Width = 560;
        Height = 420;
        MinWidth = 420;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var grid = new GridView();
        grid.Columns.Add(new GridViewColumn { Header = "Site", Width = 300, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.Site)) });
        grid.Columns.Add(new GridViewColumn { Header = "User name", Width = 180, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Row.UserName)) });
        _list.View = grid;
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
        root.Children.Add(_list);
        Content = root;
        Refresh();
    }

    void Refresh(string? select = null)
    {
        var rows = _store.Current.Logins.OrderBy(l => l.Site, StringComparer.OrdinalIgnoreCase).Select(l => new Row(l.Site, l.UserName)).ToList();
        _list.ItemsSource = rows;
        if (select is not null) _list.SelectedItem = rows.FirstOrDefault(r => r.Site == select);
    }

    void Add()
    {
        var editor = new LoginEditor(null, null, hasPassword: false) { Owner = this };
        if (editor.ShowDialog() != true) return;
        Store(null, editor.Site, editor.UserName, editor.Password);
    }

    void Edit()
    {
        if (_list.SelectedItem is not Row row) return;
        bool hasPassword;
        try { hasPassword = _store.Secrets.Read(SecretTargets.Site(row.Site)) is not null; } catch (Exception) { hasPassword = false; }
        var editor = new LoginEditor(row.Site, row.UserName, hasPassword) { Owner = this };
        if (editor.ShowDialog() != true) return;
        Store(row.Site, editor.Site, editor.UserName, editor.Password);
    }

    /// <summary>Adds or replaces a login. <paramref name="password"/> null = keep the saved one.</summary>
    void Store(string? oldSite, string site, string user, string? password)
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
                list.Add(new SiteLogin { Site = site, UserName = user });
            });
            Refresh(site);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "The login could not be saved.\n\n" + e.Message, "Haul", MessageBoxButton.OK, MessageBoxImage.Warning);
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
        readonly bool _editing;
        bool _typed;

        public string Site { get; private set; } = "";
        public string UserName { get; private set; } = "";
        /// <summary>Null when editing and the password box was left alone.</summary>
        public string? Password { get; private set; }

        public LoginEditor(string? site, string? user, bool hasPassword)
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

            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(Field("Site (e.g. files.example.com or ftp.example.com:2121/private)", _site));
            panel.Children.Add(Field("User name", _user));
            panel.Children.Add(Field(_editing && hasPassword ? "Password (leave empty to keep the saved one)" : "Password", _password));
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
