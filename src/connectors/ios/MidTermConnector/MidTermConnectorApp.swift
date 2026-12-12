import UIKit

@main
final class TlbxApp: UIResponder, UIApplicationDelegate {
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

    func scene(_ scene: UIScene, willConnectTo session: UISceneSession, options: UIScene.ConnectionOptions) {
        guard let scene = scene as? UIWindowScene else { return }
        let window = UIWindow(windowScene: scene)
        window.rootViewController = controller
        self.window = window
        window.makeKeyAndVisible()
        if options.shortcutItem != nil {
            showSettingsOnActivation = true
        } else if let url = options.userActivities.first?.webpageURL {
            controller.open(url)
        }
    }

    func windowScene(
        _ windowScene: UIWindowScene, performActionFor shortcutItem: UIApplicationShortcutItem,
        completionHandler: @escaping (Bool) -> Void
    ) {
        controller.settings()
        completionHandler(true)
    }

    func scene(_ scene: UIScene, continue userActivity: NSUserActivity) {
        if let url = userActivity.webpageURL { controller.open(url) }
    }

    func sceneDidBecomeActive(_ scene: UIScene) {
        if showSettingsOnActivation {
            showSettingsOnActivation = false
            controller.settings()
        }
        controller.resume()
    }
}
