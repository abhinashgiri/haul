import AppKit
import Combine
import Foundation
import HaulCore
import Security

/// Settings › Network: the saved `NetworkConfig` (UserDefaults `Prefs.network`, JSON, no passwords) and the
/// passwords people type into links. Keeps `NetworkConfig.current` (what every new download, probe and video
/// lookup uses) up to date: the saved config plus one in-memory login per link with a password (`LinkLogins`).
@MainActor
final class NetworkSettings: ObservableObject {
    static let shared = NetworkSettings()

    /// What Settings shows and saves. Never contains the in-memory link logins.
    @Published private(set) var config: NetworkConfig

    private var watching: AnyCancellable?

    private init() {
        config = Self.loadConfig()
    }

    /// Call once at launch, before the download list starts anything: sets `NetworkConfig.current`.
    nonisolated static func activate() {
        NetworkConfig.current = loadConfig().addingLinkLogins(loadLinks())
        Task { @MainActor in NetworkSettings.shared.watchDownloads() }
    }

    /// Saves a changed config and applies it to downloads started from now on.
    func update(_ new: NetworkConfig) {
        guard new != config else { return }
        config = new
        if let data = try? JSONEncoder().encode(new) { Prefs.d.set(data, forKey: Prefs.network) }
        apply()
    }

    private func apply() {
        NetworkConfig.current = config.addingLinkLogins(Self.loadLinks())
    }

    nonisolated private static func loadConfig() -> NetworkConfig {
        guard let data = Prefs.d.data(forKey: Prefs.network),
              let saved = try? JSONDecoder().decode(NetworkConfig.self, from: data) else { return NetworkConfig() }
        return saved
    }

    // MARK: Passwords in links

    nonisolated private static func loadLinks() -> [URL] {
        (Prefs.d.stringArray(forKey: Prefs.linkLogins) ?? []).compactMap(URL.init(string:))
    }

    private static func saveLinks(_ links: [URL]) {
        Prefs.d.set(links.map(\.absoluteString), forKey: Prefs.linkLogins)
    }

    /// The link's password couldn't be saved in the Keychain.
    struct KeychainRefused: Error {}

    /// The link to put in the download list: without a password. A password goes to the Keychain and is found
    /// again by the engine through `NetworkConfig.current` (only for this file, see `LinkLogins`).
    /// Call right before the download joins the list (after deciding it's added at all; the list may start it at once).
    /// Throws `KeychainRefused` when the password can't be kept (rather than dropping it without a word).
    func storableLink(_ url: URL) throws -> URL {
        let (clean, credential) = LinkCredentials.strip(url)
        guard let credential, !credential.password.isEmpty, LinkLogins.login(for: clean) != nil else { return clean }
        guard Keychain.setPassword(credential.password, account: LinkLogins.account(for: clean)) else { throw KeychainRefused() }
        var links = Self.loadLinks()
        if !links.contains(clean) { links.append(clean) }
        Self.saveLinks(links)
        apply()
        return clean
    }

    private static var keychainAlertPending = false

    /// Tells the user a link's password couldn't be saved (once, however many links of a list failed).
    static func reportKeychainFailure() {
        guard !keychainAlertPending else { return }
        keychainAlertPending = true
        Task { @MainActor in
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "A password in a link couldn't be saved"
            alert.informativeText = "Haul keeps passwords from links in your Mac's Keychain, and the Keychain refused it, "
                + "so that download wasn't added. Try again, or save the login in Settings › Network › Site Logins."
            NSApp.activate(ignoringOtherApps: true)
            alert.runModal()
            keychainAlertPending = false
        }
    }

    /// Forgets link passwords no download in the list uses (for example after the add was skipped).
    func forgetUnusedLinks() {
        prune(keeping: Set(DownloadStore.shared.items.map(\.url.absoluteString)))
    }

    /// Forgets link passwords whose downloads were removed from the list. Watches only the number of downloads
    /// (cheap on every progress update); the links in use are looked at only when it changes.
    private func watchDownloads() {
        guard watching == nil else { return }
        watching = DownloadStore.shared.$items
            .removeDuplicates { $0.count == $1.count }
            // `$items` sends the new list before `items` changes: use what it sends.
            .sink { [weak self] items in self?.prune(keeping: Set(items.map(\.url.absoluteString))) }
    }

    private func prune(keeping inUse: Set<String>) {
        let links = Self.loadLinks()
        let (keep, drop) = (links.filter { inUse.contains($0.absoluteString) }, links.filter { !inUse.contains($0.absoluteString) })
        guard !drop.isEmpty else { return }
        for link in drop { Keychain.deletePassword(account: LinkLogins.account(for: link)) }
        Self.saveLinks(keep)
        apply()
    }
}

extension Keychain {
    /// True when a password is saved for `account`. Reads only the item's attributes, not the password itself.
    static func hasPassword(account: String) -> Bool {
        let query: [String: Any] = [kSecClass as String: kSecClassGenericPassword,
                                    kSecAttrService as String: service,
                                    kSecAttrAccount as String: account,
                                    kSecReturnAttributes as String: true,
                                    kSecMatchLimit as String: kSecMatchLimitOne]
        return SecItemCopyMatching(query as CFDictionary, nil) == errSecSuccess
    }
}
