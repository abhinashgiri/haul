import Foundation

/// Logins typed into a link ("ftp://bob:s3cret@host/file"). The app stores the link without its password
/// (`LinkCredentials.strip`) and keeps the password in the Keychain under `LinkLogins.account(for:)`. So that the
/// engine still finds it, `NetworkConfig.addingLinkLogins` adds an in-memory site login for exactly that file
/// (host, port and path; allowed over http/ftp because the user wrote it into the link) whose password is read
/// from the link's own Keychain entry. Never save the resulting config: it is for `NetworkConfig.current` only.
public enum LinkLogins {
    /// Keychain accounts of link passwords start with this ("@" never starts a site key, so no clash).
    public static let accountPrefix = "@link:"

    /// Keychain account of the password that came with `link` (the link as stored: with user name, without password).
    public static func account(for link: URL) -> String { accountPrefix + link.absoluteString }

    /// The site entry that covers only this link's file: "host:port/path".
    public static func site(for link: URL) -> String? {
        guard let rawHost = link.host, !rawHost.isEmpty else { return nil }
        let bare = rawHost.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        let host = bare.contains(":") ? "[\(bare)]" : bare
        return "\(host):\(NetworkConfig.effectivePort(link))\(link.path)"
    }

    /// The in-memory site login for a stored link, or nil when the link has no user name.
    public static func login(for link: URL) -> SiteLogin? {
        guard let user = link.user(percentEncoded: false), !user.isEmpty, let site = site(for: link) else { return nil }
        return SiteLogin(site: site, username: user, allowUnencrypted: true)
    }
}

/// Reads passwords from `base`, but for the site logins made from links from the link's own account.
public struct LinkLoginSecrets: SecretStore {
    public var base: any SecretStore
    /// Site login account (`SiteLogin.account`) → account of the link's password in `base`.
    public var accounts: [String: String]

    public init(base: any SecretStore, accounts: [String: String]) {
        self.base = base
        self.accounts = accounts
    }

    public func password(account: String) -> String? {
        base.password(account: accounts[account] ?? account)
    }
}

extension NetworkConfig {
    /// This config plus a site login for each stored link (see `LinkLogins`). For `NetworkConfig.current` only.
    public func addingLinkLogins(_ links: [URL]) -> NetworkConfig {
        var accounts: [String: String] = [:]
        var extra: [SiteLogin] = []
        for link in links {
            guard let login = LinkLogins.login(for: link) else { continue }
            if accounts[login.account] == nil { extra.append(login) }
            accounts[login.account] = LinkLogins.account(for: link)
        }
        guard !extra.isEmpty else { return self }
        var config = self
        // Saved logins for the very same file would share the account; the link's login wins (it comes first).
        config.logins = extra + logins.filter { accounts[$0.account] == nil }
        config.secrets = LinkLoginSecrets(base: secrets, accounts: accounts)
        return config
    }
}
