using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Haul.Core;

public static partial class Prober
{
    const int MaxBusyRetries = 3;

    /// <summary>
    /// Asks the server for the first byte only, which tells us the size, whether ranges work, the
    /// validators (ETag / Last-Modified), the final URL after redirects and the file name.
    /// </summary>
    public static Task<RemoteInfo> ProbeAsync(Uri url, IReadOnlyDictionary<string, string>? headers = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        ProbeAsync(url, headers, timeout, credential: null, cancellationToken);

    /// <summary>As above, with a login for this download only (see <see cref="Http.StripUserInfo"/>).</summary>
    public static async Task<RemoteInfo> ProbeAsync(Uri url, IReadOnlyDictionary<string, string>? headers,
        TimeSpan? timeout, System.Net.NetworkCredential? credential, CancellationToken cancellationToken = default)
    {
        if (Http.IsFtp(url))
            return await Net.FtpProber.ProbeAsync(url, timeout ?? TimeSpan.FromSeconds(30), cancellationToken, credential).ConfigureAwait(false);
        if (!Http.IsHttp(url))
            throw HaulException.NotHttp();

        var wait = timeout ?? TimeSpan.FromSeconds(30);
        using var client = Http.CreateClient(wait, credential, url);
        headers ??= new Dictionary<string, string>();
        string? ownName = null;
        HttpResponseMessage response;
        double waited = 0;
        for (int tries = 0; ; tries++)
        {
            try
            {
                response = await Ask(ownName is null ? headers : Http.WithUserAgent(headers, ownName)).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                if (ownName is not null || !Http.TryUnderOwnName(e, headers)) throw Http.NetworkError(e);
                ownName = Http.DefaultUserAgent;
                tries--;   // not a refusal: asked again at once
                continue;
            }

            // The server is busy or saw too many requests: wait as long as it says (else 1, 2, 4 s) and ask again, as
            // long as all waiting together stays within the timeout. Someone may be looking at a dialog.
            if ((int)response.StatusCode is not (429 or 503) || tries >= MaxBusyRetries) break;
            double asked = Http.RetryAfterSeconds(response) ?? 0;
            double pause = asked > 0 ? asked : Math.Pow(2, tries);
            if (waited + pause > wait.TotalSeconds) break;
            response.Dispose();
            await Task.Delay(TimeSpan.FromSeconds(pause), cancellationToken).ConfigureAwait(false);
            waited += pause;
        }

        async Task<HttpResponseMessage> Ask(IReadOnlyDictionary<string, string> with)
        {
            using var request = Http.Request(url, with);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(wait);
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }

        using (response)
        {
            int status = (int)response.StatusCode;
            long? size = null;
            bool acceptsRanges = false;
            switch (status)
            {
                case 206:
                    size = Http.ParseContentRangeTotal(Http.ContentRange(response));
                    acceptsRanges = size is not null;
                    break;
                case >= 200 and < 300:
                    size = response.Content.Headers.ContentLength;
                    break;
                case 416:
                    size = 0; // Range not satisfiable on byte 0: the file is empty.
                    break;
                default:
                    throw HaulException.BadStatus(status);
            }

            Uri finalUrl = response.RequestMessage?.RequestUri ?? url;
            // Trust a name only from Content-Disposition; otherwise use the link's last part.
            string name = DispositionFilename(response) ?? "";
            if (name.Length == 0) name = LastPathComponent(finalUrl);
            if (name.Length == 0) name = LastPathComponent(url);
            if (name.Length == 0) name = "download";

            return new RemoteInfo
            {
                OriginalUrl = url,
                FinalUrl = finalUrl,
                Size = size,
                AcceptsRanges = acceptsRanges,
                ETag = response.Headers.ETag?.ToString() ?? Header(response, "ETag"),
                LastModified = Header(response, "Last-Modified"),
                SuggestedFilename = FileNames.Sanitize(name),
                MimeType = response.Content.Headers.ContentType?.MediaType,
                UserAgent = ownName,
            };
        }
    }

    static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault()
        : response.Content.Headers.TryGetValues(name, out var c) ? c.FirstOrDefault() : null;

    internal static string? DispositionFilename(HttpResponseMessage response)
    {
        var parsed = response.Content.Headers.ContentDisposition;
        string? name = parsed?.FileNameStar ?? parsed?.FileName;
        if (name is null && response.Content.Headers.TryGetValues("Content-Disposition", out var raw))
            name = DispositionFilename(raw.FirstOrDefault());
        return name?.Trim().Trim('"');
    }

    /// <summary>Fallback for headers .NET refuses to parse, e.g. <c>attachment; filename=my file.zip</c>.</summary>
    internal static string? DispositionFilename(string? header)
    {
        if (header is null) return null;
        var star = FilenameStar().Match(header);
        if (star.Success)
        {
            try { return Uri.UnescapeDataString(star.Groups[1].Value); } catch (UriFormatException) { }
        }
        var plain = FilenamePlain().Match(header);
        return plain.Success ? plain.Groups[1].Value.Trim().Trim('"') : null;
    }

    [GeneratedRegex(@"filename\*\s*=\s*[^']*'[^']*'([^;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FilenameStar();

    [GeneratedRegex(@"filename\s*=\s*(""[^""]*""|[^;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FilenamePlain();

    internal static string LastPathComponent(Uri url)
    {
        string path = url.AbsolutePath;
        int slash = path.TrimEnd('/').LastIndexOf('/');
        string last = path.TrimEnd('/')[(slash + 1)..];
        try { return Uri.UnescapeDataString(last); } catch (UriFormatException) { return last; }
    }
}
