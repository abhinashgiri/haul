import Foundation

/// UserDefaults keys and defaults. Views bind with @AppStorage(Prefs.key...).
enum Prefs {
    static let downloadFolder = "downloadFolder"
    static let maxSimultaneous = "maxSimultaneous"
    static let connections = "connections"
    static let speedLimitKB = "speedLimitKB"            // 0 = unlimited, per download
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

    static var d: UserDefaults { .standard }
    static var folder: URL { URL(fileURLWithPath: d.string(forKey: downloadFolder) ?? NSHomeDirectory() + "/Downloads") }
}
