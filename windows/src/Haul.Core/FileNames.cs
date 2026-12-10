using System.Text;

namespace Haul.Core;

/// <summary>Makes server-supplied names safe to save on Windows (and everywhere else).</summary>
public static class FileNames
{
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// Replaces characters Windows forbids (<c>&lt;&gt;:"/\|?*</c> and control characters) with "_",
    /// trims spaces and dots at both ends, avoids reserved device names (CON, NUL, COM1…),
    /// and keeps the name under 240 characters (with its extension).
    /// </summary>
    public static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(c < 32 || c == 127 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        string cleaned = sb.ToString().Trim().Trim('.').Trim();
        if (cleaned.Length == 0) return "download";

        // "con.txt" is as reserved as "con".
        int dot = cleaned.IndexOf('.');
        string stem = (dot < 0 ? cleaned : cleaned[..dot]).TrimEnd();
        if (Reserved.Contains(stem)) cleaned = "_" + cleaned;

        if (cleaned.Length > 240)
        {
            string ext = Path.GetExtension(cleaned);
            if (ext.Length is 0 or > 16) ext = "";
            cleaned = cleaned[..(240 - ext.Length)].TrimEnd(' ', '.') + ext;
        }
        return cleaned;
    }

    /// <summary>"file.zip" → "file (1).zip", "file (2).zip"… until the name is free.</summary>
    public static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string ext = Path.GetExtension(path);
        string stem = Path.GetFileNameWithoutExtension(path);
        for (int n = 1; ; n++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
}
