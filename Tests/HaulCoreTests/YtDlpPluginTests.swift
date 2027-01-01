import Foundation
import Testing
@testable import HaulCore

/// How yt-dlp gets Haul's plugin (YtDlpPlugin; the plugin itself: Tests/player_cache_test.py).
@Suite(.serialized) struct YtDlpPluginTests {
    private let repo = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()

    private func arguments(plugin: String) -> [String] {
        setenv("HAUL_YTDLP_PLUGIN", plugin, 1)
        defer { unsetenv("HAUL_YTDLP_PLUGIN") }
        let program = URL(fileURLWithPath: "/usr/bin/true")
        return Tools.$overrides.withValue(["qjs": program]) { Tools.ytdlpBaseArguments }
    }

    @Test func passedWhenThereAndLeftOutWhenNot() {
        let folder = repo.appendingPathComponent("YtDlpPlugin").path
        let with = arguments(plugin: folder)
        #expect(with.firstIndex(of: "--plugin-dirs").map { with[$0 + 1] } == folder)
        #expect(with.contains("quickjs:/usr/bin/true"))
        #expect(!arguments(plugin: "/nowhere").contains("--plugin-dirs"))
    }

    @Test func theCacheIsInHaulsOwnFolder() {
        #expect(Tools.childEnvironment["HAUL_PLAYER_CACHE"] == Tools.supportDirectory.appendingPathComponent("Player cache").path)
    }
}
