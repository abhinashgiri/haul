using System.Globalization;

namespace Haul.Core;

/// <summary>Bytes, speeds and durations for people. Same output as the Mac app.</summary>
public static class Format
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Bytes(long value)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = value;
        int unit = 0;
        while (v >= 1000 && unit < units.Length - 1) { v /= 1000; unit++; }
        if (unit == 0) return $"{value} B";
        string number = v < 10 ? v.ToString("0.00", Inv) : v < 100 ? v.ToString("0.0", Inv) : v.ToString("0", Inv);
        return $"{number} {units[unit]}";
    }

    public static string Speed(double bytesPerSecond) => Bytes((long)bytesPerSecond) + "/s";

    public static string Duration(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "--:--";
        long s = (long)Math.Round(seconds);
        return s >= 3600
            ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}"
            : $"{s / 60}:{s % 60:00}";
    }

    /// <summary>"5M", "500K", "2.5MB", "1000" → bytes.</summary>
    public static long? ParseSize(string text)
    {
        string t = text.Trim().ToUpperInvariant().Replace("IB", "").Replace("B", "");
        if (t.Length == 0) return null;
        double multiplier = t[^1] switch { 'K' => 1e3, 'M' => 1e6, 'G' => 1e9, _ => 0 };
        if (multiplier > 0)
            return double.TryParse(t[..^1], NumberStyles.Float, Inv, out double n) ? (long)(n * multiplier) : null;
        return long.TryParse(t, NumberStyles.Integer, Inv, out long plain) ? plain : null;
    }
}
