using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Haul.Core.App;

namespace Haul.Core.Net;

/// <summary>A user name and secret saved under a target name.</summary>
public readonly record struct StoredSecret(string UserName, string Secret);

/// <summary>Where passwords live. Windows: Credential Manager; tests and other systems: memory only.</summary>
public interface ISecretStore
{
    StoredSecret? Read(string target);
    void Write(string target, string userName, string secret);
    /// <summary>Removing a target that doesn't exist is not an error.</summary>
    void Delete(string target);
}

/// <summary>Target names used in the secret store.</summary>
public static class SecretTargets
{
    public const string Prefix = "Haul:";
    public const string Proxy = Prefix + "proxy";
    public static string Site(string site) => Prefix + SiteLogin.NormalizeSite(site);
    public static string Download(string downloadId) => Prefix + "download:" + downloadId;
}

/// <summary>
/// A login for one download (typed into its link as user:password@), kept in the secret store under
/// "Haul:download:&lt;id&gt;" instead of in downloads.json. Split it out with <see cref="Http.StripUserInfo"/> and
/// give it to the engine as <see cref="SegmentedDownload.Options.Credential"/>.
/// <paramref name="store"/> null = the store Haul is configured with (Windows Credential Manager).
/// </summary>
public static class DownloadCredentials
{
    public static void Save(string downloadId, System.Net.NetworkCredential credential, ISecretStore? store = null) =>
        (store ?? NetworkConfig.Current.SecretStore).Write(SecretTargets.Download(downloadId), credential.UserName, credential.Password);

    public static System.Net.NetworkCredential? Load(string downloadId, ISecretStore? store = null)
    {
        try
        {
            return (store ?? NetworkConfig.Current.SecretStore).Read(SecretTargets.Download(downloadId)) is { } s
                ? new System.Net.NetworkCredential(s.UserName, s.Secret)
                : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Call when the download is removed from the list.</summary>
    public static void Delete(string downloadId, ISecretStore? store = null)
    {
        try { (store ?? NetworkConfig.Current.SecretStore).Delete(SecretTargets.Download(downloadId)); } catch (Exception) { }
    }
}

public static class SecretStores
{
    static ISecretStore? _default;

    /// <summary>Credential Manager on Windows, otherwise a store that forgets everything when Haul quits.</summary>
    public static ISecretStore Default =>
        _default ??= OperatingSystem.IsWindows() ? new WindowsCredentialStore() : new InMemorySecretStore();
}

public sealed class InMemorySecretStore : ISecretStore
{
    readonly Dictionary<string, StoredSecret> _items = new(StringComparer.OrdinalIgnoreCase);
    readonly Lock _lock = new();

    public StoredSecret? Read(string target) { lock (_lock) return _items.TryGetValue(target, out var s) ? s : null; }
    public void Write(string target, string userName, string secret) { lock (_lock) _items[target] = new(userName, secret); }
    public void Delete(string target) { lock (_lock) _items.Remove(target); }
    public int Count { get { lock (_lock) return _items.Count; } }
}

/// <summary>
/// Windows Credential Manager ("Generic credentials", visible in Control Panel › Credential Manager), saved for this
/// Windows user on this PC only (CRED_PERSIST_LOCAL_MACHINE), encrypted by Windows with the user's login.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsCredentialStore : ISecretStore
{
    const int CRED_TYPE_GENERIC = 1;
    const int CRED_PERSIST_LOCAL_MACHINE = 2;
    const int ERROR_NOT_FOUND = 1168;

    [StructLayout(LayoutKind.Sequential)]
    struct CREDENTIAL
    {
        public int Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten; // FILETIME
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, int type, int flags, out IntPtr credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(in CREDENTIAL credential, int flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, int type, int flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredFree")]
    private static partial void CredFree(IntPtr buffer);

    public StoredSecret? Read(string target)
    {
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var pointer)) return null;
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(pointer);
            string user = c.UserName == IntPtr.Zero ? "" : Marshal.PtrToStringUni(c.UserName) ?? "";
            string secret = c.CredentialBlobSize > 0 && c.CredentialBlob != IntPtr.Zero
                ? Marshal.PtrToStringUni(c.CredentialBlob, c.CredentialBlobSize / 2)
                : "";
            return new StoredSecret(user, secret);
        }
        finally { CredFree(pointer); }
    }

    public void Write(string target, string userName, string secret)
    {
        byte[] blob = Encoding.Unicode.GetBytes(secret);
        IntPtr targetPtr = Marshal.StringToHGlobalUni(target);
        IntPtr userPtr = Marshal.StringToHGlobalUni(userName);
        IntPtr blobPtr = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            var c = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = targetPtr,
                UserName = userPtr,
                CredentialBlob = blobPtr,
                CredentialBlobSize = blob.Length,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
            };
            if (!CredWrite(c, 0))
                throw new IOException($"Windows could not save the password (error {Marshal.GetLastPInvokeError()}).");
        }
        finally
        {
            // Don't leave the password lying around in freed memory.
            if (blob.Length > 0) Marshal.Copy(new byte[blob.Length], 0, blobPtr, blob.Length);
            Array.Clear(blob);
            Marshal.FreeHGlobal(blobPtr);
            Marshal.FreeHGlobal(userPtr);
            Marshal.FreeHGlobal(targetPtr);
        }
    }

    public void Delete(string target)
    {
        if (!CredDelete(target, CRED_TYPE_GENERIC, 0) && Marshal.GetLastPInvokeError() != ERROR_NOT_FOUND)
            throw new IOException($"Windows could not remove the password (error {Marshal.GetLastPInvokeError()}).");
    }
}
