namespace Haul.Core.App;

/// <summary>Totals for the "Preview contents" box. Sizes come from the server, so they are treated as untrusted.</summary>
public static class ZipSummary
{
    /// <summary>The unpacked size of all files: negative sizes count as 0 and the sum stops at long.MaxValue instead of overflowing.</summary>
    public static long UnpackedSize(IEnumerable<ZipEntry> entries)
    {
        long total = 0;
        foreach (var e in entries)
        {
            if (e.IsFolder || e.Size <= 0) continue;
            total = e.Size > long.MaxValue - total ? long.MaxValue : total + e.Size;
        }
        return total;
    }

    /// <summary>A size for display (negative → 0).</summary>
    public static string Size(long size) => Format.Bytes(Math.Max(0, size));
}
