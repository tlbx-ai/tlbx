import SwiftUI

struct LinkSettings: View {
    @State var server: String
    let connect: (LinkOrigin, Bool, Bool) -> Void
    let revoke: (() async -> Bool)?
    @Environment(\.dismiss) private var dismiss
    @State private var confirmReset = false
    @State private var revoked = false
    @State private var lockError: String?
    @AppStorage(AppLock.key) private var locked = false
    @AppStorage(AppLock.graceKey) private var lockGraceSeconds: Double = 60

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    Button("Show tlbx Hosts") { connect(.init(server) ?? .standard, true, false) }
                        .disabled(LinkOrigin(server)?.isAppBound != true)
                    NavigationLink("Privacy") { PrivacyDetails() }
                    Link("Support", destination: TlbxApp.supportURL)
                }
                Section {
                    Toggle(
                        "Lock app",
                        isOn: Binding(
                            get: { locked },
                            set: { enabled in
                                Task {
                                    do {
                                        try await AppLock.verify()
                                        locked = enabled
                                        lockError = nil
                                    } catch { lockError = error.localizedDescription }
                                }
                            }))
                    if let lockError { Text(lockError).foregroundStyle(.orange) }
                    if locked {
                        Picker("Lock grace period", selection: $lockGraceSeconds) {
                            Text("Immediate").tag(0.0)
                            Text("1 minute").tag(60.0)
                            Text("5 minutes").tag(300.0)
                            Text("15 minutes").tag(900.0)
                        }
                    }
                    if let revoke {
                        Button("Revoke AI permissions") { Task { revoked = await revoke() } }
                        if revoked { Text("Permissions revoked").foregroundStyle(.secondary) }
                    }
                } header: {
                    Text("Privacy & security")
                } footer: {
                    Text("Unlock with Face ID, Touch ID or your device passcode.")
                }
                Section {
                    TextField("https://lnk.tlbx.ai", text: $server)
                        .keyboardType(.URL).textInputAutocapitalization(.never)
                        .autocorrectionDisabled().accessibilityLabel("Link server")
                    Button("Open Link") {
                        if let origin = LinkOrigin(server) { connect(origin, false, false) }
                    }.disabled(LinkOrigin(server)?.isAppBound != true)
                } header: {
                    Text("Link server")
                } footer: {
                    if LinkOrigin(server) == nil {
                        Text("Enter a valid HTTPS address.").foregroundStyle(.orange)
                    } else if LinkOrigin(server)?.isAppBound == false {
                        Text("This server is not configured for workspaces in this build.")
                            .foregroundStyle(
                                .orange)
                    }
                }
                Section {
                    Button("Reset Link data", role: .destructive) { confirmReset = true }
                        .alert("Reset Link data", isPresented: $confirmReset) {
                            Button("Cancel", role: .cancel) {}
                            Button("Reset", role: .destructive) { connect(.standard, true, true) }
                        } message: {
                            Text(
                                "Reset removes all saved connections, keys, cookies and website data from this app. Save your recovery keys first."
                            )
                        }
                    LabeledContent(
                        "App version",
                        value: Bundle.main.object(
                            forInfoDictionaryKey: "CFBundleShortVersionString") as? String
                            ?? "")
                }
            }
            .navigationTitle("Link Settings")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Close") { dismiss() } }
            }
        }
    }
}
