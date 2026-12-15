using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Haul.Core.Tests;

/// <summary>
/// Hostile and random archive ends: ZipPreview must answer "can't preview" (or a sane listing), never throw, and
/// never ask for bytes outside the file.
/// </summary>
public sealed class NetTestsZipFuzz
{
    sealed class OutsideFileException(string message) : Exception(message);

    /// <summary>The file in memory; a read outside it fails the test (a real server would answer 416).</summary>
    sealed class MemoryReader(byte[] file) : ZipPreview.RangeReader
    {
        public override Task<byte[]> ReadAsync(long offset, int count, CancellationToken ct)
        {
            if (offset < 0 || count < 0 || offset > file.Length || count > file.Length - offset)
                throw new OutsideFileException($"read {offset}+{count} of a {file.Length}-byte file");
            return Task.FromResult(file.AsSpan((int)offset, count).ToArray());
        }
    }

    static Task<ZipListing> List(byte[] file, int maxDirectoryBytes = ZipPreview.MaxDirectoryBytes) =>
        ZipPreview.ListAsync(new MemoryReader(file), file.Length, maxDirectoryBytes, CancellationToken.None);

    static async Task AssertNotPreviewable(byte[] file)
    {
        var listing = await List(file);
        Assert.False(listing.CanPreview, "hostile archive was listed");
        Assert.False(string.IsNullOrEmpty(listing.Problem));
        Assert.Empty(listing.Entries);
    }

    /// <summary>A ZIP64 archive with one entry where every number can be set to anything.</summary>
    static byte[] Zip64(ulong? total = null, ulong? directorySize = null, ulong? directoryOffset = null,
        ulong? recordOffset = null, ulong entrySize = 5_000_000_000, ulong entryCompressed = 4_900_000_000, ulong ntfsTime = 0)
    {
        var o = new MemoryStream();
        void U16(int v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); o.Write(b); }
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); o.Write(b); }
        void U64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); o.Write(b); }
        o.Write(new byte[64]);
        long directoryStart = o.Position;
        byte[] name = Encoding.UTF8.GetBytes("movie.mkv");
        int extra = 20 + (ntfsTime != 0 ? 36 : 0);
        U32(0x02014b50); U16(45); U16(45); U16(0x0800); U16(0); U16(0); U16(0x5821); U32(0);
        U32(0xFFFFFFFF); U32(0xFFFFFFFF); U16(name.Length); U16(extra); U16(0); U16(0); U16(0); U32(0); U32(0);
        o.Write(name);
        U16(1); U16(16); U64(entrySize); U64(entryCompressed);
        if (ntfsTime != 0) { U16(0x000a); U16(32); U32(0); U16(1); U16(24); U64(ntfsTime); U64(ntfsTime); U64(ntfsTime); }
        long size = o.Position - directoryStart;
        long zip64Start = o.Position;
        U32(0x06064b50); U64(44); U16(45); U16(45); U32(0); U32(0); U64(total ?? 1); U64(total ?? 1);
        U64(directorySize ?? (ulong)size); U64(directoryOffset ?? (ulong)directoryStart);
        U32(0x07064b50); U32(0); U64(recordOffset ?? (ulong)zip64Start); U32(1);
        U32(0x06054b50); U16(0); U16(0); U16(0xFFFF); U16(0xFFFF); U32(0xFFFFFFFF); U32(0xFFFFFFFF); U16(0);
        return o.ToArray();
    }

    /// <summary>A plain (non-ZIP64) end record with the given fields after <paramref name="body"/>.</summary>
    static byte[] PlainEnd(byte[] body, int total, uint directorySize, uint directoryOffset, int commentLength = 0)
    {
        var end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), (ushort)total);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), (ushort)total);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), directorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), directoryOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(20), (ushort)commentLength);
        return [.. body, .. end];
    }

    static byte[] RealZip(int files, string comment = "")
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.Comment = comment;
            for (int i = 0; i < files; i++)
            {
                using var s = zip.CreateEntry($"dir/file{i}.txt").Open();
                s.Write(Encoding.UTF8.GetBytes(new string('a', i * 10)));
            }
        }
        return memory.ToArray();
    }

    [Fact]
    public async Task HandmadeZip64IsFine()
    {
        var listing = await List(Zip64());
        Assert.True(listing.CanPreview, listing.Problem);
        Assert.Equal(5_000_000_000, Assert.Single(listing.Entries).Size);
    }

    public static TheoryData<string> HostileZip64Cases() => new()
    {
        "total=max", "total=longmax+1", "total=longmax", "total=1000",
        "dirsize=max", "dirsize=longmax", "dirsize=longmax+1", "dirsize=filesize", "dirsize=filesize+1000",
        "dirsize=max,diroffset=max", "diroffset=max,dirsize=0,total=1",
        "record=max", "record=longmax", "record=longmax-10", "record=longmax+1", "record=filesize", "record=0",
        "entry=max", "entry=longmax+1", "compressed=max",
    };

    [Theory]
    [MemberData(nameof(HostileZip64Cases))]
    public async Task HostileZip64FieldsAreRejectedOrListedSanely(string fields)
    {
        ulong? total = null, dirSize = null, dirOffset = null, record = null;
        ulong entry = 5_000_000_000, compressed = 4_900_000_000;
        long fileSize = Zip64().Length;
        foreach (var pair in fields.Split(','))
        {
            var (key, text) = (pair.Split('=')[0], pair.Split('=')[1]);
            ulong value = text switch
            {
                "max" => ulong.MaxValue,
                "longmax" => long.MaxValue,
                "longmax+1" => (ulong)long.MaxValue + 1,
                "longmax-10" => long.MaxValue - 10,
                "filesize" => (ulong)fileSize,
                "filesize+1000" => (ulong)fileSize + 1000,
                _ => ulong.Parse(text),
            };
            switch (key)
            {
                case "total": total = value; break;
                case "dirsize": dirSize = value; break;
                case "diroffset": dirOffset = value; break;
                case "record": record = value; break;
                case "entry": entry = value; break;
                case "compressed": compressed = value; break;
            }
        }
        var listing = await List(Zip64(total, dirSize, dirOffset, record, entry, compressed));
        if (listing.CanPreview)
        {
            // Only possible when the bad number was one Haul ignores (a ZIP64 record offset it can re-find, or an
            // offset it re-derives like for self-extracting archives): then the listing must be the real one.
            Assert.DoesNotContain(fields, new[] { "total=", "dirsize=", "entry=", "compressed=" });
            Assert.Equal(5_000_000_000, Assert.Single(listing.Entries).Size);
        }
        else
        {
            Assert.False(string.IsNullOrEmpty(listing.Problem));
        }
    }

    [Fact]
    public async Task NegativeOrHugeEntrySizesAreDamaged()
    {
        await AssertNotPreviewable(Zip64(entrySize: ulong.MaxValue));
        await AssertNotPreviewable(Zip64(entryCompressed: (ulong)long.MaxValue + 5));
        // Impossible NTFS times are ignored, not thrown.
        var listing = await List(Zip64(ntfsTime: ulong.MaxValue - 1));
        Assert.True(listing.CanPreview, listing.Problem);
        listing = await List(Zip64(ntfsTime: (ulong)long.MaxValue - 1));
        Assert.True(listing.CanPreview, listing.Problem);
    }

    [Fact]
    public async Task PlainEndRecordsPointingOutsideTheFile()
    {
        var body = new byte[300];
        await AssertNotPreviewable(PlainEnd(body, 1, uint.MaxValue - 1, 0));            // directory bigger than the file
        await AssertNotPreviewable(PlainEnd(body, 1, 301, 0));                          // just bigger than what precedes the end
        await AssertNotPreviewable(PlainEnd(body, 0xFFFE, 100, 200));                   // more entries than fit in 100 bytes
        await AssertNotPreviewable(PlainEnd(body, 1, 100, uint.MaxValue - 1));          // offset beyond the file, garbage there
        await AssertNotPreviewable(PlainEnd(body, 1, 46, 280));                         // directory overlapping the end record
        await AssertNotPreviewable(PlainEnd([], 1, 0, 0, commentLength: 0xFFFF));        // comment longer than the file
        await AssertNotPreviewable(PlainEnd([], 0xFFFF, 0xFFFFFFFF, 0xFFFFFFFF));       // asks for ZIP64, has no locator
        // Empty archive: fine.
        var empty = await List(PlainEnd([], 0, 0, 0));
        Assert.True(empty.CanPreview, empty.Problem);
        Assert.Empty(empty.Entries);
    }

    [Fact]
    public async Task OverlappingZip64RecordAndLocator()
    {
        // The locator says the ZIP64 record starts 10 bytes before itself (overlapping it).
        var file = Zip64();
        long locator = file.Length - 22 - 20;
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan((int)locator + 8), (ulong)(locator - 10));
        var listing = await List(file);
        // Haul looks for the record where it must be (right before the locator) and finds the real one.
        Assert.True(listing.CanPreview, listing.Problem);

        // A tiny file that is nothing but a locator and an end record.
        var tiny = file[^42..];
        await AssertNotPreviewable(tiny);
    }

    [Fact]
    public async Task RandomlyDamagedArchivesNeverThrow()
    {
        var random = new Random(20261215);
        byte[][] seeds = [RealZip(5, "comment"), RealZip(40), Zip64(), Zip64(ntfsTime: 133_000_000_000_000_000)];
        int listed = 0, refused = 0;
        for (int round = 0; round < 6000; round++)
        {
            var seed = seeds[round % seeds.Length];
            var file = (byte[])seed.Clone();
            switch (random.Next(4))
            {
                case 0: // flip bytes near the end (where every number Haul reads lives)
                    for (int i = random.Next(1, 8); i > 0; i--)
                        file[Math.Max(0, file.Length - 1 - random.Next(Math.Min(file.Length, 400)))] = (byte)random.Next(256);
                    break;
                case 1: // set a 2/4/8-byte field to an extreme value
                    int width = new[] { 2, 4, 8 }[random.Next(3)];
                    int at = Math.Max(0, file.Length - width - random.Next(Math.Min(file.Length - width, 400)));
                    byte fill = random.Next(3) switch { 0 => 0xFF, 1 => 0x00, _ => 0x7F };
                    file.AsSpan(at, width).Fill(fill);
                    if (fill == 0x7F) file[at] = 0xFF; // little-endian long.MaxValue
                    break;
                case 2: // cut the file
                    file = file[..random.Next(0, file.Length)];
                    break;
                default: // random bytes before a kept end
                    int keep = random.Next(22, Math.Min(file.Length, 200));
                    var front = new byte[random.Next(0, 500)];
                    random.NextBytes(front);
                    file = [.. front, .. file[^keep..]];
                    break;
            }
            ZipListing listing;
            try
            {
                listing = await List(file, maxDirectoryBytes: 1 << 16);
            }
            catch (Exception e)
            {
                Assert.Fail($"round {round}: {e.GetType().Name}: {e.Message}");
                return;
            }
            if (listing.CanPreview)
            {
                listed++;
                Assert.All(listing.Entries, entry => { Assert.True(entry.Size >= 0); Assert.True(entry.CompressedSize >= 0); });
            }
            else
            {
                refused++;
                Assert.False(string.IsNullOrEmpty(listing.Problem));
            }
        }
        Assert.True(listed > 0 && refused > 0, $"listed {listed}, refused {refused}");
    }

    [Fact]
    public async Task RandomBytesWithPlantedSignaturesNeverThrow()
    {
        var random = new Random(7);
        for (int round = 0; round < 3000; round++)
        {
            var file = new byte[random.Next(0, 2000)];
            random.NextBytes(file);
            foreach (uint signature in new uint[] { 0x06054b50, 0x07064b50, 0x06064b50, 0x02014b50 })
                for (int n = random.Next(0, 4); n > 0 && file.Length >= 4; n--)
                    BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(random.Next(file.Length - 3)), signature);
            try
            {
                var listing = await List(file, maxDirectoryBytes: 1 << 16);
                if (listing.CanPreview) Assert.All(listing.Entries, entry => Assert.True(entry.Size >= 0 && entry.CompressedSize >= 0));
            }
            catch (Exception e)
            {
                Assert.Fail($"round {round}: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
