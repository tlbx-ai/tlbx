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

/// Insets are relative to the safe, keyboard-adjusted content rectangle.
struct WorkspacePanes {
    private(set) var split = false
    private(set) var first = EdgeInsets()
    private(set) var second = EdgeInsets()
    private(set) var single = EdgeInsets()

    init(_ proxy: GeometryProxy) {
        guard #available(iOS 27.1, *),
            let region = proxy.reservedRegions(kind: .division, options: .includeInactive).first
        else { return }
        let size = proxy.size
        let band = region.frame
        let minimumWidth: CGFloat = 270
        // A single Split View window can still report an inactive division. Only a
        // real horizontal fold should stack the panes in a narrow window.
        let vertical = !region.isActive || band.height > band.width
        let extent = vertical ? size.width : size.height
        let start = region.isActive ? (vertical ? band.minX : band.minY) : extent / 2
        let end = region.isActive ? (vertical ? band.maxX : band.maxY) : extent / 2
        guard start < extent, end > 0 else { return }
        var before = EdgeInsets()
        var after = EdgeInsets()
        if vertical {
            before.trailing = extent - start
            after.leading = end
        } else {
            before.bottom = extent - start
            after.top = end
        }

        // If the keyboard leaves too little room for two panes, use the larger side.
        let minimum: CGFloat = vertical ? minimumWidth : 150
        if min(start, extent - end) >= minimum {
            split = true
            first = before
            second = after
        } else if region.isActive {
            single = start >= extent - end ? before : after
        }
    }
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
            GeometryReader { proxy in
                let panes = WorkspacePanes(proxy)
                if panes.split {
                    let topHeight = proxy.size.height - panes.first.bottom
                    let bottomHeight = proxy.size.height - panes.second.top
                    ZStack {
                        column(minHeight: model.connections.isEmpty ? topHeight : nil) { computers }
                            .padding(panes.first)
                        column(minHeight: bottomHeight) { actions }
                            .padding(panes.second)
                    }
                } else {
                    column {
                        computers
                        actions
                    }
                    .padding(panes.single)
                }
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

    private func column<Content: View>(
        minHeight: CGFloat? = nil, @ViewBuilder content: () -> Content
    ) -> some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 22, content: content)
                .frame(maxWidth: 520).padding(.horizontal, 24).padding(.bottom)
                .frame(maxWidth: .infinity, minHeight: minHeight)
        }
    }

    @ViewBuilder private var computers: some View {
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
            Text("tlbx Hosts").font(.largeTitle.bold())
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
                        Text("No tlbx hosts yet").foregroundStyle(.secondary)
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
    }

    @ViewBuilder private var actions: some View {
        if model.unavailable {
            Text("Link is unavailable. Check your connection and try again.")
                .foregroundStyle(.secondary)
            Button("Retry") { model.controller?.refresh() }
        }
        VStack(spacing: 12) {
            Button {
                pairing = true
            } label: {
                Label("Connect to a Scope", systemImage: "plus")
                    .lineLimit(nil).fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity)
            }
            .buttonStyle(.borderedProminent).foregroundStyle(.black)
            Button {
                demo = true
            } label: {
                Label("Explore demo workspace", systemImage: "play.circle")
                    .lineLimit(nil).fixedSize(horizontal: false, vertical: true)
                    .frame(maxWidth: .infinity)
            }.buttonStyle(.bordered)
        }.controlSize(.large).font(.headline)
        if model.connections.isEmpty && verticalSize != .compact {
            Text(
                "The demo runs locally with sample data. No computer or account is required."
            )
            .foregroundStyle(.secondary).font(.footnote).multilineTextAlignment(.center)
            .frame(maxWidth: .infinity)
        }
        ViewThatFits(in: .horizontal) {
            HStack {
                privacy
                Spacer(minLength: 12)
                manage
            }
            VStack(alignment: .leading, spacing: 16) {
                privacy
                manage
            }
        }.font(.subheadline)
    }

    private var privacy: some View {
        NavigationLink("Privacy") { PrivacyDetails() }
    }

    private var manage: some View {
        Button("Manage in Link") { model.controller?.manage() }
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
            Link("Support", destination: TlbxApp.supportURL)
        }.navigationTitle("Privacy")
    }
}
