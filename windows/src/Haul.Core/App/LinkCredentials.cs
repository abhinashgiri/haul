using System.Net;
using System.Text.RegularExpressions;
using Haul.Core.Net;

namespace Haul.Core.App;

/// <summary>
/// Passwords written into links ("ftp://bob:s3cret@host/file") never reach downloads.json, the list, Properties,
/// "Copy link", exports or logs. The store keeps the link without the password and the password in the secret store
/// (Windows Credential Manager) under the download's id; it goes back into the link only for the engine, in memory.
/// </summary>
public static partial class LinkCredentials
{
    /// <summary>
    /// The link without its password, and the user name + password it had (null when it had no password).
    /// A user name alone ("ftp://bob@host/") isn't secret and stays, so a saved site login for that user still applies.
    /// </summary>
    public static Uri Strip(Uri url, out NetworkCredential? credential)
    {
        credential = null;
        if (!url.IsAbsoluteUri || !url.UserInfo.Contains(':')) return url;
        var clean = Http.StripUserInfo(url, out credential);
        if (credential is null || credential.UserName.Length == 0) return clean;
        return new UriBuilder(clean) { UserName = Uri.EscapeDataString(credential.UserName) }.Uri;
    }

    /// <summary>The link with the login put back (for the engine only; never store the result).</summary>
    public static Uri WithCredential(Uri url, NetworkCredential credential)
    {
        var builder = new UriBuilder(url)
        {
            UserName = Uri.EscapeDataString(credential.UserName),
            Password = Uri.EscapeDataString(credential.Password),
        };
        return builder.Uri;
    }

    /// <summary>Where a download's password is kept in the secret store.</summary>
    public static string SecretTarget(Guid downloadId) => SecretTargets.Download(downloadId.ToString("N"));

    /// <summary>"ftp://bob:s3cret@host" anywhere in a text (error messages, logs) → "ftp://bob:***@host".</summary>
    public static string Redact(string text, string? password = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = UserInfoPassword().Replace(text, "$1***@");
        if (!string.IsNullOrEmpty(password) && password.Length >= 3)
        {
            text = text.Replace(password, "***", StringComparison.Ordinal);
            string escaped = Uri.EscapeDataString(password);
            if (escaped != password) text = text.Replace(escaped, "***", StringComparison.Ordinal);
        }
        return text;
    }

    static string Unescape(string s)
    {
        try { return Uri.UnescapeDataString(s); } catch (Exception) { return s; }
    }

    // scheme://user:password@  (password: anything up to the "@" that ends the user info)
    [GeneratedRegex(@"(\b[a-zA-Z][a-zA-Z0-9+.\-]*://[^/\s:@]*:)[^/\s@]+@")]
    private static partial Regex UserInfoPassword();
}
