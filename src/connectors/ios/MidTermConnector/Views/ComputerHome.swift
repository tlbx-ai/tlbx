import SwiftUI

struct Computer: Identifiable {
    let scope: String
    let node: String
    let name: String
    let platform: String
    let online: Bool
    var id: String { scope + "/" + node }
}

struct Connection: Identifiable {
    let id: String
    let name: String
    let computers: [Computer]
}

@MainActor
final class ComputerModel: ObservableObject {
    weak var controller: LinkController?
    @Published var connections: [Connection] = []
    @Published var ready = false
    @Published var unavailable = false
}

struct ComputerHome: View {
    @ObservedObject var model: ComputerModel
    @Environment(\.verticalSizeClass) private var verticalSize
    @State private var demo = false
    @State private var pairing = false
    @State private var remove: Connection?
    private let accent = Color(red: 0.53, green: 0.68, blue: 1)
    private let canvas = Color(red: 11 / 255, green: 13 / 255, blue: 18 / 255)

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 22) {
                    if model.connections.isEmpty {
                        VStack(spacing: 18) {
                            if verticalSize != .compact, let icon = UIImage(named: "AppIcon60x60") {
                                Image(uiImage: icon).resizable().frame(width: 86, height: 86)
                                    .clipShape(RoundedRectangle(cornerRadius: 19))
                                    .accessibilityHidden(true)
                            }
                            Text("Your development workspace").font(
                                verticalSize == .compact ? .title2.bold() : .largeTitle.bold())
                            Text(
                                "Run terminals, review changes and follow agents on your computers."
                            )
                            .foregroundStyle(.secondary).font(.body).lineSpacing(3)
                        }
                        .multilineTextAlignment(.center).padding(
                            .vertical, verticalSize == .compact ? 0 : 24
                        )
                        .frame(maxWidth: .infinity)
                    } else {
                        Text("Computers").font(.largeTitle.bold())
                        ForEach(model.connections) { group in
                            VStack(alignment: .leading, spacing: 8) {
                                HStack {
                                    Text(verbatim: group.name).font(.headline)
                                    Spacer()
                                    Menu {
                                        Button("Remove connection", role: .destructive) {
                                            remove = group
                                        }
                                    } label: {
                                        Image(systemName: "ellipsis.circle").frame(
                                            width: 44, height: 44)
                                    }.accessibilityLabel("Manage connections")
                                }
                                if group.computers.isEmpty {
                                    Text("No computers yet").foregroundStyle(.secondary)
                                }
                                ForEach(group.computers) { computer in
                                    Button {
                                        model.controller?.select(computer)
                                    } label: {
                                        HStack(spacing: 14) {
                                            Image(systemName: "desktopcomputer").font(.title2)
                                                .foregroundStyle(accent)
                                            VStack(alignment: .leading, spacing: 5) {
                                                Text(verbatim: computer.name).font(.headline)
                                                HStack(spacing: 6) {
                                                    Circle().fill(
                                                        computer.online && model.ready
                                                            ? .green : .gray
                                                    )
                                                    .frame(width: 7, height: 7)
                                                    if computer.online && model.ready {
                                                        Text("Online")
                                                    } else {
                                                        Text("Offline")
                                                    }
                                                    Text(verbatim: computer.platform)
                                                }.font(.caption).foregroundStyle(.secondary)
                                            }
                                            Spacer()
                                            if computer.online && model.ready {
                                                Image(systemName: "chevron.right")
                                            }
                                        }.padding().background(
                                            .white.opacity(0.06),
                                            in: RoundedRectangle(cornerRadius: 15))
                                    }.buttonStyle(.plain).disabled(!computer.online || !model.ready)
                                }
                            }
                        }
                    }
                    if model.unavailable {
                        Text("Link is unavailable. Check your connection and try again.")
                            .foregroundStyle(
                                .secondary)
                        Button("Retry") { model.controller?.refresh() }
                    }
                    VStack(spacing: 12) {
                        Button {
                            pairing = true
                        } label: {
                            Label("Connect a computer", systemImage: "plus").frame(
                                maxWidth: .infinity)
                        }
                        .buttonStyle(.borderedProminent).foregroundStyle(.black)
                        Button {
                            demo = true
                        } label: {
                            Label("Explore demo workspace", systemImage: "play.circle").frame(
                                maxWidth: .infinity)
                        }.buttonStyle(.bordered)
                    }.controlSize(.large).font(.headline)
                    if model.connections.isEmpty && verticalSize != .compact {
                        Text(
                            "The demo runs locally with sample data. No computer or account is required."
                        )
                        .foregroundStyle(.secondary).font(.footnote).multilineTextAlignment(.center)
                        .frame(maxWidth: .infinity)
                    }
                    HStack {
                        NavigationLink("Privacy") { PrivacyDetails() }
                        Spacer()
                        Button("Manage in Link") { model.controller?.manage() }
                    }.font(.subheadline)
                }
                .frame(maxWidth: 520).padding(.horizontal, 24).padding(.bottom)
                .frame(maxWidth: .infinity)
            }
            .background(canvas.ignoresSafeArea())
            .refreshable { model.controller?.refresh() }
            .navigationTitle("tlbx")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .primaryAction) {
                    Button {
                        model.controller?.settings()
                    } label: {
                        Label("Settings", systemImage: "gearshape")
                    }
                }
            }
            .sheet(isPresented: $pairing) { Pairing(model: model).preferredColorScheme(.dark) }
            .fullScreenCover(isPresented: $demo) { DemoWorkspace() }
            .alert(
                "Remove this connection and its local keys from this device?",
                isPresented: Binding(
                    get: { remove != nil }, set: { if !$0 { remove = nil } }), presenting: remove
            ) { group in
                Button("Remove", role: .destructive) { model.controller?.remove(group.id) }
                Button("Cancel", role: .cancel) {}
            } message: { _ in
                Text("Keep your recovery key before removing a connection.")
            }
        }
        .tint(accent).preferredColorScheme(.dark)
    }
}

struct PrivacyDetails: View {
    var body: some View {
        List {
            Section("On this device") {
                Text(
                    "Connection keys and website data stay in this app. Reset Link data to remove them. This does not erase files or history on your computer."
                )
            }
            Section("Link and your computer") {
                Text(
                    "Link routes encrypted traffic and handles connection metadata and public keys. Your computer processes commands, files and session history."
                )
            }
            Section("Connection data") {
                Text(
                    "Your chosen Link operator processes network addresses and connection metadata. Its retention policy applies. Contact the operator to request deletion."
                )
                Text(
                    "Disconnecting here only removes this device’s local access. Use Link on your computer to revoke access."
                )
            }
            Section("AI providers") {
                Text(
                    "Your computer may send prompts, files and context to its configured AI provider. Check the provider before sharing sensitive data. Commands in a terminal can also send data."
                )
            }
            Section("Camera and microphone") {
                Text(
                    "Scan codes on this device. Audio and video are shared only when you choose to use those features."
                )
            }
            Link(
                "Open the privacy policy",
                destination: URL(
                    string: "https://github.com/tlbx-ai/tlbx/blob/dev/docs/IOS_PRIVACY.md")!)
            Link("Website privacy policy", destination: URL(string: "https://tlbx.ai/privacy")!)
            Link("Support", destination: URL(string: "https://github.com/tlbx-ai/tlbx/issues")!)
        }.navigationTitle("Privacy")
    }
}
