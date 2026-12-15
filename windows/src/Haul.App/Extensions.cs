using System.Windows;
using System.Windows.Controls;
using Haul.Core;
using Haul.Core.App;

namespace Haul.App;

/// <summary>
/// What a Settings tab built elsewhere gets: the settings being edited (a copy; saved together when the user clicks
/// Save), the window, and hooks to check input before saving and to act after saving.
/// </summary>
public sealed class SettingsContext(AppSettings editing, Window owner, List<Func<string?>> validators, List<Action> saved)
{
    /// <summary>The copy of the settings the Settings window edits; written when the user clicks Save.</summary>
    public AppSettings Editing { get; } = editing;
    public Window Owner { get; } = owner;
    /// <summary>Runs on Save before anything is written; return a message to stop the save and show it.</summary>
    public void AddValidator(Func<string?> validate) => validators.Add(validate);
    /// <summary>Runs after the settings were saved (for things kept outside settings.json, e.g. Credential Manager).</summary>
    public void OnSaved(Action action) => saved.Add(action);
}

/// <summary>
/// The one place where features built in their own files plug into the main window and Settings
/// (Tasks menu, Settings tabs). Each method is a single call into that feature.
/// </summary>
public static class Extensions
{
    // MARK: Tasks menu (main window)

    /// <summary>Tasks › Add batch download… (file001…file100 patterns, a list of links).</summary>
    public static void OpenBatch(Window owner) => new BatchWindow { Owner = owner }.Show();

    /// <summary>Tasks › Import list… (a text file of links, or an exported Haul list).</summary>
    public static void ImportList(Window owner) => BatchWindow.ImportList(owner);

    /// <summary>
    /// Tasks › Export list…: the selected downloads; with none selected, the chosen queue's downloads when a queue
    /// is open in the sidebar, else every download.
    /// </summary>
    public static void ExportList(Window owner) =>
        BatchWindow.ExportList(owner, owner is MainWindow main ? main.ExportCandidates() : App.Current.Store.Items);

    /// <summary>Tasks › Site grabber… (all files of chosen types from a site, with depth and filters).</summary>
    public static void OpenGrabber(Window owner) => new GrabberWindow { Owner = owner }.Show();

    /// <summary>Tasks › Grabber projects › a saved project.</summary>
    public static void OpenGrabberProject(Window owner, string projectId) => new GrabberWindow(projectId: projectId) { Owner = owner }.Show();

    /// <summary>The browser extension sent the links of a page: pick which to download (UI thread).</summary>
    public static void PickPageLinks(Window? owner, BridgeLinksRequest request)
    {
        var links = request.Links.Select(l => (l.Url, l.Text)).ToList();
        var window = BatchWindow.PickLinks(owner, links, request.Referrer ?? request.PageUrl, request.PageTitle, request.CookiesFor, request.UserAgent);
        window.Topmost = true;
        window.Activate();
        window.Topmost = false;
    }

    /// <summary>Add dialog › "Preview contents…" for .zip links (agent A's ZipPreview; placeholder until wired).</summary>
    public static void PreviewZip(Window owner, Uri url, IReadOnlyDictionary<string, string> headers, System.Net.NetworkCredential? credential = null, string? fileName = null)
    {
        url = LinkCredentials.Strip(url, out var fromLink);   // a password typed into the link goes as a credential
        new ZipPreviewWindow(url, headers, credential ?? fromLink, fileName) { Owner = owner }.Show();
    }

    /// <summary>Context menu "Preview contents…" for a .zip in the list (with its cookies, referrer and saved login).</summary>
    public static void PreviewZip(Window owner, DownloadItem item)
    {
        if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var url)) return;
        PreviewZip(owner, url, new Dictionary<string, string>(item.RequestHeaders()), App.Current.Store.CredentialFor(item.Id), item.FileName);
    }

    // MARK: Settings tabs

    /// <summary>Settings › Network: proxy (system / none / HTTP / SOCKS), FTP options.</summary>
    public static UIElement NetworkTab(SettingsContext context)
    {
        var network = new NetworkPage();
        context.AddValidator(network.Validate);
        context.OnSaved(network.Save);
        return network;
    }

    /// <summary>Settings › Site logins: the content of the tab.</summary>
    public static UIElement LoginsTab(SettingsContext context)
    {
        var page = new StackPanel();
        page.Children.Add(Shell.Text("Site logins", 14, bold: true));
        page.Children.Add(Shell.Text("A user name and password per site (HTTP or FTP), kept in Windows Credential Manager. Haul sends a login only to its own site.", 12, subtle: true));
        var open = Shell.Button("Manage site logins…", () => OpenLogins(context.Owner));
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Margin = new Thickness(0, 10, 0, 0);
        page.Children.Add(open);
        return page;
    }

    /// <summary>The site logins window (also from Settings › Site logins).</summary>
    public static void OpenLogins(Window owner) => new LoginsWindow { Owner = owner }.ShowDialog();
}
