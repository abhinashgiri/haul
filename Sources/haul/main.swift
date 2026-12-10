import Foundation
import HaulCore

let usageText = """
usage: haul [options] <url>

  -c, --connections N   connections to use (default 8)
  -o, --output PATH     save to this file
  -d, --dir DIR         save into this folder (default: current folder)
  -l, --limit RATE      speed limit, e.g. 2M or 500K bytes per second
  -H, --header 'K: V'   extra request header (repeatable)
  -q, --quiet           no progress bar
      --info            only show what the server reports, then exit
      --fixed           use all connections at once instead of ramping up

video pages (YouTube and ~1000 other sites, via yt-dlp):
  -f, --quality Q       1080, 720p60, 4k, best, audio (M4A) or mp3 (default: best up to 1080p)
      --list            show the qualities available, then exit
      --video           treat the link as a video page even if it does not look like one

Press Ctrl-C to pause; run the same command again to resume.
"""

func fail(_ message: String, code: Int32 = 1) -> Never {
    FileHandle.standardError.write((message + "\n").data(using: .utf8)!)
    exit(code)
}

var options = SegmentedDownload.Options()
var outputPath: String?
var directory = FileManager.default.currentDirectoryPath
var urlString: String?
var quiet = false
var infoOnly = false
var quality: String?
var listOnly = false
var forceVideo = false

var args = Array(CommandLine.arguments.dropFirst())
while !args.isEmpty {
    let arg = args.removeFirst()
    func value() -> String {
        guard !args.isEmpty else { fail("\(arg) needs a value\n\n\(usageText)", code: 2) }
        return args.removeFirst()
    }
    switch arg {
    case "-c", "--connections":
        guard let n = Int(value()), (1...64).contains(n) else { fail("connections must be 1-64", code: 2) }
        options.connections = n
    case "-o", "--output": outputPath = value()
    case "-d", "--dir": directory = value()
    case "-l", "--limit":
        guard let rate = Format.parseSize(value()), rate > 0 else { fail("bad speed limit", code: 2) }
        options.speedLimit = rate
    case "-H", "--header":
        let header = value()
        guard let colon = header.firstIndex(of: ":") else { fail("header must look like 'Name: value'", code: 2) }
        options.headers[String(header[..<colon]).trimmingCharacters(in: .whitespaces)] =
            String(header[header.index(after: colon)...]).trimmingCharacters(in: .whitespaces)
    case "-q", "--quiet": quiet = true
    case "--info": infoOnly = true
    case "--fixed": options.adaptive = false
    case "-f", "--quality": quality = value()
    case "--list": listOnly = true
    case "--video": forceVideo = true
    case "-h", "--help": print(usageText); exit(0)
    default:
        if arg.hasPrefix("-") { fail("unknown option \(arg)\n\n\(usageText)", code: 2) }
        urlString = arg
    }
}

guard let urlString, let url = URL(string: urlString) else { fail(usageText, code: 2) }

let isTTY = isatty(STDERR_FILENO) != 0
let start = Date()

func drawProgress(fraction: Double?, received: Int64, total: Int64?, speed: Double, eta: TimeInterval?, connections: Int, note: String = "") {
    let bar: String
    if let f = fraction {
        let width = 28
        let filled = Int(f * Double(width))
        bar = "[" + String(repeating: "#", count: filled) + String(repeating: "-", count: width - filled) + "] "
            + String(format: "%5.1f%%", f * 100)
    } else {
        bar = "[ size unknown ]"
    }
    let totalText = total.map { " / " + Format.bytes($0) } ?? ""
    let etaText = eta.map { " ETA " + Format.duration($0) } ?? ""
    let line = note.isEmpty
        ? "\(bar) \(Format.bytes(received))\(totalText)  \(Format.speed(speed))\(etaText)  conns \(connections)"
        : note
    FileHandle.standardError.write(((isTTY ? "\r\u{1B}[2K" : "") + line + (isTTY ? "" : "\n")).data(using: .utf8)!)
}

func onInterrupt(_ action: @escaping () -> Void) {
    signal(SIGINT, SIG_IGN)
    let source = DispatchSource.makeSignalSource(signal: SIGINT, queue: .global())
    source.setEventHandler(handler: action)
    source.resume()
    interruptSource = source
}
nonisolated(unsafe) var interruptSource: DispatchSourceSignal?

func finishMessage(_ saved: URL) {
    let seconds = Date().timeIntervalSince(start)
    let size = (try? FileManager.default.attributesOfItem(atPath: saved.path)[.size] as? Int64) ?? 0
    if !quiet { FileHandle.standardError.write("\n".data(using: .utf8)!) }
    print("saved \(saved.path)  \(Format.bytes(size)) in \(Format.duration(seconds)) (\(Format.speed(Double(size) / max(seconds, 0.001))) average)")
}

let videoHosts = ["youtube.com", "youtu.be", "vimeo.com", "dailymotion.com", "twitch.tv", "x.com", "twitter.com",
                  "instagram.com", "facebook.com", "tiktok.com", "reddit.com", "soundcloud.com", "bilibili.com"]
let host = url.host?.lowercased() ?? ""
var isVideoPage = forceVideo || quality != nil || listOnly || videoHosts.contains { host == $0 || host.hasSuffix("." + $0) }

func runVideo() async -> Never {
    if !quiet { FileHandle.standardError.write("looking up the video…\n".data(using: .utf8)!) }
    let media: MediaInfo
    do { media = try await MediaDownload.fetchInfo(url: url) } catch { fail("error: \(error.localizedDescription)") }
    let choices = QualityPicker.options(for: media)
    guard !choices.isEmpty else { fail("error: no downloadable formats on this page") }
    if listOnly {
        print(media.displayTitle)
        for c in choices { print("  " + c.label.padding(toLength: 24, withPad: " ", startingAt: 0) + c.detail) }
        exit(0)
    }
    guard let choice = quality.map({ QualityPicker.match($0, in: choices) }) ?? QualityPicker.defaultOption(choices) else {
        fail("error: no quality matches \(quality ?? ""). Use --list to see what is available.")
    }
    print("\(media.displayTitle)\n→ \(choice.label)  (\(choice.detail))")
    let job = MediaDownload(info: media, option: choice, directory: URL(fileURLWithPath: directory), connections: options.connections)
    job.adaptive = options.adaptive
    // One limit for the whole video: its video and audio streams share it.
    if let limit = options.speedLimit { job.limiters = [SpeedLimiter(bytesPerSecond: limit)] }
    if !quiet {
        job.onProgress = { p in
            switch p.phase {
            case .downloading:
                drawProgress(fraction: p.fraction, received: p.received, total: p.total, speed: p.bytesPerSecond, eta: p.eta, connections: p.connections)
            case .merging: drawProgress(fraction: nil, received: 0, total: nil, speed: 0, eta: nil, connections: 0, note: "joining video and audio…")
            case .converting: drawProgress(fraction: nil, received: 0, total: nil, speed: 0, eta: nil, connections: 0, note: "converting to MP3…")
            }
        }
    }
    onInterrupt { job.pause() }
    do {
        finishMessage(try await job.run())
        exit(0)
    } catch HaulError.paused {
        fail("\npaused. Run the same command again to resume.", code: 130)
    } catch {
        fail("\nerror: \(error.localizedDescription)")
    }
}

if isVideoPage { await runVideo() }

let info: RemoteInfo
do {
    info = try await Prober.probe(url: url, headers: options.headers)
} catch {
    fail("error: \(error.localizedDescription)")
}

// A web page rather than a file: see if it has a video on it.
if !infoOnly, info.mimeType == "text/html" { await runVideo() }

if infoOnly {
    print("""
    name:      \(info.suggestedFilename)
    size:      \(info.size.map { "\(Format.bytes($0)) (\($0) bytes)" } ?? "unknown")
    resumable: \(info.acceptsRanges ? "yes (can split into connections)" : "no (single connection)")
    type:      \(info.mimeType ?? "unknown")
    final url: \(info.finalURL.absoluteString)
    """)
    exit(0)
}

let destination: URL = {
    if let outputPath { return URL(fileURLWithPath: outputPath) }
    let base = URL(fileURLWithPath: directory).appendingPathComponent(info.suggestedFilename)
    return base
}()

let download = SegmentedDownload(url: url, destination: destination, options: options)

if !quiet {
    download.onProgress = { p in
        drawProgress(fraction: p.fraction, received: p.received, total: p.total, speed: p.bytesPerSecond, eta: p.eta, connections: p.activeConnections)
    }
}

onInterrupt { download.pause() }

do {
    finishMessage(try await download.run(info: info))
} catch HaulError.paused {
    fail("\npaused. Run the same command again to resume.", code: 130)
} catch {
    fail("\nerror: \(error.localizedDescription)")
}
