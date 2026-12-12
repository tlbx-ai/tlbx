import Foundation

struct LinkOrigin: Equatable {
    static let standard = LinkOrigin("https://lnk.tlbx.ai")!
    let url: URL

    init?(_ input: String) {
        var raw = input.trimmingCharacters(in: .whitespacesAndNewlines)
        if raw.isEmpty { raw = "https://lnk.tlbx.ai" }
        if !raw.contains("://") { raw = "https://" + raw }
        guard !raw.contains("\\"), var parts = URLComponents(string: raw),
            parts.scheme?.lowercased() == "https", parts.user == nil, parts.password == nil,
            let host = parts.host, !host.isEmpty, !host.contains("%"),
            (1...65535).contains(parts.port ?? 443)
        else { return nil }
        parts.scheme = "https"
        parts.host = host.lowercased()
        if parts.port == 443 { parts.port = nil }
        parts.path = ""
        parts.query = nil
        parts.fragment = nil
        guard let url = parts.url, url.host != nil else { return nil }
        self.url = url
    }

    var isAppBound: Bool {
        let domains = Bundle.main.object(forInfoDictionaryKey: "WKAppBoundDomains") as? [String] ?? []
        return domains.contains(url.host ?? "")
    }

    func allows(_ target: URL, workspace: Bool = true) -> Bool {
        guard target.scheme?.lowercased() == "https", target.user == nil, target.password == nil,
            (target.port ?? 443) == (url.port ?? 443),
            let host = target.host?.lowercased(), let base = url.host
        else { return false }
        return host == base || (workspace && host == "workspace." + base)
    }
}
