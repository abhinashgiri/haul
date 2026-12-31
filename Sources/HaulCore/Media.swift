import Foundation
import VideoToolbox

/// The parts of yt-dlp's `--dump-json` output that Haul uses.
public struct MediaInfo: Decodable, Sendable {
    public var id: String
    public var title: String?
    public var duration: Double?
    public var thumbnail: String?
    public var uploader: String?
    public var webpage_url: String?
    public var extractor_key: String?
    public var formats: [MediaFormat]?
    // Single-format results (some sites) put the format fields at the top level.
    public var url: String?
    public var ext: String?
    public var http_headers: [String: String]?
    /// yt-dlp's whole answer, given back to it for streamed formats so it doesn't look the page up again
    /// (`MediaDownload.runWithYTDLP`). Contains signed links: memory only, never written or logged.
    var raw: Data?

    private enum CodingKeys: String, CodingKey {
        case id, title, duration, thumbnail, uploader, webpage_url, extractor_key, formats, url, ext, http_headers
    }

    public var allFormats: [MediaFormat] {
        if let formats, !formats.isEmpty { return formats }
        guard let url else { return [] }
        return [MediaFormat(format_id: "0", ext: ext ?? "mp4", vcodec: nil, acodec: nil, url: url, http_headers: http_headers)]
    }

    public var displayTitle: String { title?.isEmpty == false ? title! : id }
}

public struct MediaFormat: Decodable, Sendable, Hashable {
    public var format_id: String
    public var ext: String
    public var vcodec: String?
    public var acodec: String?
    public var width: Int?
    public var height: Int?
    public var fps: Double?
    public var tbr: Double?
    public var abr: Double?
    public var audio_channels: Int?
    public var filesize: Int64?
    public var filesize_approx: Int64?
    public var `protocol`: String?
    public var url: String?
    public var http_headers: [String: String]?
    public var format_note: String?
    public var dynamic_range: String?
    public var has_drm: Bool?
    public var language: String?
    public var downloader_options: DownloaderOptions?

    public struct DownloaderOptions: Decodable, Sendable, Hashable {
        public var http_chunk_size: Int64?
    }

    init(format_id: String, ext: String, vcodec: String?, acodec: String?, url: String?, http_headers: [String: String]?) {
        self.format_id = format_id
        self.ext = ext
        self.vcodec = vcodec
        self.acodec = acodec
        self.url = url
        self.http_headers = http_headers
    }

    public var hasVideo: Bool { vcodec != nil && vcodec != "none" && !(vcodec ?? "").isEmpty }
    /// yt-dlp leaves acodec nil when it does not know; treat "none" as definitely no audio.
    public var hasAudio: Bool { acodec != "none" && (acodec != nil || !hasVideo) }
    public var isVideoOnly: Bool { hasVideo && acodec == "none" }
    public var isAudioOnly: Bool { vcodec == "none" && acodec != nil && acodec != "none" }
    public var size: Int64? { filesize ?? filesize_approx }
    /// Plain HTTP(S) files that Haul's own engine can fetch with ranges. Streams (HLS, DASH
    /// fragments) are left to yt-dlp.
    public var isDirectHTTP: Bool { ["https", "http"].contains(self.protocol ?? "https") && url != nil }
    public var isDRC: Bool { format_id.hasSuffix("-drc") || (format_note ?? "").contains("DRC") }

    public var codecFamily: String {
        let v = (vcodec ?? "").lowercased()
        if v.hasPrefix("avc") || v.hasPrefix("h264") { return "H.264" }
        if v.hasPrefix("av01") { return "AV1" }
        if v.hasPrefix("vp9") || v.hasPrefix("vp09") { return "VP9" }
        if v.hasPrefix("hev") || v.hasPrefix("hvc") || v.hasPrefix("h265") { return "HEVC" }
        return v.isEmpty ? "?" : v
    }
}

/// One entry in the quality menu, e.g. "1080p60 · H.264 · 270 MB".
public struct QualityOption: Sendable, Identifiable, Hashable {
    public enum Kind: String, Sendable { case video, audioM4A, audioMP3 }
    public var id: String
    public var kind: Kind
    public var label: String
    public var detail: String
    public var height: Int?
    public var video: MediaFormat?
    public var audio: MediaFormat?
    public var estimatedSize: Int64?
    /// True when QuickTime on this Mac can play the result.
    public var playsInQuickTime: Bool
    public var fileExtension: String
}

public enum QualityPicker {
    /// Whether this Mac decodes AV1 in hardware (Apple M3 and later), which QuickTime needs.
    public static let macPlaysAV1: Bool = VTIsHardwareDecodeSupported(0x6176_3031 /* 'av01' */)

    public static func options(for info: MediaInfo) -> [QualityOption] {
        let formats = info.allFormats.filter { $0.has_drm != true }
        let audio = bestAudio(in: formats)
        var result: [QualityOption] = []

        // Group video by resolution and frame rate, keep the best codec for a Mac in each group.
        let videos = formats.filter { $0.hasVideo && $0.height != nil }
        let groups = Dictionary(grouping: videos) { f in "\(f.height!)p\((f.fps ?? 30) > 32 ? "60" : "")" }
        for (key, group) in groups {
            guard let pick = group.max(by: { score($0) < score($1) }) else { continue }
            let needsAudio = pick.isVideoOnly
            if needsAudio && audio == nil { continue }
            let pairedAudio = needsAudio ? audio : nil
            let size = (pick.size ?? 0) + (pairedAudio?.size ?? 0)
            let playable = pick.codecFamily == "H.264" || pick.codecFamily == "HEVC"
                || (pick.codecFamily == "AV1" && macPlaysAV1)
            let height = pick.height!
            var label = key
            if height >= 2160 { label = "4K · \(key)" } else if height >= 1440 { label = "2K · \(key)" }
            if pick.dynamic_range?.uppercased().hasPrefix("HDR") == true { label += " HDR" }
            result.append(QualityOption(
                id: key, kind: .video, label: label,
                detail: [pick.codecFamily, size > 0 ? Format.bytes(size) : nil, playable ? nil : "use IINA or VLC"]
                    .compactMap { $0 }.joined(separator: " · "),
                height: height, video: pick, audio: pairedAudio,
                estimatedSize: size > 0 ? size : nil, playsInQuickTime: playable, fileExtension: "mp4"))
        }
        result.sort { ($0.height ?? 0, $0.id) > ($1.height ?? 0, $1.id) }

        if let audio {
            let isAAC = (audio.acodec ?? "").hasPrefix("mp4a")
            result.append(QualityOption(
                id: "audio-m4a", kind: .audioM4A, label: isAAC ? "Audio only · M4A" : "Audio only · \(audio.ext.uppercased())",
                detail: [audio.abr.map { "\(Int($0)) kbps" }, audio.size.map(Format.bytes)].compactMap { $0 }.joined(separator: " · "),
                height: nil, video: nil, audio: audio, estimatedSize: audio.size, playsInQuickTime: true,
                fileExtension: isAAC ? "m4a" : audio.ext))
            result.append(QualityOption(
                id: "audio-mp3", kind: .audioMP3, label: "Audio only · MP3",
                detail: "converted, about 245 kbps", height: nil, video: nil, audio: audio,
                estimatedSize: nil, playsInQuickTime: true, fileExtension: "mp3"))
        }
        return result
    }

    /// The option to preselect: the highest quality QuickTime can play, up to `maxHeight`.
    public static func defaultOption(_ options: [QualityOption], maxHeight: Int = 1080) -> QualityOption? {
        let videos = options.filter { $0.kind == .video }
        return videos.first { ($0.height ?? 0) <= maxHeight && $0.playsInQuickTime }
            ?? videos.first { ($0.height ?? 0) <= maxHeight } ?? videos.first ?? options.first
    }

    /// Finds the option matching what the user typed: "1080", "1080p", "1080p60", "4k", "best", "audio", "mp3".
    public static func match(_ text: String, in options: [QualityOption]) -> QualityOption? {
        let t = text.lowercased()
        switch t {
        case "best": return options.first { $0.kind == .video }
        case "audio", "m4a": return options.first { $0.kind == .audioM4A }
        case "mp3": return options.first { $0.kind == .audioMP3 }
        default: break
        }
        let wanted: Int? = t == "4k" ? 2160 : t == "2k" ? 1440 : t == "8k" ? 4320 : Int(t.prefix { $0.isNumber })
        if let exact = options.first(where: { $0.id == t }) { return exact }
        guard let wanted else { return nil }
        return options.first { $0.kind == .video && $0.height == wanted }
            ?? options.first { $0.kind == .video && ($0.height ?? 0) <= wanted }
    }

    private static func score(_ f: MediaFormat) -> Double {
        let height = f.height ?? 0
        var codec: Double
        switch f.codecFamily {
        case "H.264": codec = height <= 1080 ? 4 : 1
        case "AV1": codec = macPlaysAV1 ? (height <= 1080 ? 3 : 5) : 0.5
        case "VP9": codec = height <= 1080 ? 2 : (macPlaysAV1 ? 4 : 5)
        case "HEVC": codec = 3.5
        default: codec = 0
        }
        // Direct files beat streamed ones (Haul's engine can split them); bitrate breaks ties.
        let direct: Double = f.isDirectHTTP ? 100 : 0
        let hdrPenalty: Double = f.dynamic_range?.uppercased().hasPrefix("HDR") == true ? -0.5 : 0
        return direct + codec * 10 + hdrPenalty + (f.tbr ?? 0) / 1e6
    }

    static func bestAudio(in formats: [MediaFormat]) -> MediaFormat? {
        let audios = formats.filter { $0.isAudioOnly && !$0.isDRC }
        return audios.max { audioScore($0) < audioScore($1) }
    }

    private static func audioScore(_ f: MediaFormat) -> Double {
        let aac = (f.acodec ?? "").hasPrefix("mp4a.40.2") ? 1000.0 : (f.acodec ?? "").hasPrefix("mp4a") ? 500 : 0
        let stereo = (f.audio_channels ?? 2) <= 2 ? 2000.0 : 0       // surround tracks often confuse players
        let original = (f.format_note ?? "").lowercased().contains("original") ? 50.0 : 0
        let direct = f.isDirectHTTP ? 5000.0 : 0
        return direct + stereo + aac + original + (f.abr ?? f.tbr ?? 0)
    }
}
