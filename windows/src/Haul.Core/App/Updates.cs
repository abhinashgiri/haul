using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Haul.Core.App;

/// <summary>A newer Haul for Windows on GitHub.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string PageUrl, string? Name);

/// <summary>
/// Looks for a newer Haul for Windows (never downloads or installs anything) in the releases of <see cref="Repository"/>.
/// Haul for Mac is released there too, with tags "v1.2.3" and its own version numbers, so only "windows-v1.2.3" counts,
/// and GitHub's single "latest" release (which may be a Mac one) is never asked for: until 0.1.2 Haul did, and offered
/// the Mac's 0.2.0. No releases, no network or an odd answer → null.
/// </summary>
public sealed class UpdateChecker(HttpMessageHandler? handler = null)
{
    public const string Repository = "abhinashgiri/haul";
    /// <summary>The newest 100 releases, both platforms.</summary>
    public static readonly Uri Releases = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");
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
            using var request = new HttpRequestMessage(HttpMethod.Get, Releases);
            request.Headers.UserAgent.ParseAdd("Haul");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;   // 404: no releases yet (or private)
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array) return null;
            // The highest version, not the first: an older version may get a later fix.
            return root.EnumerateArray().Select(Read).Where(u => u is not null && u.Version > current).MaxBy(u => u!.Version);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A finished release of Haul for Windows, or null for anything else.</summary>
    static UpdateInfo? Read(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object) return null;
        string? Text(string key) => release.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool Is(string key) => release.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
        if (Is("draft") || Is("prerelease")) return null;
        if (Text("tag_name") is not { } tag || ParseTag(tag) is not { } version) return null;
        return new UpdateInfo(version, tag, Text("html_url") is { } url && IsReleasePage(url) ? url : ReleasesPage, Text("name"));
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

    /// <summary>"windows-v1.2.3" → the version; "v1.2.3" and "mac-v1.2.3" (Haul for Mac), "windows-v1.2.3-beta" (a pre-release) or junk → null.</summary>
    public static Version? ParseTag(string tag)
    {
        tag = tag.Trim();
        const string prefix = "windows-v";
        if (!tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        tag = tag[prefix.Length..];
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
