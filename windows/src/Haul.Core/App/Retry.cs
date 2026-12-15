using System.Net.Http;
using System.Net.Sockets;

namespace Haul.Core.App;

/// <summary>
/// Which failures are worth trying again by themselves (IDM retries queue files): the network dropped, a timeout,
/// the server was busy or had an error. Not: the file isn't there (404/410), the login was refused, the disk is full,
/// a file couldn't be written, or the link isn't something Haul can download.
/// </summary>
public static class RetryPolicy
{
    public static bool IsRetryable(Exception? error, bool isFtp = false)
    {
        error = Unwrap(error);
        switch (error)
        {
            case null: return false;
            case HaulException h:
                return h.Kind switch
                {
                    HaulErrorKind.Network or HaulErrorKind.PrematureEnd or HaulErrorKind.UnexpectedRange => !IsDiskFull(h.InnerException),
                    // FTP 5xx replies are permanent; for HTTP only "busy" and server errors pass.
                    HaulErrorKind.BadStatus => !isFtp && IsTemporaryStatus(h.StatusCode),
                    _ => false,   // IO (disk), LoginFailed, NotHttp, Tool, Paused, Cancelled, ServerIgnoredRange
                };
            case TimeoutException:
            case TaskCanceledException:   // HttpClient's timeout
            case HttpRequestException { StatusCode: null }:
            case SocketException:
                return true;
            case HttpRequestException { StatusCode: { } code }:
                return IsTemporaryStatus((int)code);
            case IOException io when io.InnerException is SocketException:
                return true;
            default:
                return false;
        }
    }

    /// <summary>408 timeout, 425/429 too early/too many, 500–599 server errors except "not implemented" and "version not supported".</summary>
    public static bool IsTemporaryStatus(int code) =>
        code is 408 or 425 or 429 || (code is >= 500 and <= 599 && code is not 501 and not 505);

    static bool IsDiskFull(Exception? e) =>
        e is IOException io && (io.HResult & 0xFFFF) is 0x70 or 0x27;   // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL

    static Exception? Unwrap(Exception? e)
    {
        while (e is AggregateException { InnerExceptions.Count: 1 } a) e = a.InnerExceptions[0];
        return e;
    }

    /// <summary>"25 s", "2 min 5 s", "1 h 30 min".</summary>
    public static string Wait(TimeSpan span)
    {
        long s = Math.Max(0, (long)Math.Ceiling(span.TotalSeconds));
        if (s < 60) return $"{s} s";
        if (s < 3600) return s % 60 == 0 ? $"{s / 60} min" : $"{s / 60} min {s % 60} s";
        return $"{s / 3600} h {s % 3600 / 60} min";
    }
}
