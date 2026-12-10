import Foundation

/// UserDefaults keys and defaults. Views bind with @AppStorage(Prefs.key...).
enum Prefs {
    static let downloadFolder = "downloadFolder"
    static let maxSimultaneous = "maxSimultaneous"
    static let connections = "connections"
    static let speedLimitKB = "speedLimitKB"            // 0 = unlimited, per download
    static let totalSpeedLimitKB = "totalSpeedLimitKB"  // 0 = unlimited, all downloads together
    static let adaptiveConnections = "adaptiveConnections"  // false = always use the full connection count
    static let maxConnectionsPerServer = "maxConnectionsPerServer"  // 0 = no limit, across all downloads
    static let watchClipboard = "watchClipboard"
    static let browserIntegration = "browserIntegration"
    static let askBeforeBrowserDownloads = "askBeforeBrowserDownloads"
    static let defaultQuality = "defaultQuality"         // "1080", "720", "best", "audio", "mp3"
    static let sortIntoFolders = "sortIntoFolders"
    static let whenDone = "whenDone"                     // "nothing" | "sleep"
    static let scheduleEnabled = "scheduleEnabled"
    static let scheduleTime = "scheduleTime"             // seconds since midnight
    static let autoUpdateTools = "autoUpdateTools"
    static let notifyOnComplete = "notifyOnComplete"

    static func registerDefaults() {
        let downloads = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0]
        UserDefaults.standard.register(defaults: [
            downloadFolder: downloads.path,
            maxSimultaneous: 3,
            connections: 8,
            speedLimitKB: 0,
            totalSpeedLimitKB: 0,
            adaptiveConnections: true,
            maxConnectionsPerServer: 0,
            watchClipboard: true,
            browserIntegration: true,
            askBeforeBrowserDownloads: true,
            defaultQuality: "1080",
            sortIntoFolders: false,
            whenDone: "nothing",
            scheduleEnabled: false,
            scheduleTime: 2 * 3600,
            autoUpdateTools: true,
            notifyOnComplete: true,
        ])
    }

    /// Choices offered for speed limits, in KB/s.
    static let speedLimitChoicesKB = [100, 250, 500, 1000, 2000, 5000, 10000, 20000, 50000]

    static var d: UserDefaults { .standard }
    static var folder: URL { URL(fileURLWithPath: d.string(forKey: downloadFolder) ?? NSHomeDirectory() + "/Downloads") }
}
