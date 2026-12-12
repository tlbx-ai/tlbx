import SwiftUI

struct LinkSettings: View {
    @State var server: String
    let connect: (LinkOrigin, Bool, Bool) -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var confirmReset = false

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    TextField("https://lnk.tlbx.ai", text: $server)
                        .keyboardType(.URL).textInputAutocapitalization(.never)
                        .autocorrectionDisabled().accessibilityLabel("Link Server")
                } header: {
                    Text("Link Server")
                } footer: {
                    if LinkOrigin(server) == nil {
                        Text("Enter a valid HTTPS server address without credentials.").foregroundStyle(.red)
                    } else if LinkOrigin(server)?.isAppBound == false {
                        Text(
                            "This build can open the overview, but workspaces need a build configured for this domain."
                        ).foregroundStyle(.orange)
                    } else {
                        Text("Leave blank to use https://lnk.tlbx.ai.")
                    }
                }
                Section {
                    Button("Save & Open tlbx Link") { open() }
                    Button("Open Scopes Overview") { open(overview: true) }
                } footer: {
                    Text(
                        "To join a scope, choose “+ Add Browser” on your desktop and paste the invite in Link. Encryption keys stay on this device."
                    )
                }
                .disabled(LinkOrigin(server) == nil)
                Section {
                    Button("Reset saved scopes & keys", role: .destructive) { confirmReset = true }
                        .alert("Reset Link data?", isPresented: $confirmReset) {
                            Button("Cancel", role: .cancel) {}
                            Button("Reset", role: .destructive) { open(overview: true, reset: true) }
                        } message: {
                            Text(
                                "All local keys, scopes, cookies and website data for every server in this app will be erased. You may need a new invite to reconnect."
                            )
                        }
                }
                .disabled(LinkOrigin(server) == nil)
            }
            .navigationTitle("Link Settings")
            .toolbar { ToolbarItem(placement: .cancellationAction) { Button("Cancel") { dismiss() } } }
        }
    }

    private func open(overview: Bool = false, reset: Bool = false) {
        guard let origin = LinkOrigin(server) else { return }
        connect(origin, overview, reset)
    }
}
