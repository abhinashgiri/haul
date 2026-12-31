namespace Haul.Core.App;

/// <summary>Whether Haul can really save in a folder, found out before a download is added instead of when it fails.</summary>
public static class FolderCheck
{
    /// <summary>A sleeping or switched-off network drive can keep Windows busy for a minute; Haul's window waits no longer than this.</summary>
    static readonly TimeSpan NetworkPatience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Makes the folder if needed and tries it with one empty file, removed at once. False when that fails, when a
    /// network folder doesn't answer in time, and for "Downloads" without a drive: that would end up inside Haul's own
    /// program folder.
    /// </summary>
    public static bool CanSaveIn(string? folder)
    {
        folder = folder?.Trim();
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)) return false;
        if (!IsNetwork(folder)) return Try(folder);
        var answer = Task.Run(() => Try(folder));
        return answer.Wait(NetworkPatience) && answer.Result;
    }

    static bool Try(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            // Windows removes the file when it is closed, even if Haul is stopped in between. Never an existing file.
            using var file = new FileStream(Path.Combine(folder, $".haul-{Guid.NewGuid():N}.tmp"), new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0, Options = FileOptions.DeleteOnClose,
            });
            return true;
        }
        catch (Exception) { return false; }
    }

    static bool IsNetwork(string folder)
    {
        if (folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.StartsWith("//", StringComparison.Ordinal)) return true;
        try { return OperatingSystem.IsWindows() && Path.GetPathRoot(folder) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network; }
        catch (Exception) { return false; }
    }
}
