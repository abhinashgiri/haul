using System.Net;
using System.Text.RegularExpressions;
using Haul.Core.App;

namespace Haul.Core.Net;

/// <summary>
/// The network settings every new connection uses (HTTP clients of the prober and engine, FTP sessions, yt-dlp).
/// Immutable; <see cref="Apply"/> swaps in a new one, so a download that is running keeps a consistent view.
/// </summary>
public sealed class NetworkConfig
{
    static volatile NetworkConfig _current = new(new NetworkSettings(), null);

    public static NetworkConfig Current => _current;

    /// <summary>Use <see cref="Http.Configure(NetworkSettings, ISecretStore?)"/>.</summary>
    internal static void Apply(NetworkSettings settings, ISecretStore? secrets) => _current = new NetworkConfig(settings.Clone(), secrets);

    public NetworkSettings Settings { get; }
    readonly ISecretStore? _explicitSecrets;
    ISecretStore Secrets => _explicitSecrets ?? SecretStores.Default;
    /// <summary>Where passwords are kept with the current settings.</summary>
    internal ISecretStore SecretStore => Secrets;
    readonly BypassList _bypass;
    readonly BypassList _integrated;
    readonly Lock _cacheLock = new();
    readonly Dictionary<string, StoredSecret?> _secretCache = new(StringComparer.OrdinalIgnoreCase);

    NetworkConfig(NetworkSettings settings, ISecretStore? secrets)
    {
        Settings = settings;
        _explicitSecrets = secrets;
        _bypass = new BypassList(settings.Bypass);
        _integrated = new BypassList(settings.IntegratedLoginSites);
        Credentials = new SiteCredentials(this, null, null);
    }

    internal bool IsManual => Settings.Mode == ProxyMode.Manual && Settings.Validate() is null;

    /// <summary>Credentials for site logins, given to every HTTP handler (Basic and Digest).</summary>
    internal ICredentials Credentials { get; }

    /// <summary>Sets UseProxy/Proxy on a handler: System leaves .NET's default (Windows' proxy settings).</summary>
    internal void ConfigureHandler(SocketsHttpHandler handler)
    {
        switch (Settings.Mode)
        {
            case ProxyMode.None:
                handler.UseProxy = false;
                break;
            case ProxyMode.Manual when IsManual:
                handler.UseProxy = true;
                handler.Proxy = new ManualProxy(ProxyUri, _bypass) { Credentials = ProxyCredential() };
                break;
            default:
                handler.UseProxy = true; // Proxy null = HttpClient.DefaultProxy, the system settings
                break;
        }
    }

    internal Uri ProxyUri
    {
        get
        {
            string scheme = Settings.Kind switch { ProxyKind.Socks5 => "socks5", ProxyKind.Socks4 => "socks4", _ => "http" };
            string host = Settings.ProxyHost.Trim();
            if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
            return new Uri($"{scheme}://{host}:{Settings.ProxyPort}");
        }
    }

    internal NetworkCredential? ProxyCredential()
    {
        if (string.IsNullOrEmpty(Settings.ProxyUserName)) return null;
        string password = Secret(SecretTargets.Proxy)?.Secret ?? "";
        return new NetworkCredential(Settings.ProxyUserName, password);
    }

    /// <summary>True when connections to <paramref name="url"/> skip the manual proxy.</summary>
    public bool IsBypassed(Uri url) => _bypass.Matches(url);

    /// <summary>The manual proxy an FTP connection to <paramref name="url"/> must go through, or null (direct).</summary>
    internal ProxyRoute? RouteFor(Uri url) =>
        IsManual && !_bypass.Matches(url)
            ? new ProxyRoute(Settings.Kind, Settings.ProxyHost.Trim().Trim('[', ']'), Settings.ProxyPort, ProxyCredential())
            : null;

    /// <summary>
    /// The login for <paramref name="url"/>: user name and password in the link itself, else a saved site login,
    /// else null.
    /// </summary>
    public NetworkCredential? LoginFor(Uri url)
    {
        if (!url.IsAbsoluteUri) return null;
        if (url.UserInfo.Length > 0)
        {
            string info = url.UserInfo;
            int colon = info.IndexOf(':');
            string user = Uri.UnescapeDataString(colon >= 0 ? info[..colon] : info);
            string pass = colon >= 0 ? Uri.UnescapeDataString(info[(colon + 1)..]) : "";
            // "ftp://user@host" with a saved password for the same user and site.
            if (colon < 0 && SavedLoginFor(url) is { } saved && saved.UserName == user)
                pass = Secret(saved.Target)?.Secret ?? "";
            return new NetworkCredential(user, pass);
        }
        if (SavedLoginFor(url) is not { } login || login.UserName.Length == 0) return null;
        return new NetworkCredential(login.UserName, Secret(login.Target)?.Secret ?? "");
    }

    /// <summary>
    /// The saved login for <paramref name="url"/>, but over http:// or ftp:// only if the entry allows unencrypted
    /// connections (a password sent in the clear can be read on the way).
    /// </summary>
    SiteLogin? SavedLoginFor(Uri url)
    {
        if (Settings.FindLogin(url) is not { } login) return null;
        return IsEncrypted(url) || login.AllowUnencrypted ? login : null;
    }

    internal static bool IsEncrypted(Uri url) => url.Scheme == Uri.UriSchemeHttps || url.Scheme == "ftps";

    /// <summary>Credentials that also answer for one download's own login (from its link), on that link's origin only.</summary>
    internal ICredentials CredentialsWith(NetworkCredential login, Uri loginUrl) => new SiteCredentials(this, login, loginUrl);

    /// <summary>True when <paramref name="url"/>'s site is on the "use my Windows login" list.</summary>
    public bool UsesWindowsLogin(Uri url) => _integrated.Matches(url);

    StoredSecret? Secret(string target)
    {
        lock (_cacheLock)
        {
            if (_secretCache.TryGetValue(target, out var cached)) return cached;
        }
        StoredSecret? value;
        try { value = Secrets.Read(target); } catch (Exception) { value = null; }
        lock (_cacheLock) _secretCache[target] = value;
        return value;
    }

    /// <summary>
    /// Extra yt-dlp arguments so video lookups and yt-dlp's own downloads use the same proxy: none for System
    /// (yt-dlp reads Windows' settings itself), <c>--proxy ""</c> for None, <c>--proxy scheme://[user:pass@]host:port</c>
    /// for Manual. The result can contain the proxy password: never log it.
    /// </summary>
    public IReadOnlyList<string> YtdlpArguments()
    {
        switch (Settings.Mode)
        {
            case ProxyMode.None:
                return ["--proxy", ""];
            case ProxyMode.Manual when IsManual:
                var uri = ProxyUri;
                string login = "";
                if (ProxyCredential() is { } c)
                    login = Uri.EscapeDataString(c.UserName) + (c.Password.Length > 0 ? ":" + Uri.EscapeDataString(c.Password) : "") + "@";
                return ["--proxy", $"{uri.Scheme}://{login}{uri.Authority}"];
            default:
                return [];
        }
    }

    /// <summary>
    /// Hands out logins to .NET's HTTP authentication, looked up per request URL (each redirect hop is a new
    /// request, see RedirectHandler), so another site never gets them:
    /// Basic/Digest: the download's own login on its origin, else a saved site login.
    /// NTLM/Negotiate/Kerberos: the Windows login of the person using Haul, only for sites on the
    /// "use my Windows login" list; never a saved password.
    /// </summary>
    sealed class SiteCredentials(NetworkConfig config, NetworkCredential? login, Uri? loginUrl) : ICredentials
    {
        public NetworkCredential? GetCredential(Uri uri, string authType)
        {
            if (authType.Equals("Basic", StringComparison.OrdinalIgnoreCase) || authType.Equals("Digest", StringComparison.OrdinalIgnoreCase))
            {
                if (login is not null && loginUrl is not null && RedirectHandler.SameOrigin(loginUrl, uri)) return login;
                return config.LoginFor(uri);
            }
            if (authType.Equals("NTLM", StringComparison.OrdinalIgnoreCase) || authType.Equals("Negotiate", StringComparison.OrdinalIgnoreCase)
                || authType.Equals("Kerberos", StringComparison.OrdinalIgnoreCase))
                return config.UsesWindowsLogin(uri) ? CredentialCache.DefaultNetworkCredentials : null;
            return null;
        }
    }
}

internal sealed record ProxyRoute(ProxyKind Kind, string Host, int Port, NetworkCredential? Credential);

/// <summary>A fixed proxy with a bypass list.</summary>
internal sealed class ManualProxy(Uri proxy, BypassList bypass) : IWebProxy
{
    public ICredentials? Credentials { get; set; }
    public Uri? GetProxy(Uri destination) => bypass.Matches(destination) ? null : proxy;
    public bool IsBypassed(Uri host) => bypass.Matches(host);
}

/// <summary>
/// Proxy exceptions: "example.com" (also its subdomains), "*.example.com" / "10.0.*" (wildcards), "host:8080"
/// (that port only), and "&lt;local&gt;" (names without a dot, localhost, 127.x and ::1).
/// </summary>
internal sealed class BypassList
{
    readonly List<(Regex? Pattern, string Plain, int? Port)> _entries = [];
    readonly bool _local;

    public BypassList(IEnumerable<string> entries)
    {
        foreach (string raw in entries)
        {
            string e = raw.Trim().ToLowerInvariant();
            if (e.Length == 0) continue;
            if (e == "<local>") { _local = true; continue; }
            int scheme = e.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) e = e[(scheme + 3)..];
            e = e.TrimEnd('/');
            int? port = null;
            int colon = e.LastIndexOf(':');
            if (colon > 0 && (e.IndexOf(':') == colon || e.StartsWith('[')) && int.TryParse(e.AsSpan(colon + 1), out int p))
            {
                port = p;
                e = e[..colon];
            }
            e = e.Trim('[', ']');
            if (e.StartsWith('.')) e = "*" + e;
            Regex? pattern = e.Contains('*') || e.Contains('?')
                ? new Regex("^" + Regex.Escape(e).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                : null;
            _entries.Add((pattern, e, port));
        }
    }

    public bool Matches(Uri url)
    {
        if (!url.IsAbsoluteUri) return false;
        string host = url.IdnHost.Trim('[', ']').ToLowerInvariant();
        if (_local)
        {
            if (host == "localhost" || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))) return true;
            if (!host.Contains('.') && !host.Contains(':')) return true;
        }
        foreach (var (pattern, plain, port) in _entries)
        {
            if (port is { } p && p != url.Port) continue;
            if (pattern is not null ? pattern.IsMatch(host) : host == plain || host.EndsWith("." + plain, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
