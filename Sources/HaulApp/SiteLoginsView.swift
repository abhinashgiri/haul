import HaulCore
import SwiftUI

/// Settings › Network › Site Logins…: user names per site (in `NetworkConfig.logins`), passwords in the Keychain
/// under `SiteLogin.account`. Changes are written to `logins` at once (the Network tab saves them).
struct SiteLoginsView: View {
    @Binding var logins: [SiteLogin]
    @Environment(\.dismiss) private var dismiss
    @State private var selection: String?
    @State private var editing: SiteLoginDraft?
    @State private var removing: SiteLogin?
    @State private var problem: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Site logins").font(.title2.weight(.semibold))
            Text("Haul uses these when a site or FTP server asks for a login. A login for “example.com” is used only there "
                 + "(any page; add a path like example.com/members to narrow it).")
                .font(.callout).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            List(selection: $selection) {
                ForEach(logins, id: \.account) { login in
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(login.site)
                            Text(login.username).font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Text(login.allowUnencrypted ? "Any connection" : "Encrypted only (https, ftps)")
                            .font(.caption).foregroundStyle(.secondary)
                    }
                    .tag(login.account)
                }
            }
            .contextMenu(forSelectionType: String.self) { _ in } primaryAction: { ids in
                if let id = ids.first { edit(id) }
            }
            .frame(minHeight: 180)
            .overlay {
                if logins.isEmpty { Text("No saved logins").foregroundStyle(.secondary) }
            }

            if let problem { Label(problem, systemImage: "exclamationmark.triangle").font(.caption).foregroundStyle(.red) }

            HStack {
                Button("Add…") { editing = SiteLoginDraft(original: nil) }
                Button("Edit…") { selection.map(edit) }.disabled(selected == nil)
                Button("Remove") { removing = selected }.disabled(selected == nil)
                Spacer()
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 520, height: 420)
        .sheet(item: $editing) { draft in
            SiteLoginEditor(draft: draft, others: logins.filter { $0.account != draft.original?.account }) { saved in
                save(saved, replacing: draft.original)
            }
        }
        .confirmationDialog("Remove the login for \(removing?.site ?? "")?", isPresented: Binding(
            get: { removing != nil }, set: { if !$0 { removing = nil } })) {
            Button("Remove", role: .destructive) { if let removing { remove(removing) } }
        } message: {
            Text("Its password is deleted from the Keychain.")
        }
    }

    private var selected: SiteLogin? { logins.first { $0.account == selection } }

    private func edit(_ account: String) {
        if let login = logins.first(where: { $0.account == account }) { editing = SiteLoginDraft(original: login) }
    }

    private func save(_ login: SiteLogin, replacing original: SiteLogin?) {
        if let original, let i = logins.firstIndex(of: original) {
            logins[i] = login
        } else {
            logins.append(login)
        }
        selection = login.account
        problem = nil
    }

    private func remove(_ login: SiteLogin) {
        if !Keychain.deletePassword(account: login.account) {
            problem = "The password could not be deleted from the Keychain."
        }
        logins.removeAll { $0 == login }
        selection = nil
    }
}

struct SiteLoginDraft: Identifiable {
    let id = UUID()
    var original: SiteLogin?
}

/// Add or edit one login. Saving writes the password to the Keychain (moving it when the site changed).
struct SiteLoginEditor: View {
    let draft: SiteLoginDraft
    /// The other logins (to refuse a second login for the same site).
    let others: [SiteLogin]
    let onSave: (SiteLogin) -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var site = ""
    @State private var username = ""
    @State private var password = ""
    @State private var allowUnencrypted = false
    @State private var problem: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text(draft.original == nil ? "Add login" : "Edit login").font(.headline).padding([.top, .horizontal], 20)
            Form {
                TextField("Site", text: $site, prompt: Text("files.example.com or ftp.example.com:2121/private"))
                TextField("User name", text: $username)
                SecureField("Password", text: $password,
                            prompt: Text(draft.original == nil ? "" : "Leave empty to keep the saved one"))
                Toggle("Also send it over unencrypted http:// and ftp:// (others on the network could read it)",
                       isOn: $allowUnencrypted)
                if let problem { Label(problem, systemImage: "exclamationmark.triangle").foregroundStyle(.red) }
            }
            .formStyle(.grouped)
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Save", action: save).keyboardShortcut(.defaultAction)
            }
            .padding([.horizontal, .bottom], 20)
        }
        .frame(width: 480)
        .onAppear {
            if let o = draft.original {
                site = o.site
                username = o.username
                allowUnencrypted = o.allowUnencrypted
            }
        }
    }

    private func save() {
        let normalized = SiteLogin.normalize(site)
        let user = username.trimmingCharacters(in: .whitespaces)
        if normalized.isEmpty { problem = "Enter the site's address, for example files.example.com."; return }
        if user.isEmpty { problem = "Enter the user name for this site."; return }
        let login = SiteLogin(site: normalized, username: user, allowUnencrypted: allowUnencrypted)
        if others.contains(where: { $0.account == login.account }) {
            problem = "There is already a login for \(normalized)."
            return
        }
        if let original = draft.original, original.account != login.account {
            Keychain.renameAccount(from: original.account, to: login.account)
        }
        if !password.isEmpty, !Keychain.setPassword(password, account: login.account) {
            problem = "The password could not be saved in the Keychain."
            return
        }
        onSave(login)
        dismiss()
    }
}
