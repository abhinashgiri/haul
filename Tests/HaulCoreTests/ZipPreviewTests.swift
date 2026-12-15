import Foundation
import Testing
@testable import HaulCore

/// Ports of the Windows NetTestsZip, NetTestsZipFuzz and ZipTotalsDontOverflow. Archives are built in memory and read
/// through an in-memory ranged reader (a read outside the file fails the test, like a server's 416).
struct ZipPreviewTests {
    struct OutsideFile: Error, CustomStringConvertible { var description: String }

    /// The file in memory; records every read.
    final class MemoryReader: RangedReader, @unchecked Sendable {
        let file: [UInt8]
        private let lock = NSLock()
        private var _reads: [(Int64, Int)] = []
        var reads: [(Int64, Int)] { lock.lock(); defer { lock.unlock() }; return _reads }
        init(_ file: [UInt8]) { self.file = file }
        private func record(_ offset: Int64, _ count: Int) { lock.lock(); _reads.append((offset, count)); lock.unlock() }
        func read(offset: Int64, count: Int) async throws -> Data {
            record(offset, count)
            if offset < 0 || count < 0 || offset > Int64(file.count) || Int64(count) > Int64(file.count) - offset {
                throw OutsideFile(description: "read \(offset)+\(count) of a \(file.count)-byte file")
            }
            return Data(file[Int(offset)..<Int(offset) + count])
        }
    }

    /// A reader for a server that stops honouring ranges.
    struct RefusingReader: RangedReader {
        func read(offset: Int64, count: Int) async throws -> Data { throw ZipRangeRefused() }
    }

    static let utc = TimeZone(identifier: "UTC")!

    static func list(_ file: [UInt8], max: Int = ZipPreview.maxDirectoryBytes) async throws -> ZipListing {
        try await ZipPreview.list(reader: MemoryReader(file), size: Int64(file.count), maxDirectoryBytes: max, timeZone: utc)
    }

    static func expectNotPreviewable(_ file: [UInt8]) async throws {
        let listing = try await list(file)
        #expect(!listing.canPreview, "hostile archive was listed")
        #expect(!(listing.problem ?? "").isEmpty)
        #expect(listing.entries.isEmpty)
    }

    // MARK: Building archives

    final class Writer {
        var o: [UInt8] = []
        func u16(_ v: Int) { o += [UInt8(v & 0xFF), UInt8((v >> 8) & 0xFF)] }
        func u32(_ v: UInt32) { for i in 0..<4 { o.append(UInt8((v >> (8 * UInt32(i))) & 0xFF)) } }
        func u64(_ v: UInt64) { for i in 0..<8 { o.append(UInt8((v >> (8 * UInt64(i))) & 0xFF)) } }
        func bytes(_ b: [UInt8]) { o += b }
    }

    struct Item {
        var name: String
        var data: [UInt8] = []
        var dosDate = 0, dosTime = 0
    }

    /// A stored (uncompressed) ZIP like ZipArchive writes; ZIP64 end records when there are more than 65,534 entries.
    static func makeZip(_ items: [Item], comment: String = "", prefix: [UInt8] = []) -> [UInt8] {
        let w = Writer()
        w.bytes(prefix)
        var offsets: [Int] = []
        for item in items {
            offsets.append(w.o.count - prefix.count)
            let name = Array(item.name.utf8)
            w.u32(0x04034b50); w.u16(20); w.u16(0x0800); w.u16(0); w.u16(item.dosTime); w.u16(item.dosDate)
            w.u32(0); w.u32(UInt32(item.data.count)); w.u32(UInt32(item.data.count)); w.u16(name.count); w.u16(0)
            w.bytes(name); w.bytes(item.data)
        }
        let directoryStart = w.o.count - prefix.count
        for (i, item) in items.enumerated() {
            let name = Array(item.name.utf8)
            let folder = item.name.hasSuffix("/")
            w.u32(0x02014b50); w.u16(20); w.u16(20); w.u16(0x0800); w.u16(0); w.u16(item.dosTime); w.u16(item.dosDate)
            w.u32(0); w.u32(UInt32(item.data.count)); w.u32(UInt32(item.data.count)); w.u16(name.count); w.u16(0); w.u16(0)
            w.u16(0); w.u16(0); w.u32(folder ? 0x10 : 0); w.u32(UInt32(offsets[i]))
            w.bytes(name)
        }
        let directorySize = w.o.count - prefix.count - directoryStart
        let commentBytes = Array(comment.utf8)
        if items.count >= 0xFFFF {
            let zip64Start = w.o.count - prefix.count
            w.u32(0x06064b50); w.u64(44); w.u16(45); w.u16(45); w.u32(0); w.u32(0)
            w.u64(UInt64(items.count)); w.u64(UInt64(items.count)); w.u64(UInt64(directorySize)); w.u64(UInt64(directoryStart))
            w.u32(0x07064b50); w.u32(0); w.u64(UInt64(zip64Start)); w.u32(1)
            w.u32(0x06054b50); w.u16(0); w.u16(0); w.u16(0xFFFF); w.u16(0xFFFF); w.u32(0xFFFFFFFF); w.u32(0xFFFFFFFF)
        } else {
            w.u32(0x06054b50); w.u16(0); w.u16(0); w.u16(items.count); w.u16(items.count)
            w.u32(UInt32(directorySize)); w.u32(UInt32(directoryStart))
        }
        w.u16(commentBytes.count); w.bytes(commentBytes)
        return w.o
    }

    /// A ZIP64 archive with one entry where every number can be set to anything (data left out: never read).
    static func zip64(total: UInt64? = nil, directorySize: UInt64? = nil, directoryOffset: UInt64? = nil, recordOffset: UInt64? = nil,
                      entrySize: UInt64 = 5_000_000_000, entryCompressed: UInt64 = 4_900_000_000, ntfsTime: UInt64 = 0,
                      name: String = "movie.mkv") -> [UInt8] {
        let w = Writer()
        w.bytes([UInt8](repeating: 0, count: 64))
        let directoryStart = w.o.count
        let nameBytes = Array(name.utf8)
        let extra = 20 + (ntfsTime != 0 ? 36 : 0)
        w.u32(0x02014b50); w.u16(45); w.u16(45); w.u16(0x0800); w.u16(0); w.u16(0); w.u16(0x5821); w.u32(0)
        w.u32(0xFFFFFFFF); w.u32(0xFFFFFFFF); w.u16(nameBytes.count); w.u16(extra); w.u16(0); w.u16(0); w.u16(0); w.u32(0); w.u32(0)
        w.bytes(nameBytes)
        w.u16(1); w.u16(16); w.u64(entrySize); w.u64(entryCompressed)
        if ntfsTime != 0 { w.u16(0x000a); w.u16(32); w.u32(0); w.u16(1); w.u16(24); w.u64(ntfsTime); w.u64(ntfsTime); w.u64(ntfsTime) }
        let size = w.o.count - directoryStart
        let zip64Start = w.o.count
        w.u32(0x06064b50); w.u64(44); w.u16(45); w.u16(45); w.u32(0); w.u32(0); w.u64(total ?? 1); w.u64(total ?? 1)
        w.u64(directorySize ?? UInt64(size)); w.u64(directoryOffset ?? UInt64(directoryStart))
        w.u32(0x07064b50); w.u32(0); w.u64(recordOffset ?? UInt64(zip64Start)); w.u32(1)
        w.u32(0x06054b50); w.u16(0); w.u16(0); w.u16(0xFFFF); w.u16(0xFFFF); w.u32(0xFFFFFFFF); w.u32(0xFFFFFFFF); w.u16(0)
        return w.o
    }

    /// A plain end record with the given fields after `body`.
    static func plainEnd(_ body: [UInt8], total: Int, directorySize: UInt32, directoryOffset: UInt32, commentLength: Int = 0) -> [UInt8] {
        let w = Writer()
        w.bytes(body)
        w.u32(0x06054b50); w.u16(0); w.u16(0); w.u16(total); w.u16(total); w.u32(directorySize); w.u32(directoryOffset); w.u16(commentLength)
        return w.o
    }

    static func realZip(_ files: Int, comment: String = "") -> [UInt8] {
        makeZip((0..<files).map { Item(name: "dir/file\($0).txt", data: [UInt8](repeating: 97, count: $0 * 10)) }, comment: comment)
    }

    // MARK: NetTestsZip

    @Test func listsFilesFoldersSizesDatesAndComment() async throws {
        var big = [UInt8](repeating: 0, count: 3_000_000)
        var g = SystemRandomNumberGenerator()
        for i in stride(from: 0, to: big.count, by: 8) { big[i] = UInt8.random(in: 0...255, using: &g) }
        // 2024-05-06 07:08:10 as a DOS date/time.
        let dosDate = ((2024 - 1980) << 9) | (5 << 5) | 6, dosTime = (7 << 11) | (8 << 5) | 5
        let file = Self.makeZip([
            Item(name: "docs/"),
            Item(name: "docs/readme.txt", data: [UInt8](repeating: 120, count: 10_000), dosDate: dosDate, dosTime: dosTime),
            Item(name: "Ünïcødé файл.txt", data: [1, 2, 3]),
            Item(name: "big.bin", data: big),
        ], comment: "Release 1.2 — notes")
        let reader = MemoryReader(file)
        let listing = try await ZipPreview.list(reader: reader, size: Int64(file.count), acceptsRanges: true, timeZone: Self.utc)
        #expect(listing.canPreview, "\(listing.problem ?? "")")
        #expect(listing.comment == "Release 1.2 — notes")
        #expect(listing.entries.map(\.name) == ["docs/", "docs/readme.txt", "Ünïcødé файл.txt", "big.bin"])
        #expect(listing.entries[0].isFolder)
        #expect(!listing.entries[1].isFolder)
        #expect(listing.entries[1].size == 10_000)
        #expect(listing.entries[1].modified == Date(timeIntervalSince1970: 1_714_979_290))   // 2024-05-06 07:08:10 UTC
        #expect(listing.entries[3].size == 3_000_000)
        #expect(listing.fileSize == Int64(file.count))
        // Only the end of the 3 MB archive was read: one small range near the end.
        #expect(reader.reads.count == 1)
        #expect(reader.reads[0].0 > 2_900_000)
    }

    @Test func longCommentAndSelfExtractingArchive() async throws {
        let prefix = (0..<70_000).map { UInt8(truncatingIfNeeded: $0 &* 2654435761 >> 7) }   // like the .exe of a self-extracting archive
        let comment = String(repeating: "c", count: 60_000)
        let file = Self.makeZip([Item(name: "setup.ini", data: [1]), Item(name: "app/app.dll", data: [UInt8](repeating: 0, count: 5000))],
                                comment: comment, prefix: prefix)
        let listing = try await Self.list(file)
        #expect(listing.canPreview, "\(listing.problem ?? "")")
        #expect(listing.comment == comment)
        #expect(listing.entries.map(\.name) == ["setup.ini", "app/app.dll"])
    }

    @Test func zip64WithManyEntries() async throws {
        let file = Self.makeZip((0..<70_000).map { Item(name: "f\($0)") })
        let listing = try await Self.list(file)
        #expect(listing.canPreview, "\(listing.problem ?? "")")
        #expect(listing.entries.count == 70_000)
        #expect(listing.entries.last?.name == "f69999")
        // A directory bigger than the cap gives a clear answer instead of downloading megabytes.
        let small = try await Self.list(file, max: 100_000)
        #expect(!small.canPreview)
        #expect(small.problem?.contains("too many files") == true)
    }

    @Test func zip64WithHugeFiles() async throws {
        let listing = try await Self.list(Self.zip64())
        #expect(listing.canPreview, "\(listing.problem ?? "")")
        #expect(listing.entries.count == 1)
        #expect(listing.entries.first?.name == "movie.mkv")
        #expect(listing.entries.first?.size == 5_000_000_000)
        #expect(listing.entries.first?.compressedSize == 4_900_000_000)
    }

    @Test func notAZipAndServersWithoutRanges() async throws {
        let plain = (0..<100_000).map { UInt8(truncatingIfNeeded: $0 &* 7) }
        let notZip = try await Self.list(plain)
        #expect(!notZip.canPreview)
        #expect(notZip.problem?.contains("not a ZIP") == true)

        let zip = Self.makeZip([Item(name: "x.txt", data: [1, 2])])
        let refused = try await ZipPreview.list(reader: MemoryReader(zip), size: Int64(zip.count), acceptsRanges: false)
        #expect(!refused.canPreview)
        #expect(refused.problem?.contains("can't send part of the file") == true)
        let unknown = try await ZipPreview.list(reader: MemoryReader(zip), size: nil, acceptsRanges: true)
        #expect(unknown.problem?.contains("how big") == true)
        let stopped = try await ZipPreview.list(reader: RefusingReader(), size: Int64(zip.count), acceptsRanges: true)
        #expect(!stopped.canPreview)
        #expect(stopped.problem?.contains("stopped sending parts") == true)
    }

    // MARK: NetTestsZipFuzz

    @Test func handmadeZip64IsFine() async throws {
        let listing = try await Self.list(Self.zip64())
        #expect(listing.canPreview)
        #expect(listing.entries.map(\.size) == [5_000_000_000])
    }

    @Test(arguments: [
        "total=max", "total=longmax+1", "total=longmax", "total=1000",
        "dirsize=max", "dirsize=longmax", "dirsize=longmax+1", "dirsize=filesize", "dirsize=filesize+1000",
        "dirsize=max,diroffset=max", "diroffset=max,dirsize=0,total=1",
        "record=max", "record=longmax", "record=longmax-10", "record=longmax+1", "record=filesize", "record=0",
        "entry=max", "entry=longmax+1", "compressed=max",
    ])
    func hostileZip64FieldsAreRejectedOrListedSanely(fields: String) async throws {
        var total: UInt64?, dirSize: UInt64?, dirOffset: UInt64?, record: UInt64?
        var entry: UInt64 = 5_000_000_000, compressed: UInt64 = 4_900_000_000
        let fileSize = UInt64(Self.zip64().count)
        for pair in fields.split(separator: ",") {
            let kv = pair.split(separator: "=").map(String.init)
            let value: UInt64
            switch kv[1] {
            case "max": value = .max
            case "longmax": value = UInt64(Int64.max)
            case "longmax+1": value = UInt64(Int64.max) + 1
            case "longmax-10": value = UInt64(Int64.max) - 10
            case "filesize": value = fileSize
            case "filesize+1000": value = fileSize + 1000
            default: value = UInt64(kv[1])!
            }
            switch kv[0] {
            case "total": total = value
            case "dirsize": dirSize = value
            case "diroffset": dirOffset = value
            case "record": record = value
            case "entry": entry = value
            default: compressed = value
            }
        }
        let listing = try await Self.list(Self.zip64(total: total, directorySize: dirSize, directoryOffset: dirOffset,
                                                     recordOffset: record, entrySize: entry, entryCompressed: compressed))
        if listing.canPreview {
            for bad in ["total=", "dirsize=", "entry=", "compressed="] { #expect(!fields.contains(bad)) }
            #expect(listing.entries.map(\.size) == [5_000_000_000])
        } else {
            #expect(!(listing.problem ?? "").isEmpty)
        }
    }

    @Test func negativeOrHugeEntrySizesAreDamaged() async throws {
        try await Self.expectNotPreviewable(Self.zip64(entrySize: .max))
        try await Self.expectNotPreviewable(Self.zip64(entryCompressed: UInt64(Int64.max) + 5))
        // Impossible NTFS times are ignored, not thrown.
        #expect(try await Self.list(Self.zip64(ntfsTime: .max - 1)).canPreview)
        #expect(try await Self.list(Self.zip64(ntfsTime: UInt64(Int64.max) - 1)).canPreview)
        // A real NTFS time is used: 2022-06-23 15:06:40 UTC.
        let dated = try await Self.list(Self.zip64(ntfsTime: 133_000_000_000_000_000))
        #expect(dated.entries.first?.modified == Date(timeIntervalSince1970: 1_655_526_400))
    }

    @Test func plainEndRecordsPointingOutsideTheFile() async throws {
        let body = [UInt8](repeating: 0, count: 300)
        try await Self.expectNotPreviewable(Self.plainEnd(body, total: 1, directorySize: .max - 1, directoryOffset: 0))
        try await Self.expectNotPreviewable(Self.plainEnd(body, total: 1, directorySize: 301, directoryOffset: 0))
        try await Self.expectNotPreviewable(Self.plainEnd(body, total: 0xFFFE, directorySize: 100, directoryOffset: 200))
        try await Self.expectNotPreviewable(Self.plainEnd(body, total: 1, directorySize: 100, directoryOffset: .max - 1))
        try await Self.expectNotPreviewable(Self.plainEnd(body, total: 1, directorySize: 46, directoryOffset: 280))
        try await Self.expectNotPreviewable(Self.plainEnd([], total: 1, directorySize: 0, directoryOffset: 0, commentLength: 0xFFFF))
        try await Self.expectNotPreviewable(Self.plainEnd([], total: 0xFFFF, directorySize: 0xFFFFFFFF, directoryOffset: 0xFFFFFFFF))
        let empty = try await Self.list(Self.plainEnd([], total: 0, directorySize: 0, directoryOffset: 0))
        #expect(empty.canPreview)
        #expect(empty.entries.isEmpty)
    }

    @Test func overlappingZip64RecordAndLocator() async throws {
        var file = Self.zip64()
        let locator = file.count - 22 - 20
        let bad = UInt64(locator - 10)
        for i in 0..<8 { file[locator + 8 + i] = UInt8((bad >> (8 * UInt64(i))) & 0xFF) }
        #expect(try await Self.list(file).canPreview)
        try await Self.expectNotPreviewable(Array(file.suffix(42)))
    }

    /// A small deterministic generator (the C# tests use seeded `Random`).
    struct SplitMix: RandomNumberGenerator {
        var state: UInt64
        mutating func next() -> UInt64 {
            state &+= 0x9E3779B97F4A7C15
            var z = state
            z = (z ^ (z >> 30)) &* 0xBF58476D1CE4E5B9
            z = (z ^ (z >> 27)) &* 0x94D049BB133111EB
            return z ^ (z >> 31)
        }
    }

    @Test func randomlyDamagedArchivesNeverThrow() async throws {
        var random = SplitMix(state: 20261215)
        let seeds = [Self.realZip(5, comment: "comment"), Self.realZip(40), Self.zip64(), Self.zip64(ntfsTime: 133_000_000_000_000_000)]
        var listed = 0, refused = 0
        for round in 0..<6000 {
            var file = seeds[round % seeds.count]
            switch Int.random(in: 0..<4, using: &random) {
            case 0:
                for _ in 0..<Int.random(in: 1..<8, using: &random) {
                    let i = max(0, file.count - 1 - Int.random(in: 0..<min(file.count, 400), using: &random))
                    file[i] = UInt8.random(in: 0...255, using: &random)
                }
            case 1:
                let width = [2, 4, 8][Int.random(in: 0..<3, using: &random)]
                let at = max(0, file.count - width - Int.random(in: 0..<min(file.count - width, 400), using: &random))
                let fill: UInt8 = [0xFF, 0x00, 0x7F][Int.random(in: 0..<3, using: &random)]
                for k in at..<at + width { file[k] = fill }
                if fill == 0x7F { file[at] = 0xFF }
            case 2:
                file = Array(file.prefix(Int.random(in: 0..<file.count, using: &random)))
            default:
                let keep = Int.random(in: 22..<min(file.count, 200), using: &random)
                let front = (0..<Int.random(in: 0..<500, using: &random)).map { _ in UInt8.random(in: 0...255, using: &random) }
                file = front + file.suffix(keep)
            }
            let listing: ZipListing
            do {
                listing = try await Self.list(file, max: 1 << 16)
            } catch {
                Issue.record("round \(round): \(error)")
                return
            }
            if listing.canPreview {
                listed += 1
                #expect(listing.entries.allSatisfy { $0.size >= 0 && $0.compressedSize >= 0 })
            } else {
                refused += 1
                #expect(!(listing.problem ?? "").isEmpty)
            }
        }
        #expect(listed > 0 && refused > 0, "listed \(listed), refused \(refused)")
    }

    @Test func randomBytesWithPlantedSignaturesNeverThrow() async throws {
        var random = SplitMix(state: 7)
        for round in 0..<3000 {
            var file = (0..<Int.random(in: 0..<2000, using: &random)).map { _ in UInt8.random(in: 0...255, using: &random) }
            for signature: UInt32 in [0x06054b50, 0x07064b50, 0x06064b50, 0x02014b50] where file.count >= 4 {
                for _ in 0..<Int.random(in: 0..<4, using: &random) {
                    let at = Int.random(in: 0..<(file.count - 3), using: &random)
                    for k in 0..<4 { file[at + k] = UInt8((signature >> (8 * UInt32(k))) & 0xFF) }
                }
            }
            do {
                let listing = try await Self.list(file, max: 1 << 16)
                if listing.canPreview { #expect(listing.entries.allSatisfy { $0.size >= 0 && $0.compressedSize >= 0 }) }
            } catch {
                Issue.record("round \(round): \(error)")
            }
        }
    }

    // MARK: ZipSummary

    @Test func zipTotalsDontOverflow() {
        func e(_ size: Int64, folder: Bool = false) -> ZipEntry {
            ZipEntry(name: "f", size: size, compressedSize: 0, modified: nil, isFolder: folder, isEncrypted: false)
        }
        #expect(ZipPreview.unpackedSize([e(.max), e(.max), e(5)]) == .max)
        #expect(ZipPreview.unpackedSize([e(10), e(-7), e(5), e(1000, folder: true)]) == 15)
        #expect(ZipPreview.sizeText(-1) == Format.bytes(0))
    }
}
