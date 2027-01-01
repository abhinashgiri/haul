using System.Net;
using System.Net.Http.Headers;
using Haul.Core.App;
using Haul.Core.Net;

namespace Haul.Core;

/// <summary>HTTP plumbing shared by the prober and the engine.</summary>
public static class Http
{
    /// <summary>What Haul calls itself when neither the request nor the settings say otherwise, e.g. "Haul/0.1.3".</summary>
    internal static readonly string DefaultUserAgent = "Haul/" + (typeof(Http).Assembly.GetName().Version?.ToString(3) ?? "dev");

    /// <summary>
    /// Applies proxy and site-login settings to every connection opened from now on (HTTP, FTP and yt-dlp via
    /// <see cref="YtdlpProxyArguments"/>). Call at start and whenever the settings change. Running downloads keep
    /// their open connections. <paramref name="secrets"/>: where passwords are read; null = Windows Credential Manager.
    /// </summary>
    public static void Configure(NetworkSettings settings, ISecretStore? secrets = null) => NetworkConfig.Apply(settings, secrets);

    /// <summary>The settings now in use.</summary>
    public static NetworkSettings CurrentNetwork => NetworkConfig.Current.Settings.Clone();

    /// <summary>Extra yt-dlp arguments for the current proxy (may contain the proxy password: never log them).</summary>
    public static IReadOnlyList<string> YtdlpProxyArguments() => NetworkConfig.Current.YtdlpArguments();

    /// <summary>
    /// Every extra yt-dlp argument from the network settings: the proxy (see <see cref="YtdlpProxyArguments"/>) plus
    /// <c>--user-agent</c> when a custom user agent is set. May contain the proxy password: never log them.
    /// </summary>
    public static IReadOnlyList<string> YtdlpNetworkArguments()
    {
        var args = new List<string>(NetworkConfig.Current.YtdlpArguments());
        if (NetworkConfig.Current.Settings.UserAgent.Trim() is { Length: > 0 } ua && !ua.Any(char.IsControl))
            args.AddRange(["--user-agent", ua]);
        return args;
    }

    /// <summary>The User-Agent sent when a request has none of its own: the custom one from the settings, else Haul's.</summary>
    public static string UserAgent =>
        NetworkConfig.Current.Settings.UserAgent.Trim() is { Length: > 0 } ua && !ua.Any(char.IsControl) ? ua : DefaultUserAgent;

    /// <summary>
    /// Splits "user:password@" out of a link: returns the link without it and the login (null when there was none).
    /// Store the login with <see cref="DownloadCredentials"/> and give it to the engine via
    /// <see cref="SegmentedDownload.Options.Credential"/>, so the password never sits in a saved URL.
    /// </summary>
    public static Uri StripUserInfo(Uri url, out NetworkCredential? credential)
    {
        credential = null;
        if (!url.IsAbsoluteUri || url.UserInfo.Length == 0) return url;
        string info = url.UserInfo;
        int colon = info.IndexOf(':');
        credential = new NetworkCredential(
            Uri.UnescapeDataString(colon >= 0 ? info[..colon] : info),
            colon >= 0 ? Uri.UnescapeDataString(info[(colon + 1)..]) : "");
        return new UriBuilder(url) { UserName = "", Password = "" }.Uri;
    }

    internal static bool IsHttp(Uri url) => url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);
    internal static bool IsFtp(Uri url) => url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeFtp || url.Scheme == "ftps");

    /// <summary>True for links the engine can download: http, https, ftp and ftps.</summary>
    public static bool IsSupported(Uri url) => IsHttp(url) || IsFtp(url);

    /// <summary>
    /// One client = one TCP connection. The engine gives every worker its own client, so each range
    /// really travels on its own connection (HTTP/2 would otherwise multiplex them onto one and gain nothing).
    /// Proxy and site logins come from <see cref="Configure"/> (default: the system proxy, like a browser).
    /// Site logins are looked up per request URL, so a redirect to another host never gets them.
    /// Redirects are followed by <see cref="RedirectHandler"/>, which drops Cookie/Authorization headers when a
    /// redirect leaves the original site. <paramref name="login"/>: a login for this download only (from the link),
    /// used for Basic/Digest on <paramref name="loginUrl"/>'s origin (scheme, host, port) and nowhere else.
    /// </summary>
    internal static HttpClient CreateClient(TimeSpan connectTimeout, NetworkCredential? login = null, Uri? loginUrl = null)
    {
        var network = NetworkConfig.Current;
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false, // RedirectHandler follows them (see there why)
            UseCookies = false,
            ConnectTimeout = connectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            EnableMultipleHttp2Connections = false,
            // Don't hang on a dead server address. With a proxy this connects to the proxy (SOCKS and CONNECT
            // tunnels are then set up by .NET over this stream).
            ConnectCallback = HappyEyeballs.ConnectAsync,
            Credentials = login is not null && loginUrl is not null ? network.CredentialsWith(login, loginUrl) : network.Credentials,
            PreAuthenticate = true,
        };
        network.ConfigureHandler(handler);
        return new HttpClient(new RedirectHandler(handler), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    /// <summary>
    /// The caller's headers for a request to <paramref name="target"/> that started at <paramref name="original"/>:
    /// without Cookie and Authorization when the site (scheme, host, port) differs, without Referer on https → http.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> HeadersFor(Uri original, Uri target, IReadOnlyDictionary<string, string> headers)
    {
        if (!original.IsAbsoluteUri || !target.IsAbsoluteUri || RedirectHandler.SameOrigin(original, target)) return headers;
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool downgrade = original.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp;
        foreach (var (key, value) in headers)
        {
            if (key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) continue;
            if (downgrade && key.Equals("Referer", StringComparison.OrdinalIgnoreCase)) continue;
            copy[key] = value;
        }
        return copy;
    }

    internal static HttpRequestMessage Request(Uri url, IReadOnlyDictionary<string, string> headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (key, value) in headers)
            request.Headers.TryAddWithoutValidation(key, value);
        if (!request.Headers.Contains("User-Agent"))
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.Remove("Accept-Encoding");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        return request;
    }

    /// <summary>
    /// Some servers hang up on anything that calls itself a browser but answer download programs. True when
    /// <paramref name="error"/> is such a hang-up (before any answer) and the browser's user agent came with the link:
    /// then ask once more as <see cref="DefaultUserAgent"/>.
    /// </summary>
    internal static bool TryUnderOwnName(Exception error, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || !headers.Any(h => h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) && h.Value != DefaultUserAgent)) return false;
        if (error is not HttpRequestException http || http.StatusCode is not null) return false;
        if (http.HttpRequestError == HttpRequestError.ResponseEnded) return true;
        if (http.HttpRequestError is not HttpRequestError.Unknown) return false; // no connection, DNS, TLS, proxy
        for (Exception? e = http.InnerException; e is not null; e = e.InnerException)
            if (e is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionReset or System.Net.Sockets.SocketError.ConnectionAborted }) return true;
        return false;
    }

    /// <summary><paramref name="headers"/> with another user agent (null: unchanged).</summary>
    internal static IReadOnlyDictionary<string, string> WithUserAgent(IReadOnlyDictionary<string, string> headers, string? userAgent)
    {
        if (userAgent is null) return headers;
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in headers) copy[key] = value;
        copy["User-Agent"] = userAgent;
        return copy;
    }

    /// <summary>Turns .NET's network exceptions into one plain message.</summary>
    internal static HaulException NetworkError(Exception error) => error switch
    {
        HaulException h => h,
        OperationCanceledException or TimeoutException => HaulException.Network("The server did not answer in time.", error),
        HttpRequestException { InnerException: { } inner } when inner is not HttpRequestException
            => HaulException.Network($"{error.Message} ({inner.Message})", error),
        _ => HaulException.Network(error.Message, error),
    };

    /// <summary>"bytes 0-0/12345" → 12345. Null for "bytes 0-0/*".</summary>
    internal static long? ParseContentRangeTotal(string? value)
    {
        if (value is null) return null;
        int slash = value.LastIndexOf('/');
        return slash >= 0 && long.TryParse(value.AsSpan(slash + 1).Trim(), out long total) ? total : null;
    }

    /// <summary>"bytes 1000-1999/12345" → 1000.</summary>
    internal static long? ParseContentRangeStart(string? value)
    {
        if (value is null) return null;
        string trimmed = value.Trim();
        int space = trimmed.IndexOf(' ');
        int dash = trimmed.IndexOf('-');
        if (space < 0 || dash <= space) return null;
        return long.TryParse(trimmed.AsSpan(space + 1, dash - space - 1), out long start) ? start : null;
    }

    /// <summary>The Retry-After header (seconds or a date) as seconds from now, null if missing or unreadable.</summary>
    internal static double? RetryAfterSeconds(HttpResponseMessage response, DateTimeOffset? now = null)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return Math.Max(0, delta.TotalSeconds);
        return header?.Date is { } date ? Math.Max(0, (date - (now ?? DateTimeOffset.UtcNow)).TotalSeconds) : null;
    }

    internal static string? ContentRange(HttpResponseMessage response) =>
        response.Content.Headers.TryGetValues("Content-Range", out var values) ? values.FirstOrDefault() : null;
}
