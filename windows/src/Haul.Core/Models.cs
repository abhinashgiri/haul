using System.Text.Json.Serialization;

namespace Haul.Core;

/// <summary>What the server told us about a file before downloading it.</summary>
public sealed record RemoteInfo
{
    public required Uri OriginalUrl { get; init; }
    public required Uri FinalUrl { get; init; }
    /// <summary>Total size in bytes, or null when the server does not say.</summary>
    public long? Size { get; init; }
    /// <summary>True when the server honours Range requests, so the file can be split and resumed.</summary>
    public bool AcceptsRanges { get; init; }
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    public required string SuggestedFilename { get; init; }
    public string? MimeType { get; init; }
    /// <summary>Set when the server answered only under this user agent, not the one that came with the link: use it for the download too.</summary>
    public string? UserAgent { get; init; }

    /// <summary>A validator safe to send in If-Range (weak ETags are not allowed there).</summary>
    internal string? IfRangeValidator => StrongETag ?? LastModified;

    /// <summary>The ETag if it is a strong one, else null.</summary>
    internal string? StrongETag => Strong(ETag);

    internal static string? Strong(string? etag) => etag is { Length: > 0 } tag && !tag.StartsWith("W/", StringComparison.Ordinal) ? tag : null;
}

/// <summary>A byte range of the file and how much of it has arrived. Same JSON as the Mac app.</summary>
public sealed class Segment
{
    [JsonPropertyName("start")] public long Start { get; set; }
    /// <summary>Inclusive end. long.MaxValue when the total size is unknown.</summary>
    [JsonPropertyName("end")] public long End { get; set; }
    [JsonPropertyName("received")] public long Received { get; set; }

    public Segment() { }
    public Segment(long start, long end, long received = 0) { Start = start; End = end; Received = received; }

    [JsonIgnore] public long Position => Start + Received;
    [JsonIgnore] public bool IsDone => Position > End;
    [JsonIgnore] public long Remaining => End == long.MaxValue ? long.MaxValue : Math.Max(0, End - Position + 1);
}

/// <summary>
/// Saved next to the partial file (<c>name.haul-state</c>) so a download can resume after a pause, crash or restart.
/// Field names match the Mac app's PersistedState, so a partial download can even move between the two.
/// </summary>
public sealed class PersistedState
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("key")] public string? Key { get; set; }
    [JsonPropertyName("size")] public long? Size { get; set; }
    [JsonPropertyName("etag")] public string? ETag { get; set; }
    [JsonPropertyName("lastModified")] public string? LastModified { get; set; }
    [JsonPropertyName("segments")] public List<Segment> Segments { get; set; } = [];
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PersistedState))]
internal sealed partial class StateJson : JsonSerializerContext;

public readonly record struct SegmentSnapshot(long Start, long End, long Received, bool Active);

public sealed record DownloadProgress(
    long Received,
    long? Total,
    double BytesPerSecond,
    int ActiveConnections,
    IReadOnlyList<SegmentSnapshot> Segments)
{
    public double? Fraction => Total is > 0 ? Math.Min(1, (double)Received / Total.Value) : null;

    public TimeSpan? Eta => Total is { } total && BytesPerSecond > 1
        ? TimeSpan.FromSeconds(Math.Max(0, total - Received) / BytesPerSecond)
        : null;
}

public enum HaulErrorKind
{
    NotHttp,
    BadStatus,
    ServerIgnoredRange,
    UnexpectedRange,
    PrematureEnd,
    IO,
    Paused,
    Cancelled,
    Network,
    Tool,
    /// <summary>The server refused the user name or password (FTP 530; HTTP 401 stays BadStatus).</summary>
    LoginFailed,
}

/// <summary>Every failure Haul reports, with a message meant for people, not programmers.</summary>
public sealed class HaulException : Exception
{
    public HaulErrorKind Kind { get; }
    public int StatusCode { get; }

    public HaulException(HaulErrorKind kind, string message, int statusCode = 0, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        StatusCode = statusCode;
    }

    public static HaulException NotHttp() => new(HaulErrorKind.NotHttp, "Only http, https, ftp and ftps links are supported.");

    public static HaulException BadStatus(int code) =>
        new(HaulErrorKind.BadStatus, $"The server answered with HTTP {code} ({StatusText(code)}).", code);

    public static HaulException ServerIgnoredRange() => new(HaulErrorKind.ServerIgnoredRange,
        "The file changed on the server, or the server stopped accepting split downloads.");

    public static HaulException UnexpectedRange(long expected, string got) => new(HaulErrorKind.UnexpectedRange,
        $"The server sent the wrong part of the file (wanted byte {expected}, got {got}).");

    public static HaulException PrematureEnd() =>
        new(HaulErrorKind.PrematureEnd, "The connection closed before the file finished.");

    public static HaulException IO(string message, Exception? inner = null) =>
        new(HaulErrorKind.IO, $"Could not write the file: {message}", inner: inner);

    public static HaulException Paused() => new(HaulErrorKind.Paused, "Paused.");
    public static HaulException Cancelled() => new(HaulErrorKind.Cancelled, "Cancelled.");
    public static HaulException Network(string message, Exception? inner = null) => new(HaulErrorKind.Network, message, inner: inner);
    public static HaulException Tool(string message) => new(HaulErrorKind.Tool, message);

    public static HaulException LoginFailed(string message) => new(HaulErrorKind.LoginFailed, message);

    /// <summary>
    /// An FTP reply that ended a command. 4xx replies are temporary (Kind Network, worth retrying);
    /// 5xx are permanent (Kind BadStatus, StatusCode = the FTP code).
    /// </summary>
    public static HaulException Ftp(int code, string text, string? what = null)
    {
        string reply = text.Length > 0 ? $"{code} {text}" : code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string message = code switch
        {
            550 when what == "file" => $"The FTP server says the file isn't there or can't be read ({reply}).",
            530 => $"The FTP server did not accept the user name or password ({reply}).",
            421 => $"The FTP server closed the connection ({reply}).",
            >= 400 and < 500 => $"The FTP server could not do that right now ({reply}).",
            _ => $"The FTP server answered: {reply}",
        };
        if (code == 530) return LoginFailed(message);
        return code is >= 400 and < 500
            ? new HaulException(HaulErrorKind.Network, message, code)
            : new HaulException(HaulErrorKind.BadStatus, message, code);
    }
    static string StatusText(int code) => code switch
    {
        400 => "bad request",
        401 => "login required",
        403 => "forbidden",
        404 => "not found",
        410 => "gone",
        416 => "range not satisfiable",
        429 => "too many requests",
        500 => "internal server error",
        502 => "bad gateway",
        503 => "service unavailable",
        504 => "gateway timeout",
        _ => ((System.Net.HttpStatusCode)code).ToString(),
    };
}
