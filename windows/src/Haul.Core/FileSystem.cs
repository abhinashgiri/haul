using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Haul.Core;

/// <summary>Windows file-system details the engine needs. Everything here is a no-op off Windows.</summary>
public static partial class FileSystem
{
    const uint FSCTL_SET_SPARSE = 0x000900C4;

    /// <summary>
    /// Marks the partial file sparse. Without this, NTFS zero-fills everything before the furthest
    /// write first: when the last of 8 connections writes near the end of a 4 GB file, Windows would
    /// write ~3.5 GB of zeros and the download would stall for seconds. Fails silently on FAT/exFAT.
    /// </summary>
    internal static void TryMakeSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { DeviceIoControl(handle, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero); }
        catch (Exception) { /* best effort */ }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, uint inSize,
        IntPtr outBuffer, uint outSize, out uint returned, IntPtr overlapped);

    /// <summary>
    /// Checks up front that the file fits: enough free space, and FAT32 drives (many USB sticks) can't hold 4 GB or more.
    /// Returns a message for people, or null when it's fine.
    /// </summary>
    internal static string? CheckRoom(string path, long size, long alreadyThere)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return null;
            if (size >= 4L * 1024 * 1024 * 1024 && drive.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                return $"The file is {Format.Bytes(size)}, but drive {drive.Name} uses FAT32, which can't hold files of 4 GB or more. Save it to another drive.";
            long needed = size - alreadyThere;
            if (needed > 0 && drive.AvailableFreeSpace < needed)
                return $"Not enough free space on {drive.Name}: the file needs {Format.Bytes(needed)} more, {Format.Bytes(drive.AvailableFreeSpace)} is free.";
        }
        catch (Exception) { /* network shares and odd drives: just try */ }
        return null;
    }

    /// <summary>
    /// Adds the "Mark of the Web" (the Zone.Identifier stream browsers write), so Windows and
    /// antivirus treat the file as downloaded from the internet: SmartScreen checks programs before
    /// they run and Office opens documents in Protected View. The Windows version of the Mac
    /// quarantine flag. Returns false when the drive can't store it (FAT/exFAT).
    /// </summary>
    public static bool AddMarkOfTheWeb(string path, Uri? source, Uri? referrer = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var text = "[ZoneTransfer]\r\nZoneId=3\r\n";
            if (referrer is { } r && IsWeb(r)) text += $"ReferrerUrl={r.AbsoluteUri}\r\n";
            if (source is { } s && IsWeb(s)) text += $"HostUrl={s.AbsoluteUri}\r\n";
            File.WriteAllText(path + ":Zone.Identifier", text);
            return true;
        }
        catch (Exception) { return false; }
    }

    static bool IsWeb(Uri u) => u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps;

    /// <summary>
    /// Renames the finished file. Antivirus often opens a fresh file for a moment to scan it,
    /// which makes a rename fail, so try again for a few seconds.
    /// </summary>
    internal static async Task MoveWithRetryAsync(string from, string to)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { File.Move(from, to); return; }
            catch (IOException) when (attempt < 20 && File.Exists(from) && !File.Exists(to))
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException) when (attempt < 20 && File.Exists(from) && !File.Exists(to))
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }
}
