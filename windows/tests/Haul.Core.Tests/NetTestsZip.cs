using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Haul.Core.Tests;

/// <summary>ZIP contents listed from the end of the archive with range requests (IDM's ZIP preview).</summary>
public sealed class NetTestsZip : NetTestBase
{
    PyServer Web(params string[] extra) => new("netserver.py", [Files.Served, .. extra]);
    static Uri Url(PyServer s, string name, string scheme = "http") => new($"{scheme}://127.0.0.1:{s.Port}/{name}");

    string MakeZip(string name, Action<ZipArchive> fill, byte[]? prefix = null)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true)) fill(zip);
        string path = Path.Combine(Files.Served, name);
        File.WriteAllBytes(path, [.. prefix ?? [], .. memory.ToArray()]);
        return path;
    }

    static void Add(ZipArchive zip, string name, byte[] data, DateTimeOffset? when = null, CompressionLevel level = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(name, level);
        if (when is { } w) entry.LastWriteTime = w;
        using var s = entry.Open();
        s.Write(data);
    }

    [Fact]
    public async Task ListsFilesFoldersSizesDatesAndComment()
    {
        var when = new DateTimeOffset(2024, 5, 6, 7, 8, 10, TimeSpan.Zero).ToLocalTime();
        var big = new byte[3_000_000];
        new Random(1).NextBytes(big);
        MakeZip("a.zip", zip =>
        {
            zip.Comment = "Release 1.2 — notes";
            zip.CreateEntry("docs/");
            Add(zip, "docs/readme.txt", Encoding.UTF8.GetBytes(new string('x', 10_000)), when);
            Add(zip, "Ünïcødé файл.txt", [1, 2, 3]);
            Add(zip, "big.bin", big, level: CompressionLevel.NoCompression);
        });
        using var web = Web();
        var listing = await ZipPreview.ListAsync(Url(web, "a.zip"));
        Assert.True(listing.CanPreview, listing.Problem);
        Assert.Equal("Release 1.2 — notes", listing.Comment);
        Assert.Equal(["docs/", "docs/readme.txt", "Ünïcødé файл.txt", "big.bin"], listing.Entries.Select(e => e.Name));
        Assert.True(listing.Entries[0].IsFolder);
        Assert.False(listing.Entries[1].IsFolder);
        Assert.Equal(10_000, listing.Entries[1].Size);
        Assert.True(listing.Entries[1].CompressedSize < 1000);
        Assert.Equal(when.DateTime, listing.Entries[1].Modified);
        Assert.Equal(3_000_000, listing.Entries[3].Size);
        Assert.Equal(new FileInfo(Path.Combine(Files.Served, "a.zip")).Length, listing.FileSize);

        // Only the end of the 3 MB archive was read: the probe's first byte and one small range near the end.
        var ranges = web.LogLines().Select(l => l.Split(' ').First(p => p.StartsWith("range="))).ToList();
        Assert.Equal("range=bytes=0-0", ranges[0]);
        Assert.Equal(2, ranges.Count);
        long start = long.Parse(ranges[1]["range=bytes=".Length..].Split('-')[0]);
        Assert.True(start > 2_900_000, ranges[1]);
    }

    [Fact]
    public async Task LongCommentAndSelfExtractingArchive()
    {
        var prefix = new byte[70_000]; // like the .exe part of a self-extracting archive
        new Random(5).NextBytes(prefix);
        string comment = new('c', 60_000);
        MakeZip("sfx.exe", zip => { zip.Comment = comment; Add(zip, "setup.ini", [1]); Add(zip, "app/app.dll", new byte[5000]); }, prefix);
        using var web = Web();
        var listing = await ZipPreview.ListAsync(Url(web, "sfx.exe"));
        Assert.True(listing.CanPreview, listing.Problem);
        Assert.Equal(comment, listing.Comment);
        Assert.Equal(["setup.ini", "app/app.dll"], listing.Entries.Select(e => e.Name));
    }

    [Fact]
    public async Task Zip64WithManyEntries()
    {
        MakeZip("many.zip", zip =>
        {
            for (int i = 0; i < 70_000; i++) zip.CreateEntry($"f{i}", CompressionLevel.NoCompression);
        });
        using var web = Web();
        var listing = await ZipPreview.ListAsync(Url(web, "many.zip"));
        Assert.True(listing.CanPreview, listing.Problem);
        Assert.Equal(70_000, listing.Entries.Count);
        Assert.Equal("f69999", listing.Entries[^1].Name);

        // A directory bigger than the cap gives a clear answer instead of downloading megabytes.
        var small = await ZipPreview.ListAsync(Url(web, "many.zip"), null, CancellationToken.None, null, maxDirectoryBytes: 100_000);
        Assert.False(small.CanPreview);
        Assert.Contains("too many files", small.Problem);
    }

    [Fact]
    public async Task Zip64WithHugeFiles()
    {
        File.WriteAllBytes(Path.Combine(Files.Served, "huge.zip"), HandmadeZip64("movie.mkv", 5_000_000_000, 4_900_000_000));
        using var web = Web();
        var listing = await ZipPreview.ListAsync(Url(web, "huge.zip"));
        Assert.True(listing.CanPreview, listing.Problem);
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("movie.mkv", entry.Name);
        Assert.Equal(5_000_000_000, entry.Size);
        Assert.Equal(4_900_000_000, entry.CompressedSize);
    }

    [Fact]
    public async Task NotAZipAndServersWithoutRanges()
    {
        Files.Make("plain.bin", 100_000);
        using var web = Web();
        var notZip = await ZipPreview.ListAsync(Url(web, "plain.bin"));
        Assert.False(notZip.CanPreview);
        Assert.Contains("not a ZIP", notZip.Problem);

        MakeZip("r.zip", zip => Add(zip, "x.txt", [1, 2]));
        using var noRanges = new RangeServer(Files.Served, "--no-ranges");
        var refused = await ZipPreview.ListAsync(noRanges.Url("r.zip"));
        Assert.False(refused.CanPreview);
        Assert.Contains("can't send part of the file", refused.Problem);

        await Assert.ThrowsAsync<HaulException>(() => ZipPreview.ListAsync(Url(web, "missing.zip")));
    }

    [Fact]
    public async Task OverFtp()
    {
        MakeZip("f.zip", zip => { Add(zip, "one.txt", [1]); Add(zip, "two/three.txt", new byte[200_000]); });
        using var ftp = new PyServer("ftpserver.py", [Files.Served]);
        var listing = await ZipPreview.ListAsync(Url(ftp, "f.zip", "ftp"));
        Assert.True(listing.CanPreview, listing.Problem);
        Assert.Equal(["one.txt", "two/three.txt"], listing.Entries.Select(e => e.Name));
        Assert.Equal(200_000, listing.Entries[1].Size);
    }

    /// <summary>One entry whose sizes only fit in ZIP64 fields (the data itself is left out: preview never reads it).</summary>
    static byte[] HandmadeZip64(string name, long size, long compressed)
    {
        var o = new MemoryStream();
        void U16(int v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); o.Write(b); }
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); o.Write(b); }
        void U64(long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); o.Write(b); }
        o.Write(new byte[64]); // stands in for the local header and data
        long directoryStart = o.Position;
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        U32(0x02014b50); U16(45); U16(45); U16(0x0800); U16(0); U16(0); U16(0x5821); U32(0);
        U32(0xFFFFFFFF); U32(0xFFFFFFFF); U16(nameBytes.Length); U16(20); U16(0); U16(0); U16(0); U32(0); U32(0);
        o.Write(nameBytes);
        U16(1); U16(16); U64(size); U64(compressed);
        long directorySize = o.Position - directoryStart;
        long zip64Start = o.Position;
        U32(0x06064b50); U64(44); U16(45); U16(45); U32(0); U32(0); U64(1); U64(1); U64(directorySize); U64(directoryStart);
        U32(0x07064b50); U32(0); U64(zip64Start); U32(1);
        U32(0x06054b50); U16(0); U16(0); U16(0xFFFF); U16(0xFFFF); U32(0xFFFFFFFF); U32(0xFFFFFFFF); U16(0);
        return o.ToArray();
    }
}
