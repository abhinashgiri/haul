import Foundation

/// A newer Haul for Mac on GitHub.
public struct HaulUpdate: Codable, Equatable, Sendable {
    public let version: AppVersion
    /// The release's page, always one of Haul's own on GitHub.
    public let page: URL
}

/// "1.2.3" (the last parts may be missing), compared by number: 0.10.0 is newer than 0.9.9.
public struct AppVersion: Codable, Comparable, CustomStringConvertible, Sendable {
    let parts: [Int]

    public init?(_ text: String) {
        let pieces = text.split(separator: ".", omittingEmptySubsequences: false)
        guard (1...3).contains(pieces.count) else { return nil }
        var numbers: [Int] = []
        for piece in pieces {
            guard (1...6).contains(piece.utf8.count), piece.utf8.allSatisfy({ (48...57).contains($0) }), let n = Int(piece) else { return nil }
            numbers.append(n)
        }
        parts = numbers + Array(repeating: 0, count: 3 - numbers.count)
    }

    public var description: String { parts.map(String.init).joined(separator: ".") }
    public static func < (a: AppVersion, b: AppVersion) -> Bool { a.parts.lexicographicallyPrecedes(b.parts) }
}

/// Looks for a newer Haul for Mac in the GitHub releases; never downloads or installs anything. Haul for Windows is
/// released there too with its own version numbers, so only tags "mac-v1.2.3" count, and GitHub's single "latest"
/// release is never asked for. (Mac releases up to 0.2.0 were tagged "v1.2.3"; all of them are older than this check.)
public struct UpdateChecker: Sendable {
    public enum Outcome: Equatable, Sendable {
        case upToDate
        case available(HaulUpdate)
        case failed(String)
    }

    public static let repository = "abhinashgiri/haul"
    public static let releasesPage = URL(string: "https://github.com/\(repository)/releases")!
    /// The newest 100 releases, both platforms.
    public static let releasesList = URL(string: "https://api.github.com/repos/\(repository)/releases?per_page=100")!
    /// How often the automatic check runs.
    public static let interval: TimeInterval = 7 * 24 * 3600

    let list: URL
    let network: NetworkConfig

    public init(list: URL = releasesList, network: NetworkConfig = .current) {
        self.list = list
        self.network = network
    }

    public func check(current: String) async -> Outcome {
        guard let current = AppVersion(current) else { return .failed("This copy of Haul has no version number.") }
        do {
            let config = URLSessionConfiguration.ephemeral
            config.timeoutIntervalForRequest = 20
            config.timeoutIntervalForResource = 60
            config.urlCache = nil
            network.apply(to: config, for: list)
            let session = URLSession(configuration: config)
            defer { session.finishTasksAndInvalidate() }
            var request = URLRequest(url: list)
            network.prepare(&request)
            request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
            let (data, response) = try await session.data(for: request, delegate: NetworkAuthDelegate(network: network, link: nil))
            guard let http = response as? HTTPURLResponse else { throw HaulError.notHTTP }
            guard http.statusCode == 200 else { throw HaulError.badStatus(http.statusCode) }
            guard let newest = try Self.newest(in: data) else { return .upToDate }
            return newest.version > current ? .available(newest) : .upToDate
        } catch is DecodingError {
            return .failed("GitHub's answer could not be read.")
        } catch {
            return .failed(error.localizedDescription)
        }
    }

    /// The highest finished Mac release, not the first in the list: an older version may get a later fix.
    static func newest(in data: Data) throws -> HaulUpdate? {
        struct Release: Decodable {
            let tag_name: String
            let html_url: String?
            let draft: Bool?
            let prerelease: Bool?
        }
        return try JSONDecoder().decode([Release].self, from: data).compactMap { r -> HaulUpdate? in
            guard r.draft != true, r.prerelease != true, let version = version(ofTag: r.tag_name) else { return nil }
            let page = r.html_url.flatMap { URL(string: $0) }.flatMap { isReleasePage($0) ? $0 : nil }
            return HaulUpdate(version: version, page: page ?? releasesPage)
        }.max { $0.version < $1.version }
    }

    /// "mac-v1.2.3" → the version; Windows tags, pre-releases ("mac-v1.2.3-beta") and anything else → nil.
    static func version(ofTag tag: String) -> AppVersion? {
        let prefix = "mac-v"
        return tag.hasPrefix(prefix) ? AppVersion(String(tag.dropFirst(prefix.count))) : nil
    }

    /// Only pages under https://github.com/abhinashgiri/haul/releases are ever opened.
    public static func isReleasePage(_ url: URL) -> Bool {
        guard let c = URLComponents(url: url, resolvingAgainstBaseURL: true) else { return false }
        return c.scheme == "https" && c.host?.lowercased() == "github.com" && c.port == nil && c.user == nil && c.password == nil
            && (c.path == "/\(repository)/releases" || c.path.hasPrefix("/\(repository)/releases/"))
            && !c.path.split(separator: "/").contains("..")
    }

    /// Whether the weekly check is due (also when the clock was set back).
    public static func isDue(last: Date?, now: Date = Date()) -> Bool {
        guard let last else { return true }
        return last > now || now.timeIntervalSince(last) >= interval
    }
}
