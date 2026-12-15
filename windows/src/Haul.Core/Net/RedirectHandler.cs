using System.Net;

namespace Haul.Core.Net;

/// <summary>
/// Follows HTTP redirects itself instead of letting .NET do it, so headers the caller added never leak:
/// <list type="bullet">
/// <item><c>Cookie</c> and <c>Authorization</c> (from the browser or a link) are dropped as soon as a redirect leaves
/// the original origin (scheme, host or port) — .NET's own redirect handling forwards hand-added headers to any host.
/// Once dropped they stay dropped, even if a later redirect comes back.</item>
/// <item>On an https → http downgrade the Referer is dropped too, like browsers do.</item>
/// <item>301/302 turn POST into GET, 303 turns everything but HEAD into GET; 307/308 keep the method.
/// Range / If-Range and all other headers go along, so a range request reaches the final URL.</item>
/// </list>
/// The response's <see cref="HttpResponseMessage.RequestMessage"/> is the last hop's request, so callers read the
/// final URL there as before. Site logins (handler credentials) are looked up per hop URL by the inner handler.
/// </summary>
internal sealed class RedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    internal const int MaxRedirects = 10;

    static readonly string[] OriginBoundHeaders = ["Cookie", "Authorization"];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var current = request;
        var origin = request.RequestUri!;
        bool dropped = false;
        try
        {
            for (int hop = 0; ; hop++)
            {
                var response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status is not (301 or 302 or 303 or 307 or 308) || hop >= MaxRedirects) return Keep(response, current);
                Uri? location = response.Headers.Location;
                if (location is null) return Keep(response, current);
                var from = current.RequestUri!;
                var target = location.IsAbsoluteUri ? location : new Uri(from, location);
                if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) return Keep(response, current);
                if (target.Fragment.Length == 0 && from.Fragment.Length > 0)
                    target = new UriBuilder(target) { Fragment = from.Fragment.TrimStart('#') }.Uri;

                var method = current.Method;
                if (status == 303 && method != HttpMethod.Head) method = HttpMethod.Get;
                else if (status is 301 or 302 && method == HttpMethod.Post) method = HttpMethod.Get;
                bool keepsBody = method == current.Method && status is 307 or 308;
                if (current.Content is not null && keepsBody)
                    return Keep(response, current); // a body can't be sent twice; let the caller see the redirect

                var next = new HttpRequestMessage(method, target) { Version = current.Version, VersionPolicy = current.VersionPolicy };
                foreach (var header in current.Headers)
                {
                    if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                    next.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                foreach (var option in current.Options) ((IDictionary<string, object?>)next.Options)[option.Key] = option.Value;

                if (dropped || !SameOrigin(origin, target))
                {
                    dropped = true;
                    foreach (string name in OriginBoundHeaders) next.Headers.Remove(name);
                }
                if (from.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp) next.Headers.Referrer = null;

                response.Dispose();
                if (!ReferenceEquals(current, request)) current.Dispose();
                current = next;
            }
        }
        catch
        {
            if (!ReferenceEquals(current, request)) current.Dispose();
            throw;
        }
    }

    /// <summary>Returns the response; its RequestMessage stays the last hop (callers read the final URL from it).</summary>
    static HttpResponseMessage Keep(HttpResponseMessage response, HttpRequestMessage current)
    {
        response.RequestMessage = current;
        return response;
    }

    internal static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;
}
