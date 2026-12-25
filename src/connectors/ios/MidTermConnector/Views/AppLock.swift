import LocalAuthentication
import SwiftUI

@MainActor
final class AppLock {
    static let key = "tlbx.lock"
    static let graceKey = "tlbx.lock.graceSeconds"
    private var cover: UIWindow?
    private var pending = false
    private var onAccess: (() -> Void)?
    private(set) var locked = UserDefaults.standard.bool(forKey: AppLock.key)
    private var backgroundedAt: Date?

    private static var graceSeconds: TimeInterval {
        if UserDefaults.standard.object(forKey: graceKey) == nil { return 60 }
        return max(0, min(900, UserDefaults.standard.double(forKey: graceKey)))
    }

    static func verify() async throws {
        let context = LAContext()
        guard
            try await context.evaluatePolicy(
                .deviceOwnerAuthentication, localizedReason: String(localized: "Unlock tlbx")
            )
        else { throw LAError(.authenticationFailed) }
    }

    func obscure(_ scene: UIScene) {
        guard let scene = scene as? UIWindowScene, cover == nil else { return }
        let window = UIWindow(windowScene: scene)
        window.windowLevel = .alert + 1
        let controller = UIHostingController(rootView: LockScreen { [weak self] in self?.unlock() })
        controller.overrideUserInterfaceStyle = .dark
        window.rootViewController = controller
        window.makeKeyAndVisible()
        cover = window
    }

    func background() {
        backgroundedAt = Date()
        locked = UserDefaults.standard.bool(forKey: Self.key)
    }

    func activate(_ scene: UIScene, onAccess: @escaping () -> Void) {
        self.onAccess = onAccess
        if locked, let bg = backgroundedAt, Self.graceSeconds > 0, Date().timeIntervalSince(bg) < Self.graceSeconds {
            locked = false
        }
        backgroundedAt = nil
        if locked {
            obscure(scene)
            unlock()
        } else {
            reveal()
        }
    }

    private func reveal() {
        cover?.isHidden = true
        cover = nil
        let callback = onAccess
        onAccess = nil
        callback?()
    }

    private func unlock() {
        guard !pending else { return }
        pending = true
        Task {
            defer { pending = false }
            do {
                try await Self.verify()
                guard cover?.windowScene?.activationState != .background else { return }
                locked = false
                reveal()
            } catch {
                // Leave the opaque cover in place, including after cancellation.
            }
        }
    }
}

private struct LockScreen: View {
    let unlock: () -> Void
    var body: some View {
        VStack(spacing: 24) {
            Image(systemName: "lock.fill").font(.largeTitle)
            Button("Unlock tlbx", action: unlock).buttonStyle(.borderedProminent)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(Color.black.ignoresSafeArea())
    }
}
