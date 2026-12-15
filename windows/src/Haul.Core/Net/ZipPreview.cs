using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Haul.Core.Net;

namespace Haul.Core;

/// <summary>One file or folder inside a ZIP archive.</summary>
/// <param name="Modified">Local time from the archive (DOS time, or the exact time from an NTFS / Unix extra field).</param>
public sealed record ZipEntry(string Name, long Size, long CompressedSize, DateTime? Modified, bool IsFolder, bool IsEncrypted);

/// <summary>What <see cref="ZipPreview.ListAsync"/> found. When <see cref="CanPreview"/> is false, <see cref="Problem"/> says why.</summary>
public sealed record ZipListing(bool CanPreview, string? Problem, long? FileSize, IReadOnlyList<ZipEntry> Entries, string Comment)
{
    internal static ZipListing Fail(string problem, long? size = null) => new(false, problem, size, [], "");
}

/// <summary>
/// IDM's "preview ZIP contents" before downloading: reads only the end of the archive with range requests
/// (the last ≤ 64 KB for the end-of-central-directory record, then the central directory, at most 4 MB) and lists
/// what's inside. Works for http, https, ftp and ftps links, ZIP64, archive comments and self-extracting archives
/// (data in front). Servers that can't send part of a file give a "can't preview" result, not an exception.
/// </summary>
public static class ZipPreview
{
    public const int MaxDirectoryBytes = 4 << 20;
    const int EocdSize = 22;
    const int Zip64LocatorSize = 20;
    const int Zip64EocdSize = 56;
    const uint EocdSignature = 0x06054b50, Zip64LocatorSignature = 0x07064b50, Zip64EocdSignature = 0x06064b50, CentralSignature = 0x02014b50;

    static ZipPreview()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch (Exception) { }
    }

    /// <summary>
    /// Lists the archive at <paramref name="url"/>. Throws <see cref="HaulException"/> only for network errors and
    /// server answers like 404 (the same as a probe would); "not a ZIP", "no partial downloads" etc. come back as
    /// <see cref="ZipListing.Problem"/>. <paramref name="credential"/>: a login for this download only.
    /// </summary>
    public static Task<ZipListing> ListAsync(Uri url, IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default, NetworkCredential? credential = null) =>
        ListAsync(url, headers, cancellationToken, credential, MaxDirectoryBytes);

    internal static async Task<ZipListing> ListAsync(Uri url, IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken, NetworkCredential? credential, int maxDirectoryBytes)
    {
        headers ??= new Dictionary<string, string>();
        var timeout = TimeSpan.FromSeconds(30);
        var info = await Prober.ProbeAsync(url, headers, timeout, credential, cancellationToken).ConfigureAwait(false);
        if (info.Size is not { } size) return ZipListing.Fail("The server doesn't say how big the file is, so its contents can't be listed before downloading.");
        if (!info.AcceptsRanges) return ZipListing.Fail("The server can't send part of the file, so its contents can't be listed before downloading.", size);
        if (size < EocdSize) return ZipListing.Fail("This is not a ZIP archive.", size);

        await using var reader = Http.IsFtp(url)
            ? (RangeReader)new FtpRangeReader(url, timeout, credential)
            : new HttpRangeReader(url, info, headers, timeout, credential);
        try
        {
            return await ListAsync(reader, size, maxDirectoryBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (RangeRefusedException)
        {
            return ZipListing.Fail("The server stopped sending parts of the file (or the file changed), so its contents can't be listed.", size);
        }
    }

    internal static async Task<ZipListing> ListAsync(RangeReader reader, long size, int maxDirectoryBytes, CancellationToken ct)
    {
        int tailLength = (int)Math.Min(size, EocdSize + 0xFFFF + Zip64LocatorSize);
        long tailStart = size - tailLength;
        byte[] tail = await reader.ReadAsync(tailStart, tailLength, ct).ConfigureAwait(false);

        int eocd = FindEocd(tail);
        if (eocd < 0) return ZipListing.Fail("This is not a ZIP archive (or it is damaged).", size);
        var e = tail.AsSpan(eocd);
        ushort disk = U16(e, 4), directoryDisk = U16(e, 6);
        long total = U16(e, 10);
        long directorySize = U32(e, 12), directoryOffset = U32(e, 16);
        int commentLength = U16(e, 20);
        string comment = DecodeName(e.Slice(EocdSize, Math.Min(commentLength, e.Length - EocdSize)), utf8: false);
        long eocdAbsolute = tailStart + eocd;
        long directoryEnd = eocdAbsolute;

        // ZIP64: the locator sits right before the end record and points at the ZIP64 end record.
        bool needs64 = total == 0xFFFF || directorySize == 0xFFFFFFFF || directoryOffset == 0xFFFFFFFF;
        byte[]? locator = eocd >= Zip64LocatorSize ? tail[(eocd - Zip64LocatorSize)..eocd]
            : eocdAbsolute >= Zip64LocatorSize ? await reader.ReadAsync(eocdAbsolute - Zip64LocatorSize, Zip64LocatorSize, ct).ConfigureAwait(false)
            : null;
        if (locator is not null && U32(locator, 0) == Zip64LocatorSignature)
        {
            long recordOffset = (long)U64(locator, 8);
            long locatorAbsolute = eocdAbsolute - Zip64LocatorSize;
            // Self-extracting archives: offsets can be relative to the ZIP part; the record ends at the locator.
            if (recordOffset + Zip64EocdSize > locatorAbsolute || recordOffset < 0) recordOffset = locatorAbsolute - Zip64EocdSize;
            if (recordOffset < 0) return ZipListing.Fail("This ZIP archive is damaged.", size);
            byte[] record = await Slice(reader, tail, tailStart, recordOffset, Zip64EocdSize, ct).ConfigureAwait(false);
            if (U32(record, 0) != Zip64EocdSignature)
            {
                long fixedOffset = locatorAbsolute - Zip64EocdSize;
                record = await Slice(reader, tail, tailStart, fixedOffset, Zip64EocdSize, ct).ConfigureAwait(false);
                if (U32(record, 0) != Zip64EocdSignature) return ZipListing.Fail("This ZIP64 archive is damaged.", size);
                recordOffset = fixedOffset;
            }
            disk = (ushort)Math.Min(U32(record, 16), ushort.MaxValue);
            directoryDisk = (ushort)Math.Min(U32(record, 20), ushort.MaxValue);
            total = (long)U64(record, 32);
            directorySize = (long)U64(record, 40);
            directoryOffset = (long)U64(record, 48);
            directoryEnd = recordOffset;
        }
        else if (needs64)
        {
            return ZipListing.Fail("This ZIP64 archive is damaged (its end record is missing).", size);
        }

        if (disk != 0 || directoryDisk != 0)
            return ZipListing.Fail("This is one part of a split archive (.z01, .z02…); its contents can't be listed on their own.", size);
        if (directorySize > maxDirectoryBytes)
            return ZipListing.Fail($"This archive lists too many files to preview ({Format.Bytes(directorySize)} of file names).", size);
        if (directorySize < 0 || directorySize > directoryEnd) return ZipListing.Fail("This ZIP archive is damaged.", size);
        // Data in front of the archive (self-extracting .exe): the directory ends where the end record starts.
        long shift = directoryEnd - (directoryOffset + directorySize);
        if (shift != 0) directoryOffset = directoryEnd - directorySize;
        if (directoryOffset < 0) return ZipListing.Fail("This ZIP archive is damaged.", size);

        byte[] directory = directorySize == 0 ? []
            : await Slice(reader, tail, tailStart, directoryOffset, (int)directorySize, ct).ConfigureAwait(false);
        var entries = ParseDirectory(directory, total);
        if (entries is null) return ZipListing.Fail("This ZIP archive is damaged (its list of files can't be read).", size);
        return new ZipListing(true, null, size, entries, comment);
    }

    static async Task<byte[]> Slice(RangeReader reader, byte[] tail, long tailStart, long offset, int count, CancellationToken ct)
    {
        if (offset >= tailStart && offset + count <= tailStart + tail.Length)
            return tail.AsSpan((int)(offset - tailStart), count).ToArray();
        return await reader.ReadAsync(offset, count, ct).ConfigureAwait(false);
    }

    /// <summary>The end record nearest the end whose comment reaches exactly to the end (else the last plausible one).</summary>
    internal static int FindEocd(byte[] tail)
    {
        int loose = -1;
        for (int i = tail.Length - EocdSize; i >= 0; i--)
        {
            if (U32(tail, i) != EocdSignature) continue;
            int end = i + EocdSize + U16(tail, i + 20);
            if (end == tail.Length) return i;
            if (end <= tail.Length && loose < 0) loose = i;
        }
        return loose;
    }

    internal static List<ZipEntry>? ParseDirectory(ReadOnlySpan<byte> d, long expected)
    {
        var entries = new List<ZipEntry>((int)Math.Min(expected, 100_000));
        int p = 0;
        while (p + 46 <= d.Length && entries.Count < expected)
        {
            if (U32(d, p) != CentralSignature) return entries.Count > 0 ? entries : null;
            ushort flags = U16(d, p + 8);
            ushort time = U16(d, p + 12), date = U16(d, p + 14);
            long compressed = U32(d, p + 20), size = U32(d, p + 24);
            int nameLength = U16(d, p + 28), extraLength = U16(d, p + 30), commentLength = U16(d, p + 32);
            uint external = U32(d, p + 38);
            int next = p + 46 + nameLength + extraLength + commentLength;
            if (next > d.Length) return entries.Count > 0 ? entries : null;
            var nameBytes = d.Slice(p + 46, nameLength);
            var extra = d.Slice(p + 46 + nameLength, extraLength);
            string name = DecodeName(nameBytes, (flags & 0x0800) != 0);
            DateTime? modified = DosTime(date, time);

            for (int x = 0; x + 4 <= extra.Length;)
            {
                ushort id = U16(extra, x), length = U16(extra, x + 2);
                var data = extra.Slice(x + 4, Math.Min(length, extra.Length - x - 4));
                switch (id)
                {
                    case 0x0001: // ZIP64: the 64-bit values for the fields that were 0xFFFFFFFF, in order
                        int at = 0;
                        if (size == 0xFFFFFFFF && at + 8 <= data.Length) { size = (long)U64(data, at); at += 8; }
                        if (compressed == 0xFFFFFFFF && at + 8 <= data.Length) { compressed = (long)U64(data, at); at += 8; }
                        break;
                    case 0x000a when data.Length >= 32 && U16(data, 4) == 1 && U16(data, 6) >= 24: // NTFS times
                        long fileTime = (long)U64(data, 8);
                        if (fileTime > 0 && fileTime < DateTime.MaxValue.ToFileTime()) modified = DateTime.FromFileTime(fileTime);
                        break;
                    case 0x5455 when data.Length >= 5 && (data[0] & 1) != 0: // Unix time
                        modified = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt32LittleEndian(data[1..])).LocalDateTime;
                        break;
                    case 0x7075 when data.Length > 5 && data[0] == 1: // Info-ZIP Unicode path
                        name = Encoding.UTF8.GetString(data[5..]);
                        break;
                }
                x += 4 + length;
            }

            bool folder = name.EndsWith('/') || name.EndsWith('\\') || (external & 0x10) != 0 && size == 0;
            entries.Add(new ZipEntry(name, size, compressed, modified, folder, (flags & 1) != 0));
            p = next;
        }
        return entries;
    }

    /// <summary>UTF-8 when flagged, or when the bytes are valid UTF-8 (many tools write UTF-8 without the flag, and the
    /// archive comment has no flag at all); otherwise the old DOS code page 437.</summary>
    static string DecodeName(ReadOnlySpan<byte> bytes, bool utf8)
    {
        if (utf8 || System.Text.Unicode.Utf8.IsValid(bytes)) return Encoding.UTF8.GetString(bytes);
        try { return Encoding.GetEncoding(437).GetString(bytes); }
        catch (Exception) { return Encoding.Latin1.GetString(bytes); }
    }

    static DateTime? DosTime(ushort date, ushort time)
    {
        int day = date & 0x1F, month = (date >> 5) & 0x0F, year = 1980 + (date >> 9);
        int second = (time & 0x1F) * 2, minute = (time >> 5) & 0x3F, hour = time >> 11;
        if (day == 0 || month is 0 or > 12 || hour > 23 || minute > 59 || second > 59 || day > DateTime.DaysInMonth(year, month)) return null;
        return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
    }

    static ushort U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    static ulong U64(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b[at..]);

    // MARK: Reading parts of the file

    internal sealed class RangeRefusedException : Exception;

    internal abstract class RangeReader : IAsyncDisposable
    {
        public abstract Task<byte[]> ReadAsync(long offset, int count, CancellationToken ct);
        public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class HttpRangeReader(Uri url, RemoteInfo info, IReadOnlyDictionary<string, string> headers, TimeSpan timeout,
        NetworkCredential? credential) : RangeReader
    {
        readonly HttpClient _client = Http.CreateClient(timeout, credential, url);

        public override async Task<byte[]> ReadAsync(long offset, int count, CancellationToken ct)
        {
            using var request = Http.Request(info.FinalUrl, Http.HeadersFor(url, info.FinalUrl, headers));
            request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
            if (info.IfRangeValidator is { } validator) request.Headers.TryAddWithoutValidation("If-Range", validator);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status == 200) throw new RangeRefusedException();
                if (status != 206) throw HaulException.BadStatus(status);
                if (Http.ParseContentRangeStart(Http.ContentRange(response)) != offset) throw new RangeRefusedException();
                var buffer = new byte[count];
                await using var body = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                try { await body.ReadExactlyAsync(buffer, cts.Token).ConfigureAwait(false); }
                catch (EndOfStreamException) { throw HaulException.PrematureEnd(); }
                return buffer;
            }
            catch (Exception e) when (e is not (HaulException or RangeRefusedException) && !ct.IsCancellationRequested)
            {
                throw Http.NetworkError(e);
            }
        }

        public override ValueTask DisposeAsync()
        {
            _client.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    sealed class FtpRangeReader(Uri url, TimeSpan timeout, NetworkCredential? credential) : RangeReader
    {
        FtpSession? _session;

        public override async Task<byte[]> ReadAsync(long offset, int count, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                if (_session is null || _session.Broken)
                {
                    _session?.Dispose();
                    _session = await FtpSession.OpenAsync(url, timeout, cts.Token, credential).ConfigureAwait(false);
                }
                var data = await _session.RetrieveAsync(FtpSession.PathOf(url), offset, cts.Token).ConfigureAwait(false);
                var buffer = new byte[count];
                try { await data.ReadExactlyAsync(buffer, cts.Token).ConfigureAwait(false); }
                catch (EndOfStreamException) { throw HaulException.PrematureEnd(); }
                // Usually the rest of the file is exactly what was asked for; otherwise stop the transfer.
                int more = await data.ReadAsync(new byte[1], cts.Token).ConfigureAwait(false);
                if (more == 0) await _session.FinishTransferAsync(cts.Token).ConfigureAwait(false);
                else await _session.AbortTransferAsync().ConfigureAwait(false);
                return buffer;
            }
            catch (Exception e) when (e is not HaulException && !ct.IsCancellationRequested)
            {
                _session?.Dispose();
                throw FtpProber.Error(e);
            }
        }

        public override async ValueTask DisposeAsync()
        {
            if (_session is not null) await _session.QuitAsync().ConfigureAwait(false);
        }
    }
}
