import UIKit
import WebKit

@MainActor
final class LinkBrowser: NSObject, WKNavigationDelegate, WKUIDelegate, WKDownloadDelegate {
    let web: WKWebView
    private let session: LinkSession
    private weak var owner: LinkController?
    private var location: NSKeyValueObservation?
    private var background: NSKeyValueObservation?
    private var downloads: [WKDownload: URL] = [:]
    private var recovering = false

    init(session: LinkSession, owner: LinkController) {
        self.owner = owner
        self.session = session
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .default()
        config.applicationNameForUserAgent = "tlbx-ios/3.0"
        config.allowsInlineMediaPlayback = true
        config.mediaTypesRequiringUserActionForPlayback = []
        // The workspace iframe uses a service worker to serve the encrypted session.
        config.limitsNavigationsToAppBoundDomains = session.origin.isAppBound
        // Keep the Link launcher usable with the iPhone keyboard without disabling pinch zoom.
        // Leave the terminal iframe in charge of its own viewport.
        let layout = """
            if (document.querySelector('#workspace-host')) {
              const style = document.createElement('style');
              style.textContent = `
                input, textarea, select { font-size: max(16px, 1em) !important; }
                .modal { height: var(--ios-height); top: var(--ios-top); bottom: auto; }
                .modal-box { max-height: 100%; overflow-y: auto; }
                @media (max-width: 500px) {
                  .topbar { flex-direction: column; padding: 10px 12px; gap: 8px; }
                  .topbar-right { flex-wrap: wrap; justify-content: center; }
                  .sec-popover { max-width: calc(100vw - 32px); right: 16px; }
                }
              `;
              document.head.append(style);
              const viewport = window.visualViewport;
              function resize() {
                document.documentElement.style.setProperty('--ios-height', viewport.height + 'px');
                document.documentElement.style.setProperty('--ios-top', viewport.offsetTop + 'px');
              }
              viewport.addEventListener('resize', resize);
              viewport.addEventListener('scroll', resize);
              resize();
            }
            """
        if config.limitsNavigationsToAppBoundDomains {
            config.userContentController.addUserScript(
                WKUserScript(
                    source: layout, injectionTime: .atDocumentEnd,
                    forMainFrameOnly: true, in: .defaultClient))
        }
        web = WKWebView(frame: .zero, configuration: config)
        super.init()
        web.navigationDelegate = self
        web.uiDelegate = self
        web.isOpaque = false
        web.scrollView.contentInsetAdjustmentBehavior = .never
        web.scrollView.bounces = false
        web.allowsBackForwardNavigationGestures = true
        // Link changes machines with history.pushState, without a new document.
        location = web.observe(\.url) { [weak self] view, _ in
            MainActor.assumeIsolated {
                if let url = view.url, !view.isLoading { self?.session.record(url) }
            }
        }
        background = web.observe(\.underPageBackgroundColor) { [weak self] view, _ in
            MainActor.assumeIsolated { self?.owner?.theme(view.underPageBackgroundColor) }
        }
    }

    func stop() {
        location = nil
        background = nil
        web.navigationDelegate = nil
        web.uiDelegate = nil
        web.stopLoading()
        web.removeFromSuperview()
        for (download, file) in downloads {
            download.cancel { _ in try? FileManager.default.removeItem(at: file.deletingLastPathComponent()) }
        }
        downloads.removeAll()
    }

    func webView(
        _ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
        decisionHandler: @escaping (WKNavigationActionPolicy) -> Void
    ) {
        guard let url = action.request.url else { return decisionHandler(.cancel) }
        if action.shouldPerformDownload && (session.origin.allows(url) || url.scheme == "blob") {
            return decisionHandler(.download)
        }
        if action.targetFrame?.isMainFrame == false { return decisionHandler(.allow) }
        if session.origin.allows(url) {
            if action.targetFrame == nil {
                decisionHandler(.cancel)
                web.load(action.request)
            } else {
                decisionHandler(.allow)
            }
            return
        }
        decisionHandler(.cancel)
        if ["https", "http", "mailto", "tel"].contains(url.scheme?.lowercased() ?? "") {
            if action.navigationType == .linkActivated || action.targetFrame == nil {
                UIApplication.shared.open(url)
            } else if web.url == nil || web.isLoading {
                owner?.failed("The server redirected outside tlbx Link.")
            }
        }
    }

    func webView(
        _ webView: WKWebView, decidePolicyFor response: WKNavigationResponse,
        decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void
    ) {
        let disposition = (response.response as? HTTPURLResponse)?.value(forHTTPHeaderField: "Content-Disposition")
        if response.isForMainFrame {
            guard let url = response.response.url, session.origin.allows(url) else {
                owner?.failed("The server redirected outside tlbx Link.")
                return decisionHandler(.cancel)
            }
            if let http = response.response as? HTTPURLResponse, http.statusCode >= 400 {
                owner?.failed(
                    "HTTP \(http.statusCode) · \(HTTPURLResponse.localizedString(forStatusCode: http.statusCode))")
                return decisionHandler(.cancel)
            }
        }
        decisionHandler(
            !response.canShowMIMEType || disposition?.lowercased().hasPrefix("attachment") == true
                ? .download : .allow)
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        recovering = false
        if let url = web.url { session.record(url) }
        owner?.loaded()
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        let ns = error as NSError
        if ns.domain == NSURLErrorDomain && ns.code == NSURLErrorCancelled { return }
        if ns.domain == "WebKitErrorDomain" && ns.code == 102 { return }
        owner?.failed(error.localizedDescription)
    }

    func webView(
        _ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error
    ) {
        self.webView(webView, didFail: navigation, withError: error)
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        if recovering {
            owner?.failed("The web content process stopped.")
            return
        }
        recovering = true
        owner?.open(session.target)
    }

    func webView(
        _ webView: WKWebView, requestMediaCapturePermissionFor origin: WKSecurityOrigin,
        initiatedByFrame frame: WKFrameInfo, type: WKMediaCaptureType,
        decisionHandler: @escaping (WKPermissionDecision) -> Void
    ) {
        let port = origin.port == 0 ? 443 : origin.port
        guard let url = URL(string: "\(origin.protocol)://\(origin.host):\(port)"),
            session.origin.allows(url)
        else { return decisionHandler(.deny) }
        decisionHandler(.prompt)
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        download.delegate = self
    }

    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) {
        download.delegate = self
    }

    func download(
        _ download: WKDownload, decideDestinationUsing response: URLResponse, suggestedFilename: String,
        completionHandler: @escaping (URL?) -> Void
    ) {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let name = (suggestedFilename as NSString).lastPathComponent
        guard !["", "/", ".", ".."].contains(name) else { return completionHandler(nil) }
        do {
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
            let file = directory.appendingPathComponent(name)
            downloads[download] = file
            completionHandler(file)
        } catch { completionHandler(nil) }
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let file = downloads.removeValue(forKey: download) else { return }
        let sheet = UIActivityViewController(activityItems: [file], applicationActivities: nil)
        sheet.popoverPresentationController?.sourceView = web
        sheet.popoverPresentationController?.sourceRect = CGRect(
            x: web.bounds.midX, y: web.bounds.midY, width: 1, height: 1)
        sheet.completionWithItemsHandler = { _, _, _, _ in
            try? FileManager.default.removeItem(at: file.deletingLastPathComponent())
        }
        owner?.present(sheet, animated: true)
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        if let file = downloads.removeValue(forKey: download) {
            try? FileManager.default.removeItem(at: file.deletingLastPathComponent())
        }
        let alert = UIAlertController(
            title: "Download failed", message: error.localizedDescription, preferredStyle: .alert)
        alert.addAction(UIAlertAction(title: "OK", style: .default))
        owner?.present(alert, animated: true)
    }
}
