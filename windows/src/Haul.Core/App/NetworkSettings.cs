using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haul.Core.Net;

namespace Haul.Core.App;

/// <summary>How Haul reaches the internet.</summary>
public enum ProxyMode
{
    /// <summary>Use Windows' proxy settings, like a browser (the default).</summary>
    System,
    /// <summary>Connect directly, even if Windows has a proxy set.</summary>
    None,
    /// <summary>Use the proxy given in <see cref="NetworkSettings"/>.</summary>
    Manual,
}

public enum ProxyKind { Http, Socks5, Socks4 }

/// <summary>
/// A user name for one site. The password is never in here: it lives in the secret store (Windows Credential
/// Manager) under <see cref="Target"/>.
/// </summary>
public sealed class SiteLogin
{
    /// <summary>"host", "host:port" or "host[:port]/path/prefix". Case-insensitive host; path prefix is case-sensitive.</summary>
    public string Site { get; set; } = "";
    public string UserName { get; set; } = "";

    [JsonIgnore] public string Target => SecretTargets.Site(Site);

    /// <summary>Lower-cases the host and drops a scheme or trailing slash someone typed ("https://Example.com/" → "example.com").</summary>
    public static string NormalizeSite(string text)
    {
        string s = text.Trim();
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        int at = s.IndexOf('@');
        int slashBeforeAt = s.IndexOf('/');
        if (at >= 0 && (slashBeforeAt < 0 || at < slashBeforeAt)) s = s[(at + 1)..]; // no "user@" in the site
        int slash = s.IndexOf('/');
        string host = slash >= 0 ? s[..slash] : s;
        string path = slash >= 0 ? s[slash..].TrimEnd('/') : "";
        return host.ToLowerInvariant() + path;
    }

    /// <summary>Splits a site into host, port (null = any) and path prefix ("" = whole site).</summary>
    internal static (string Host, int? Port, string Path) Parse(string site)
    {
        string s = NormalizeSite(site);
        int slash = s.IndexOf('/');
        string authority = slash >= 0 ? s[..slash] : s;
        string path = slash >= 0 ? s[slash..] : "";
        int? port = null;
        int colon = authority.LastIndexOf(':');
        // "[::1]:21" or "host:21"; a bare IPv6 address has several colons and no brackets.
        if (colon > 0 && authority.IndexOf(':') == colon || authority.StartsWith('[') && colon > authority.IndexOf(']'))
        {
            if (int.TryParse(authority.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int p)) port = p;
            authority = authority[..colon];
        }
        return (authority.Trim('[', ']'), port, path);
    }
}

/// <summary>
/// Proxy and site-login settings, saved as <c>%LOCALAPPDATA%\Haul\network.json</c> (no passwords: those go to
/// Windows Credential Manager). Applied to every connection with <see cref="Http.Configure(NetworkSettings, ISecretStore?)"/>.
/// </summary>
public sealed class NetworkSettings
{
    public ProxyMode Mode { get; set; } = ProxyMode.System;
    public ProxyKind Kind { get; set; } = ProxyKind.Http;
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; } = 8080;
    /// <summary>Empty = the proxy needs no login. Its password is stored under <see cref="SecretTargets.Proxy"/>.</summary>
    public string ProxyUserName { get; set; } = "";
    /// <summary>
    /// Sites reached without the proxy: "example.com" (and its subdomains), "*.corp", "10.*", "host:8080",
    /// and "&lt;local&gt;" for names without a dot plus this computer (localhost, 127.x, ::1).
    /// </summary>
    public List<string> Bypass { get; set; } = ["<local>"];
    public List<SiteLogin> Logins { get; set; } = [];

    public NetworkSettings Clone() =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(this, NetworkJson.Default.NetworkSettings), NetworkJson.Default.NetworkSettings)!;

    /// <summary>A message for the user if the manual proxy can't work, else null.</summary>
    public string? Validate()
    {
        if (Mode != ProxyMode.Manual) return null;
        if (string.IsNullOrWhiteSpace(ProxyHost)) return "Enter the proxy server's address, or choose another proxy option.";
        if (ProxyHost.Contains("://", StringComparison.Ordinal) || ProxyHost.Any(char.IsWhiteSpace))
            return "Enter only the proxy server's name or IP address (without http:// or spaces).";
        if (ProxyPort is < 1 or > 65535) return "The proxy port must be a number from 1 to 65535.";
        if (Kind == ProxyKind.Socks4 && ProxyUserName.Contains(':')) return "A SOCKS4 user ID can't contain ':'.";
        return null;
    }

    /// <summary>The login that applies to <paramref name="url"/>: same host (and port, if given), longest matching path prefix.</summary>
    public SiteLogin? FindLogin(Uri url)
    {
        if (!url.IsAbsoluteUri) return null;
        string host = url.IdnHost.Trim('[', ']').ToLowerInvariant();
        string path = Uri.UnescapeDataString(url.AbsolutePath);
        SiteLogin? best = null;
        int bestLength = -1;
        foreach (var login in Logins)
        {
            if (string.IsNullOrWhiteSpace(login.Site)) continue;
            var (h, port, prefix) = SiteLogin.Parse(login.Site);
            if (!string.Equals(h, host, StringComparison.OrdinalIgnoreCase)) continue;
            if (port is { } p && p != url.Port) continue;
            if (prefix.Length > 0 && !(path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal))) continue;
            int score = prefix.Length + (port is null ? 0 : 1);
            if (score > bestLength) { best = login; bestLength = score; }
        }
        return best;
    }
}

/// <summary>Loads and saves <see cref="NetworkSettings"/> next to settings.json. A file that can't be read gives defaults.</summary>
public sealed class NetworkSettingsStore
{
    readonly Lock _lock = new();
    NetworkSettings _current;

    public string Path { get; }
    public ISecretStore Secrets { get; }
    public event Action<NetworkSettings>? Changed;

    public NetworkSettingsStore(string? path = null, ISecretStore? secrets = null)
    {
        Path = path ?? System.IO.Path.Combine(AppPaths.DataDirectory, "network.json");
        Secrets = secrets ?? SecretStores.Default;
        _current = Load(Path);
    }

    /// <summary>
    /// For app and CLI start: loads network.json, uses Windows Credential Manager for passwords and applies
    /// the settings to every connection Haul opens from now on.
    /// </summary>
    public static NetworkSettingsStore Initialize(string? path = null, ISecretStore? secrets = null)
    {
        var store = new NetworkSettingsStore(path, secrets);
        Http.Configure(store.Current, store.Secrets);
        Shared = store;
        return store;
    }

    /// <summary>The store <see cref="Initialize"/> made (the app's), or null before it ran.</summary>
    public static NetworkSettingsStore? Shared { get; private set; }

    /// <summary>Changes only the site logins (the logins window saves each change at once).</summary>
    public void UpdateLogins(Action<List<SiteLogin>> change)
    {
        NetworkSettings copy;
        lock (_lock) copy = _current.Clone();
        change(copy.Logins);
        Replace(copy);
    }

    /// <summary>A copy; change it and pass it to <see cref="Replace"/>.</summary>
    public NetworkSettings Current { get { lock (_lock) return _current.Clone(); } }

    /// <summary>Saves and applies at once (new connections use it; running ones finish on the old settings).</summary>
    public void Replace(NetworkSettings settings)
    {
        var copy = settings.Clone();
        lock (_lock)
        {
            _current = copy;
            AtomicFile.Write(Path, JsonSerializer.SerializeToUtf8Bytes(copy, NetworkJson.Default.NetworkSettings));
        }
        Http.Configure(copy, Secrets);
        try { Changed?.Invoke(copy.Clone()); } catch (Exception) { }
    }

    internal static NetworkSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new NetworkSettings();
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), NetworkJson.Default.NetworkSettings) ?? new NetworkSettings();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new NetworkSettings();
        }
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(NetworkSettings))]
internal sealed partial class NetworkJson : JsonSerializerContext;
