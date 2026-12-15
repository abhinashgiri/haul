using System.Net;
using System.Text;

namespace Haul.Core.Grabber;

/// <summary>Where on a page a link was found.</summary>
public enum LinkSource
{
    /// <summary><c>&lt;a href&gt;</c>, <c>&lt;area href&gt;</c>: a page to visit or a file to download.</summary>
    Anchor,
    /// <summary><c>&lt;iframe src&gt;</c>, <c>&lt;frame src&gt;</c>, <c>&lt;meta http-equiv=refresh&gt;</c>: another page.</summary>
    Frame,
    /// <summary>Shown on the page: <c>&lt;img&gt;</c>, <c>&lt;video&gt;</c>, <c>&lt;audio&gt;</c>, <c>&lt;source&gt;</c>, <c>&lt;embed&gt;</c>, <c>&lt;object&gt;</c>, icons.</summary>
    Embedded,
    /// <summary><c>&lt;link rel=stylesheet&gt;</c> (not crawled; only kept when its type is wanted).</summary>
    Stylesheet,
}

/// <summary>A link as written on the page (entities decoded, not yet resolved).</summary>
public readonly record struct RawLink(string Url, LinkSource Source, string? Text = null);

/// <summary>The links of one page.</summary>
public sealed record PageLinks(string? BaseHref, IReadOnlyList<RawLink> Links);

/// <summary>
/// Reads links out of HTML without a full parser: a small tolerant tag scanner (quoted, single-quoted and unquoted
/// attributes, comments, CDATA, script/style bodies skipped, broken markup survives). Good enough for links;
/// it does not run JavaScript, so links a page builds with scripts are not seen.
/// </summary>
public static class HtmlLinks
{
    public static PageLinks Parse(string html)
    {
        var links = new List<RawLink>();
        string? baseHref = null;
        int i = 0, n = html.Length;
        while (i < n)
        {
            int lt = html.IndexOf('<', i);
            if (lt < 0 || lt + 1 >= n) break;
            if (string.CompareOrdinal(html, lt, "<!--", 0, 4) == 0)
            {
                int end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                i = end < 0 ? n : end + 3;
                continue;
            }
            char next = html[lt + 1];
            if (next is '!' or '?' or '/')
            {
                int end = html.IndexOf('>', lt + 1);
                i = end < 0 ? n : end + 1;
                continue;
            }
            if (!char.IsAsciiLetter(next)) { i = lt + 1; continue; }

            int p = lt + 1;
            int nameStart = p;
            while (p < n && (char.IsAsciiLetterOrDigit(html[p]) || html[p] is '-' or ':' or '_')) p++;
            string tag = html[nameStart..p].ToLowerInvariant();
            var attrs = ReadAttributes(html, ref p);
            i = p;

            switch (tag)
            {
                case "script" or "style" or "textarea" or "title":
                    // Raw text: skip to the closing tag, so "<a href" inside a script string isn't taken as a link.
                    int close = html.IndexOf("</" + tag, i, StringComparison.OrdinalIgnoreCase);
                    i = close < 0 ? n : close;
                    break;
                case "base":
                    if (baseHref is null && Get(attrs, "href") is { } b) baseHref = b;
                    break;
                case "a" or "area":
                    if (Get(attrs, "href") is { } href)
                    {
                        string? text = tag == "a" ? AnchorText(html, i) : Get(attrs, "alt");
                        Add(links, href, LinkSource.Anchor, text);
                    }
                    break;
                case "iframe" or "frame":
                    if (Get(attrs, "src") is { } fs) Add(links, fs, LinkSource.Frame);
                    break;
                case "img":
                    if (Get(attrs, "src") is { } src) Add(links, src, LinkSource.Embedded, Get(attrs, "alt"));
                    foreach (var lazy in new[] { "data-src", "data-original", "data-lazy-src" })
                        if (Get(attrs, lazy) is { } ls) Add(links, ls, LinkSource.Embedded, Get(attrs, "alt"));
                    if (Get(attrs, "srcset") is { } set) foreach (var u in SrcSet(set)) Add(links, u, LinkSource.Embedded);
                    if (Get(attrs, "data-srcset") is { } dset) foreach (var u in SrcSet(dset)) Add(links, u, LinkSource.Embedded);
                    break;
                case "source":
                    if (Get(attrs, "src") is { } ss) Add(links, ss, LinkSource.Embedded);
                    if (Get(attrs, "srcset") is { } sset) foreach (var u in SrcSet(sset)) Add(links, u, LinkSource.Embedded);
                    break;
                case "video":
                    if (Get(attrs, "src") is { } vs) Add(links, vs, LinkSource.Embedded);
                    if (Get(attrs, "poster") is { } poster) Add(links, poster, LinkSource.Embedded);
                    break;
                case "audio" or "track" or "embed" or "input":
                    if (tag == "input" && !string.Equals(Get(attrs, "type"), "image", StringComparison.OrdinalIgnoreCase)) break;
                    if (Get(attrs, "src") is { } media) Add(links, media, LinkSource.Embedded);
                    break;
                case "object":
                    if (Get(attrs, "data") is { } data) Add(links, data, LinkSource.Embedded);
                    break;
                case "link":
                    if (Get(attrs, "href") is { } lh)
                    {
                        string rel = (Get(attrs, "rel") ?? "").ToLowerInvariant();
                        if (rel.Contains("stylesheet")) Add(links, lh, LinkSource.Stylesheet);
                        else if (rel.Contains("icon") || rel.Contains("image_src") || rel.Contains("enclosure")) Add(links, lh, LinkSource.Embedded);
                        else if (rel.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(r => r is "next" or "prev" or "alternate"))
                            Add(links, lh, LinkSource.Anchor);
                    }
                    break;
                case "meta":
                    if (string.Equals(Get(attrs, "http-equiv"), "refresh", StringComparison.OrdinalIgnoreCase) &&
                        RefreshUrl(Get(attrs, "content")) is { } refresh)
                        Add(links, refresh, LinkSource.Frame);
                    break;
            }
        }
        return new PageLinks(baseHref, links);
    }

    static void Add(List<RawLink> links, string url, LinkSource source, string? text = null)
    {
        url = url.Trim();
        if (url.Length > 0) links.Add(new RawLink(url, source, string.IsNullOrWhiteSpace(text) ? null : text));
    }

    /// <summary>Reads attributes up to the end of the tag; leaves <paramref name="p"/> after the '&gt;'.</summary>
    static Dictionary<string, string> ReadAttributes(string html, ref int p)
    {
        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int n = html.Length;
        while (p < n)
        {
            while (p < n && (char.IsWhiteSpace(html[p]) || html[p] == '/')) p++;
            if (p >= n) break;
            if (html[p] == '>') { p++; break; }
            if (html[p] == '<') break;   // broken tag: let the next tag start here
            int nameStart = p;
            while (p < n && !char.IsWhiteSpace(html[p]) && html[p] is not '=' and not '>' and not '/' and not '<') p++;
            if (p == nameStart) { p++; continue; }   // stray quote or similar
            string name = html[nameStart..p];
            while (p < n && char.IsWhiteSpace(html[p])) p++;
            string value = "";
            if (p < n && html[p] == '=')
            {
                p++;
                while (p < n && char.IsWhiteSpace(html[p])) p++;
                if (p < n && html[p] is '"' or '\'')
                {
                    char q = html[p++];
                    int end = html.IndexOf(q, p);
                    if (end < 0) end = n;
                    value = html[p..end];
                    p = Math.Min(n, end + 1);
                }
                else
                {
                    int start = p;
                    while (p < n && !char.IsWhiteSpace(html[p]) && html[p] != '>') p++;
                    value = html[start..p];
                }
            }
            attrs.TryAdd(name, WebUtility.HtmlDecode(value));
        }
        return attrs;
    }

    static string? Get(Dictionary<string, string> attrs, string name) =>
        attrs.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    /// <summary>The visible text of an &lt;a&gt; (tags removed, spaces squeezed), up to 200 characters.</summary>
    static string? AnchorText(string html, int from)
    {
        int end = html.IndexOf("</a", from, StringComparison.OrdinalIgnoreCase);
        if (end < 0 || end - from > 4000) return null;
        var sb = new StringBuilder();
        bool inTag = false;
        for (int k = from; k < end; k++)
        {
            char c = html[k];
            if (c == '<') inTag = true;
            else if (c == '>') inTag = false;
            else if (!inTag) sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
        }
        string text = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(sb.ToString(), " {2,}", " ")).Trim();
        return text.Length == 0 ? null : text.Length > 200 ? text[..200] : text;
    }

    /// <summary>"a.jpg 1x, b.jpg 2x" → a.jpg, b.jpg (handles commas inside URLs the way browsers do).</summary>
    public static IEnumerable<string> SrcSet(string value)
    {
        int i = 0, n = value.Length;
        while (i < n)
        {
            while (i < n && (char.IsWhiteSpace(value[i]) || value[i] == ',')) i++;
            if (i >= n) yield break;
            int start = i;
            while (i < n && !char.IsWhiteSpace(value[i])) i++;
            string url = value[start..i];
            bool endsCandidate = url.EndsWith(',');
            url = url.TrimEnd(',');
            if (url.Length > 0) yield return url;
            if (endsCandidate) continue;
            // Skip the descriptor ("2x", "640w") up to the next comma outside parentheses.
            int depth = 0;
            while (i < n)
            {
                char c = value[i];
                if (c == '(') depth++;
                else if (c == ')') depth = Math.Max(0, depth - 1);
                else if (c == ',' && depth == 0) { i++; break; }
                i++;
            }
        }
    }

    /// <summary>"5; url=next.html" → next.html.</summary>
    static string? RefreshUrl(string? content)
    {
        if (content is null) return null;
        int idx = content.IndexOf("url", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        string rest = content[(idx + 3)..].TrimStart();
        if (!rest.StartsWith('=')) return null;
        rest = rest[1..].Trim().Trim('"', '\'').Trim();
        return rest.Length > 0 ? rest : null;
    }

    /// <summary>
    /// Turns a link from a page into an absolute http(s) or ftp(s) address without its #fragment, or null for links that
    /// can't be downloaded (mailto:, javascript:, data:, tel:, "#top" alone, other schemes, broken addresses).
    /// ftp(s) links are always files to the grabber, never pages to read.
    /// </summary>
    public static Uri? Resolve(Uri page, string? baseHref, string raw)
    {
        string link = raw.Trim().Replace("\t", "").Replace("\n", "").Replace("\r", "");
        if (link.Length == 0 || link.StartsWith('#')) return null;
        int colon = link.IndexOf(':');
        int slash = link.IndexOfAny(['/', '?', '#']);
        if (colon > 0 && (slash < 0 || colon < slash))
        {
            string scheme = link[..colon].ToLowerInvariant();
            if (scheme is not ("http" or "https" or "ftp" or "ftps")) return null;   // mailto, javascript, data, tel, …
        }
        Uri basis = page;
        if (baseHref is not null && Uri.TryCreate(page, baseHref.Trim(), out var b) && (b.Scheme == Uri.UriSchemeHttp || b.Scheme == Uri.UriSchemeHttps))
            basis = b;
        if (!Uri.TryCreate(basis, link, out var url)) return null;
        if (url.Scheme is not ("http" or "https" or "ftp" or "ftps") || string.IsNullOrEmpty(url.Host)) return null;
        return WithoutFragment(url);
    }

    public static Uri WithoutFragment(Uri url) =>
        url.Fragment.Length == 0 ? url : new Uri(url.GetLeftPart(UriPartial.Query));
}
