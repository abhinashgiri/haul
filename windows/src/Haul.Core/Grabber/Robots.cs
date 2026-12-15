using System.Globalization;

namespace Haul.Core.Grabber;

/// <summary>
/// A site's robots.txt (RFC 9309): the group for our user agent ("Haul", else "*"), Allow/Disallow with
/// <c>*</c> and <c>$</c>, longest match wins, Allow wins a tie. Also reads <c>Crawl-delay</c> (not in the RFC,
/// but widely used).
/// </summary>
public sealed class Robots
{
    readonly List<(string Pattern, bool Allow)> _rules;

    /// <summary>Seconds the site asks crawlers to wait between requests, if it says.</summary>
    public double? CrawlDelay { get; }

    /// <summary>Everything allowed (no robots.txt, or it couldn't be read).</summary>
    public static Robots AllowAll { get; } = new([], null);

    Robots(List<(string, bool)> rules, double? crawlDelay)
    {
        _rules = rules;
        CrawlDelay = crawlDelay;
    }

    public static Robots Parse(string text, string userAgent = "Haul")
    {
        string agent = userAgent.Split('/')[0].Trim().ToLowerInvariant();
        // Groups: one or more user-agent lines followed by rules.
        var groups = new List<Group>();
        Group? current = null;
        bool lastWasAgent = false;
        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine;
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            line = line.Trim();
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string key = line[..colon].Trim().ToLowerInvariant();
            string value = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "user-agent":
                    if (current is null || !lastWasAgent) groups.Add(current = new Group());
                    current.Agents.Add(value.ToLowerInvariant());
                    lastWasAgent = true;
                    break;
                case "allow" or "disallow":
                    lastWasAgent = false;
                    if (current is null || value.Length == 0) break;   // "Disallow:" (empty) allows everything
                    current.Rules.Add((value, key == "allow"));
                    break;
                case "crawl-delay":
                    lastWasAgent = false;
                    if (current is not null && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d >= 0)
                        current.Delay = d;
                    break;
                default:
                    lastWasAgent = false;   // sitemap: and others end a run of user-agent lines too
                    break;
            }
        }
        var mine = groups.Where(g => g.Agents.Any(a => a.Split('/')[0].Trim() == agent)).ToList();
        if (mine.Count == 0) mine = groups.Where(g => g.Agents.Contains("*")).ToList();
        var rules = mine.SelectMany(g => g.Rules).ToList();
        double? delay = mine.Select(g => g.Delay).FirstOrDefault(d => d is not null);
        return new Robots(rules, delay);
    }

    /// <summary>May a crawler fetch this address?</summary>
    sealed class Group
    {
        public List<string> Agents { get; } = [];
        public List<(string, bool)> Rules { get; } = [];
        public double? Delay { get; set; }
    }

    public bool IsAllowed(Uri url)
    {
        if (_rules.Count == 0) return true;
        string path = url.AbsolutePath + url.Query;
        if (path.Length == 0) path = "/";
        int bestLength = -1;
        bool allowed = true;
        foreach (var (pattern, allow) in _rules)
        {
            if (!Matches(pattern, path)) continue;
            int length = pattern.Length;
            if (length > bestLength || (length == bestLength && allow))
            {
                bestLength = length;
                allowed = allow;
            }
        }
        return allowed;
    }

    /// <summary>robots.txt pattern match: <c>*</c> = any characters, a final <c>$</c> = end of the path.</summary>
    internal static bool Matches(string pattern, string path)
    {
        bool anchored = pattern.EndsWith('$');
        if (anchored) pattern = pattern[..^1];
        // Compare percent-decoded forms of both, so "/a%20b" and "/a b" are the same.
        pattern = Unescape(pattern);
        path = Unescape(path);
        return Match(pattern, 0, path, 0, anchored);
    }

    static bool Match(string pattern, int pi, string path, int si, bool anchored)
    {
        while (pi < pattern.Length)
        {
            char c = pattern[pi];
            if (c == '*')
            {
                while (pi < pattern.Length && pattern[pi] == '*') pi++;
                if (pi == pattern.Length) return true;
                for (int k = si; k <= path.Length; k++)
                    if (Match(pattern, pi, path, k, anchored)) return true;
                return false;
            }
            if (si >= path.Length || path[si] != c) return false;
            pi++;
            si++;
        }
        return !anchored || si == path.Length;
    }

    static string Unescape(string s)
    {
        try { return Uri.UnescapeDataString(s); } catch (Exception) { return s; }
    }
}
