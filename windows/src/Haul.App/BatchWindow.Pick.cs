using System.Windows;
using Haul.Core.App;

namespace Haul.App;

public partial class BatchWindow
{
    /// <summary>
    /// IDM's "Download all links with IDM": shows the links of a web page (from the browser) with tick boxes and
    /// filters by type or text; the ticked links that pass the filter are added with the page as referrer.
    /// Links Haul can't download (mailto:, javascript:, …) and duplicates are left out. Returns the shown window.
    /// </summary>
    /// <param name="links">The page's links and their texts, in page order.</param>
    /// <param name="referrer">The page's address (sent as referrer with every download).</param>
    /// <param name="pageTitle">Shown in the title bar and messages.</param>
    public static BatchWindow PickLinks(Window? owner, IReadOnlyList<(string Url, string? Text)> links, string? referrer, string? pageTitle) =>
        PickLinks(owner, links, referrer, pageTitle, cookiesFor: null, userAgent: null);

    /// <summary>
    /// As above, for links from the browser: <paramref name="cookiesFor"/> gives each link its own cookies (the page's
    /// cookies only for links on the page's site — use <c>BridgeLinksRequest.CookiesFor</c>), and every link gets the
    /// browser's user agent. Cookies are never exported.
    /// </summary>
    public static BatchWindow PickLinks(Window? owner, IReadOnlyList<(string Url, string? Text)> links, string? referrer, string? pageTitle,
        Func<string, string?>? cookiesFor, string? userAgent)
    {
        var window = new BatchWindow(listTab: true) { Owner = owner };
        window.Prefill(links, referrer, pageTitle, cookiesFor, userAgent);
        window.Show();
        window.Activate();
        return window;
    }

    void Prefill(IReadOnlyList<(string Url, string? Text)> links, string? referrer, string? pageTitle, Func<string, string?>? cookiesFor, string? userAgent)
    {
        var (entries, texts, skipped) = PageLinks.Entries(links, referrer, cookiesFor, userAgent);
        string? page = LinkDetection.AsWebLink(referrer) is { } r ? r.AbsoluteUri : null;
        _linkTexts.Clear();
        foreach (var (k, v) in texts) _linkTexts[k] = v;
        string label = !string.IsNullOrWhiteSpace(pageTitle) ? pageTitle.Trim() : page is not null ? new Uri(page).Host : "the page";
        Title = $"Links on {label}";
        _fileName = label;
        _fileImport = new LinkImport(entries, skipped > 0 ? [$"{skipped} link(s) Haul can't download (mail, script or other links) were left out."] : []);
        ListBoxText.Text = FileSummary();
        UseSavedBox.IsChecked = false;
        Refresh();
    }
}
