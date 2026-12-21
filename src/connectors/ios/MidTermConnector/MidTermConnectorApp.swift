import UIKit

@main
final class TlbxApp: UIResponder, UIApplicationDelegate {
    static let supportURL = URL(
        string: "https://github.com/tlbx-ai/tlbx/blob/dev/docs/IOS_SUPPORT.md")!

    func application(
        _ application: UIApplication, configurationForConnecting session: UISceneSession,
        options: UIScene.ConnectionOptions
    ) -> UISceneConfiguration {
        let config = UISceneConfiguration(name: nil, sessionRole: session.role)
        config.delegateClass = LinkScene.self
        return config
    }
}

final class LinkScene: UIResponder, UIWindowSceneDelegate {
    var window: UIWindow?
    private var showSettingsOnActivation = false
    private let controller = LinkController()
    private let appLock = AppLock()
    private var pendingURL: URL?

    func scene(
        _ scene: UIScene, willConnectTo session: UISceneSession, options: UIScene.ConnectionOptions
    ) {
        guard let scene = scene as? UIWindowScene else { return }
        let window = UIWindow(windowScene: scene)
        self.window = window
        if options.shortcutItem != nil {
            showSettingsOnActivation = true
        } else if let url = options.userActivities.first?.webpageURL {
            pendingURL = url
        }
        // Start WebKit as the scene connects, but never start a locked workspace
        // until device authentication has completed.
        if appLock.locked {
            window.rootViewController = UIViewController()
            window.makeKeyAndVisible()
            appLock.obscure(scene)
        } else {
            window.rootViewController = controller
            window.makeKeyAndVisible()
        }
    }

    func windowScene(
        _ windowScene: UIWindowScene, performActionFor shortcutItem: UIApplicationShortcutItem,
        completionHandler: @escaping (Bool) -> Void
    ) {
        if window?.isKeyWindow == true && window?.rootViewController === controller {
            controller.settings()
        } else {
            showSettingsOnActivation = true
        }
        completionHandler(true)
    }

    func scene(_ scene: UIScene, continue userActivity: NSUserActivity) {
        if window?.isKeyWindow == true, window?.rootViewController === controller,
            let url = userActivity.webpageURL
        {
            controller.open(url)
        } else {
            pendingURL = userActivity.webpageURL
        }
    }

    func sceneWillResignActive(_ scene: UIScene) {
        appLock.obscure(scene)
    }

    func sceneDidEnterBackground(_ scene: UIScene) {
        appLock.background()
    }

    func sceneDidBecomeActive(_ scene: UIScene) {
        appLock.activate(scene) { [weak self] in
            guard let self, let window = self.window else { return }
            if window.rootViewController !== self.controller {
                window.rootViewController = self.controller
            }
            window.makeKeyAndVisible()
            if let url = self.pendingURL {
                self.pendingURL = nil
                self.controller.open(url)
            }
            if self.showSettingsOnActivation {
                self.showSettingsOnActivation = false
                self.controller.settings()
            }
            self.controller.resume()
        }
    }
}
