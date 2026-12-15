using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Haul.Core.App;

/// <summary>A newer Haul for Windows on GitHub.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string PageUrl, string? Name);

/// <summary>
/// Looks for a newer Haul (never downloads or installs anything): GitHub's latest release of
/// <see cref="Repository"/>; tags "windows-v1.2.3" or "v1.2.3". No releases, no network or an odd answer → null.
/// </summary>
public sealed class UpdateChecker(HttpMessageHandler? handler = null)
{
    public const string Repository = "abhinashgiri/haul";
    public static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");
    /// <summary>How often the automatic check runs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(7);

    /// <summary>The newer release, or null when this one is current or nothing could be found out.</summary>
    public async Task<UpdateInfo?> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        if (ParseVersion(currentVersion) is not { } current) return null;
        try
        {
            using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            client.Timeout = TimeSpan.FromSeconds(20);
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease);
            request.Headers.UserAgent.ParseAdd("Haul");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;   // 404: no releases yet (or private)
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
            if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
            string? tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (tag is null || ParseTag(tag) is not { } latest || latest <= current) return null;
            string page = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String && h.GetString() is { } url
                && IsReleasePage(url) ? url : ReleasesPage;
            string? name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            return new UpdateInfo(latest, tag, page, name);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Haul's releases on GitHub (shown when the answer's own link isn't one of Haul's release pages).</summary>
    public static string ReleasesPage => $"https://github.com/{Repository}/releases";

    /// <summary>Only a page under https://github.com/abhinashgiri/haul/releases/ is opened (no other site, repo, port or login).</summary>
    public static bool IsReleasePage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && u.UserInfo.Length == 0
        && string.Equals(u.Host, "github.com", StringComparison.OrdinalIgnoreCase)
        && u.AbsolutePath.StartsWith($"/{Repository}/releases/", StringComparison.OrdinalIgnoreCase)
        && !u.AbsolutePath.Contains("/../", StringComparison.Ordinal);

    /// <summary>Whether the weekly check is due.</summary>
    public static bool IsDue(DateTimeOffset? lastCheck, DateTimeOffset now) => lastCheck is not { } last || now - last >= Interval || last > now;

    /// <summary>"windows-v1.2.3", "v1.2", "1.2.3" → the version; "mac-v1.0", "v1.2.3-beta" (a pre-release) or junk → null.</summary>
    public static Version? ParseTag(string tag)
    {
        tag = tag.Trim();
        if (tag.StartsWith("windows-", StringComparison.OrdinalIgnoreCase)) tag = tag[8..];
        if (tag.StartsWith('v') || tag.StartsWith('V')) tag = tag[1..];
        if (tag.Contains('-') || tag.Contains('+')) return null;
        return ParseVersion(tag);
    }

    static Version? ParseVersion(string text)
    {
        int plus = text.IndexOfAny(['+', '-']);
        if (plus >= 0) text = text[..plus];
        if (!Version.TryParse(text, out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }
}
