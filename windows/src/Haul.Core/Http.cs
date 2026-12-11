using System.Net;
using System.Net.Http.Headers;

namespace Haul.Core;

/// <summary>HTTP plumbing shared by the prober and the engine.</summary>
internal static class Http
{
    internal const string DefaultUserAgent = "Haul/0.1.0";

    /// <summary>
    /// One client = one TCP connection. The engine gives every worker its own client, so each range
    /// really travels on its own connection (HTTP/2 would otherwise multiplex them onto one and gain nothing).
    /// The system proxy settings are used, like a browser.
    /// </summary>
    internal static HttpClient CreateClient(TimeSpan connectTimeout)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20,
            UseCookies = false,
            ConnectTimeout = connectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            EnableMultipleHttp2Connections = false,
            ConnectCallback = HappyEyeballs.ConnectAsync, // don't hang on a dead server address
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    internal static HttpRequestMessage Request(Uri url, IReadOnlyDictionary<string, string> headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (key, value) in headers)
            request.Headers.TryAddWithoutValidation(key, value);
        if (!request.Headers.Contains("User-Agent"))
            request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        request.Headers.Remove("Accept-Encoding");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        return request;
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

    internal static string? ContentRange(HttpResponseMessage response) =>
        response.Content.Headers.TryGetValues("Content-Range", out var values) ? values.FirstOrDefault() : null;
}
