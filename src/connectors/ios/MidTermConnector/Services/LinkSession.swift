import Foundation

// WebKit owns all credentials and WebCrypto keys. Never persist an invite, query or fragment here.
final class LinkSession {
    private let defaults: UserDefaults
    private(set) var origin: LinkOrigin

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        origin = LinkOrigin(defaults.string(forKey: "link.origin") ?? "") ?? .standard
    }

    var target: URL {
        let path = defaults.string(forKey: "link.path") ?? "/"
        guard path.hasPrefix("/"), !path.hasPrefix("//"),
            let url = URL(string: origin.url.absoluteString + path),
            origin.allows(url, workspace: false)
        else { return origin.url }
        return url
    }

    func select(_ next: LinkOrigin, overview: Bool) {
        if next != origin || overview { defaults.removeObject(forKey: "link.path") }
        origin = next
        defaults.set(next.url.absoluteString, forKey: "link.origin")
    }

    func record(_ url: URL) {
        guard origin.allows(url, workspace: false) else { return }
        let parts = url.path(percentEncoded: true).split(separator: "/")
        guard let first = parts.first, first != "index.html" else {
            defaults.removeObject(forKey: "link.path")
            return
        }
        guard parts.count <= 2, !["api", "__connect", "ws", "workspace.html", "p", "c"].contains(String(first))
        else { return }
        defaults.set("/" + parts.joined(separator: "/"), forKey: "link.path")
    }
}
