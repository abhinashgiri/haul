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
    // Old single schedule; read once to make the main queue (QueueStore.load), no longer used after that.
    static let whenDone = "whenDone"                     // "nothing" | "sleep"
    static let scheduleEnabled = "scheduleEnabled"
    static let scheduleTime = "scheduleTime"             // seconds since midnight
    /// Named queues with their schedules and "when done" (JSON array of DownloadQueue).
    static let queues = "queues"
    /// When the file to save already exists: "ask" | "rename" | "overwrite" | "skip".
    static let fileExistsAction = "fileExistsAction"
    static let showCompleteDialog = "showCompleteDialog"
    static let soundOnComplete = "soundOnComplete"
    static let soundOnFail = "soundOnFail"
    /// Run the user's own checker on finished files (macOS already checks them with XProtect when opened).
    static let antivirusEnabled = "antivirusEnabled"
    static let antivirusProgram = "antivirusProgram"     // path of an executable
    static let antivirusArguments = "antivirusArguments" // "[File]" is replaced by the file's path
    /// Download quota: at most quotaMB megabytes in each quotaMinutes, then wait.
    static let quotaEnabled = "quotaEnabled"
    static let quotaMB = "quotaMB"
    static let quotaMinutes = "quotaMinutes"
    /// Synchronization ("keep this file up to date"): master switch, check interval, keep the previous version.
    static let syncEnabled = "syncEnabled"
    static let syncIntervalMinutes = "syncIntervalMinutes"
    static let syncKeepBackup = "syncKeepBackup"
    /// Proxy, site logins, user agent (JSON of NetworkConfig; never passwords: those are in the Keychain).
    /// Read and written by `NetworkSettings` (NetworkSettingsStore.swift).
    static let network = "network"
    /// Links whose password (typed into the link) is kept in the Keychain (`LinkLogins.account`), as stored
    /// in the list: with user name, without password. JSON array of strings.
    static let linkLogins = "linkLogins"
    static let autoUpdateTools = "autoUpdateTools"
    static let notifyOnComplete = "notifyOnComplete"
    /// New versions of Haul itself (HaulUpdates): weekly check on/off, last answer, version found, version skipped.
    static let checkForUpdates = "checkForUpdates"
    static let lastUpdateCheck = "lastUpdateCheck"
    static let foundUpdate = "foundUpdate"
    static let skippedUpdate = "skippedUpdate"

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
            checkForUpdates: true,
            fileExistsAction: "ask",
            showCompleteDialog: true,
            soundOnComplete: true,
            soundOnFail: true,
            antivirusEnabled: false,
            antivirusProgram: "",
            antivirusArguments: "[File]",
            quotaEnabled: false,
            quotaMB: 500,
            quotaMinutes: 60,
            syncEnabled: true,
            syncIntervalMinutes: 24 * 60,
            syncKeepBackup: false,
        ])
    }

    /// Choices offered for speed limits, in KB/s.
    static let speedLimitChoicesKB = [100, 250, 500, 1000, 2000, 5000, 10000, 20000, 50000]

    static var d: UserDefaults { .standard }
    static var folder: URL { URL(fileURLWithPath: d.string(forKey: downloadFolder) ?? NSHomeDirectory() + "/Downloads") }
}
