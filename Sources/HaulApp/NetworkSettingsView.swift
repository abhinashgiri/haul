import HaulCore
import SwiftUI

/// Settings › Network: proxy, user agent, resume check and site logins (like Haul for Windows' Network page).
/// Every change is saved at once and used by downloads started from then on.
struct NetworkSettingsView: View {
    @ObservedObject private var settings = NetworkSettings.shared
    @State private var draft = NetworkConfig()
    @State private var loaded = false
    @State private var bypassText = ""
    @State private var proxyPassword = ""
    @State private var proxyPasswordSaved = false
    @State private var passwordProblem: String?
    /// Saves the proxy password shortly after typing stops (closing Settings mid-word would otherwise lose it).
    @State private var passwordSave: Task<Void, Never>?
    @State private var showingLogins = false

    var body: some View {
        Form {
            Section("Proxy") {
                Picker("Connect", selection: $draft.proxyMode) {
                    Text("Use macOS' proxy settings (recommended)").tag(NetworkConfig.ProxyMode.system)
                    Text("Don't use a proxy").tag(NetworkConfig.ProxyMode.none)
                    Text("Use this proxy:").tag(NetworkConfig.ProxyMode.manual)
                }
                .pickerStyle(.radioGroup)
                if draft.proxyMode == .manual { manualProxy }
                Text("Videos use the same proxy. FTP downloads use a proxy only when it is set here (not macOS' settings).")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section("Requests") {
                TextField("User agent", text: $draft.userAgent, prompt: Text("Haul's own"))
                if let problem = draft.validateUserAgent() { problemText(problem) }
                Text("Leave empty for Haul's own. Sent when a download has none from the browser; videos use it too. "
                     + "Some sites only serve browsers: copy your browser's user agent here.")
                    .font(.caption).foregroundStyle(.secondary)
                Toggle("Ignore the file's date when resuming", isOn: $draft.ignoreModifiedTimeOnResume)
                Text("For servers that change a file's date although the file stays the same, so a paused download would "
                     + "start over. Haul then checks only the size (and the server's file tag, if it sends a strong one).")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section("Site logins") {
                LabeledContent(draft.logins.isEmpty ? "No saved logins" : "\(draft.logins.count) saved login\(draft.logins.count == 1 ? "" : "s")") {
                    Button("Site Logins…") { showingLogins = true }
                }
                Text("User names and passwords for sites and FTP servers that ask for a login. Haul sends them only to the "
                     + "site they belong to. Passwords are kept in your Mac's Keychain.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
        .onDisappear(perform: saveProxyPassword)
        .onChange(of: draft) { new in if loaded { settings.update(new) } }
        .onChange(of: bypassText) { text in draft.bypass = Self.parseList(text) }
        .onChange(of: proxyPassword) { _ in
            passwordSave?.cancel()
            passwordSave = Task { @MainActor in
                try? await Task.sleep(nanoseconds: 700_000_000)
                guard !Task.isCancelled else { return }
                storeProxyPassword(clearField: false)
            }
        }
        .sheet(isPresented: $showingLogins) {
            SiteLoginsView(logins: $draft.logins)
        }
    }

    @ViewBuilder private var manualProxy: some View {
        Picker("Type", selection: $draft.proxyKind) {
            Text("HTTP").tag(NetworkConfig.ProxyKind.http)
            Text("SOCKS5").tag(NetworkConfig.ProxyKind.socks5)
        }
        .pickerStyle(.segmented)
        TextField("Server", text: $draft.proxyHost, prompt: Text("proxy.example.com"))
        TextField("Port", value: $draft.proxyPort, format: .number.grouping(.never))
        if let problem = draft.validateProxy() { problemText(problem) }
        TextField("User name (if needed)", text: $draft.proxyUsername)
        if !draft.proxyUsername.trimmingCharacters(in: .whitespaces).isEmpty {
            SecureField("Password", text: $proxyPassword,
                        prompt: Text(proxyPasswordSaved ? "Saved; type a new one to replace it" : ""))
                .onSubmit(saveProxyPassword)
            if let passwordProblem { problemText(passwordProblem) }
        }
        TextField("Don't use the proxy for", text: $bypassText, axis: .vertical)
            .lineLimit(1...4)
        Text("Separate with ; or new lines. “example.com” also covers its subdomains; * works as a wildcard; "
             + "<local> means names without a dot and this Mac.")
            .font(.caption).foregroundStyle(.secondary)
    }

    private func problemText(_ text: String) -> some View {
        Label(text, systemImage: "exclamationmark.triangle").font(.caption).foregroundStyle(.red)
    }

    private func load() {
        guard !loaded else { return }
        draft = settings.config
        bypassText = draft.bypass.joined(separator: "; ")
        proxyPasswordSaved = Keychain.hasPassword(account: NetworkConfig.proxyAccount)
        // Let the values above settle before changes are saved.
        DispatchQueue.main.async { loaded = true }
    }

    /// Saves a typed proxy password and clears the field (Return, or leaving the page).
    private func saveProxyPassword() {
        passwordSave?.cancel()
        passwordSave = nil
        storeProxyPassword(clearField: true)
    }

    /// Saves a typed proxy password (empty keeps the saved one). Without a user name no password is kept.
    /// `clearField` false: while typing, the field keeps what was typed.
    private func storeProxyPassword(clearField: Bool) {
        if draft.proxyUsername.trimmingCharacters(in: .whitespaces).isEmpty {
            if proxyPasswordSaved { Keychain.deletePassword(account: NetworkConfig.proxyAccount) }
            proxyPasswordSaved = false
            proxyPassword = ""
            return
        }
        guard !proxyPassword.isEmpty else { return }
        if Keychain.setPassword(proxyPassword, account: NetworkConfig.proxyAccount) {
            proxyPasswordSaved = true
            if clearField { proxyPassword = "" }
            passwordProblem = nil
        } else {
            passwordProblem = "The proxy password could not be saved in the Keychain."
        }
    }

    /// "a.com; b.com\nc.com" → ["a.com", "b.com", "c.com"].
    static func parseList(_ text: String) -> [String] {
        text.split(whereSeparator: { $0 == ";" || $0.isNewline })
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
    }
}
