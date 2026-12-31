import CryptoKit
import Foundation

/// Remembers what yt-dlp found on a video page for a few minutes, so the download started from the Add dialog doesn't
/// ask again, and lets several requests for the same page share one yt-dlp run.
///
/// In memory only: the answer contains signed links, which are never written to disk or logged. An answer belongs to
/// one page address **and** the settings that can change it (proxy, user agent, logins, cookies); see `key`. It is
/// dropped after `lifetime`; a download that starts later simply looks the page up again.
public actor MediaLookup {
    public typealias Fetch = @Sendable (URL, NetworkConfig) async throws -> MediaInfo

    public static let shared = MediaLookup()

    private struct Entry { var info: MediaInfo; var stored: Date }

    private final class Flight {
        let id = UUID()
        var task: Task<Void, Never>?
        var waiters: [UUID: CheckedContinuation<MediaInfo, Error>] = [:]
    }

    private let lifetime: TimeInterval
    private let maxEntries: Int
    private let now: @Sendable () -> Date
    private let fetch: Fetch
    private var entries: [String: Entry] = [:]
    private var flights: [String: Flight] = [:]

    public init(lifetime: TimeInterval = 600, maxEntries: Int = 16, now: @escaping @Sendable () -> Date = { Date() },
                fetch: @escaping Fetch = { try await MediaDownload.fetchInfo(url: $0, network: $1) }) {
        self.lifetime = lifetime
        self.maxEntries = maxEntries
        self.now = now
        self.fetch = fetch
    }

    /// What is on the page: remembered, from a lookup already running, or from a new one. `refresh`: the remembered
    /// answer is no good (its links were refused), so ask again.
    /// Cancelling the caller's task returns at once; when nobody else waits for that lookup, yt-dlp is stopped.
    public func info(for url: URL, network: NetworkConfig = .current, refresh: Bool = false) async throws -> MediaInfo {
        dropExpired()
        let key = Self.key(url, network)
        if refresh { entries[key] = nil } else if let entry = entries[key] { return entry.info }

        let waiter = UUID()
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<MediaInfo, Error>) in
                // `leave` runs on this actor too, so it comes either before this (seen here) or after the waiter is in.
                if Task.isCancelled { return cont.resume(throwing: CancellationError()) }
                let flight = flights[key] ?? start(url, network, key)
                flight.waiters[waiter] = cont
            }
        } onCancel: {
            Task { await self.leave(key, waiter) }
        }
    }

    /// The remembered answer didn't lead to a download: ask afresh next time.
    public func forget(_ url: URL, network: NetworkConfig = .current) {
        entries[Self.key(url, network)] = nil
    }

    private func start(_ url: URL, _ network: NetworkConfig, _ key: String) -> Flight {
        let flight = Flight()
        flights[key] = flight
        let id = flight.id
        flight.task = Task { [fetch] in
            let result: Result<MediaInfo, Error>
            do { result = .success(try await fetch(url, network)) } catch { result = .failure(error) }
            self.landed(key, id, result, network)
        }
        return flight
    }

    private func landed(_ key: String, _ id: UUID, _ result: Result<MediaInfo, Error>, _ network: NetworkConfig) {
        guard let flight = flights[key], flight.id == id else { return }
        flights[key] = nil
        if case .success(let info) = result {
            let entry = Entry(info: info, stored: now())
            entries[key] = entry
            // The list keeps the page's own address, which can differ from the one asked for (youtu.be/…).
            if let page = info.webpage_url.flatMap(URL.init(string:)) { entries[Self.key(page, network)] = entry }
            while entries.count > maxEntries, let oldest = entries.min(by: { $0.value.stored < $1.value.stored }) {
                entries[oldest.key] = nil
            }
            // Signed links don't stay in memory longer than they are useful.
            Task { [lifetime] in
                try? await Task.sleep(nanoseconds: UInt64((lifetime + 1) * 1e9))
                self.dropExpired()
            }
        }
        flight.waiters.values.forEach { $0.resume(with: result) }
    }

    private func leave(_ key: String, _ waiter: UUID) {
        guard let flight = flights[key], let cont = flight.waiters.removeValue(forKey: waiter) else { return }
        cont.resume(throwing: CancellationError())
        if flight.waiters.isEmpty {
            flights[key] = nil
            flight.task?.cancel()   // terminates the child process
        }
    }

    private func dropExpired() {
        let oldest = now().addingTimeInterval(-lifetime)
        entries = entries.filter { $0.value.stored > oldest }
    }

    /// SHA-256 of the page address (without a password) and everything given to yt-dlp or able to change its
    /// answer. A hash, because the arguments can contain the proxy password.
    static func key(_ url: URL, _ network: NetworkConfig) -> String {
        var parts = [LinkCredentials.strip(url).url.absoluteString, network.proxyMode.rawValue] + network.ytdlpArguments()
        parts += network.bypass
        parts += network.logins.map { "\($0)" }.sorted()
        var hash = SHA256()
        for part in parts {
            let bytes = Data(part.utf8)
            withUnsafeBytes(of: UInt64(bytes.count)) { hash.update(bufferPointer: $0) }
            hash.update(data: bytes)
        }
        return hash.finalize().map { String(format: "%02x", $0) }.joined()
    }
}
