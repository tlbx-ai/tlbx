import UIKit
import WebKit

private final class LinkWebView: WKWebView {
    override var inputAccessoryView: UIView? { nil }
}

@MainActor
final class LinkBrowser: NSObject, WKNavigationDelegate, WKUIDelegate, WKDownloadDelegate, WKScriptMessageHandler {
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
        web = LinkWebView(frame: .zero, configuration: config)
        super.init()
        if config.limitsNavigationsToAppBoundDomains {
            let scripts = config.userContentController
            scripts.add(self, contentWorld: .defaultClient, name: "tlbxChrome")
            scripts.addUserScript(
                WKUserScript(
                    source: Self.workspaceLayout, injectionTime: .atDocumentEnd,
                    forMainFrameOnly: false, in: .defaultClient))
        }
        web.navigationDelegate = self
        web.uiDelegate = self
        web.isOpaque = false
        web.scrollView.contentInsetAdjustmentBehavior = .never
        web.scrollView.bounces = false
        web.scrollView.keyboardDismissMode = .onDrag
        web.allowsBackForwardNavigationGestures = true
        // Link changes machines with history.pushState, without a new document.
        location = web.observe(\.url) { [weak self] view, _ in
            MainActor.assumeIsolated {
                guard let self, let url = view.url, !view.isLoading else { return }
                self.session.record(url)
                if self.session.origin.allows(url, workspace: false) && (url.path == "/" || url.path.isEmpty) {
                    self.owner?.theme(view.underPageBackgroundColor)
                }
            }
        }
        background = web.observe(\.underPageBackgroundColor) { [weak self] view, _ in
            MainActor.assumeIsolated { self?.owner?.theme(view.underPageBackgroundColor) }
        }
    }

    private var workspaceFrame: WKFrameInfo?
    private var promptOnly = false

    func setPromptOnly(_ enabled: Bool) {
        guard enabled != promptOnly else { return }
        promptOnly = enabled
        updatePromptLayout()
    }

    private func updatePromptLayout() {
        guard let workspaceFrame else { return }
        web.callAsyncJavaScript(
            "document.documentElement.toggleAttribute('data-tlbx-prompt-only', enabled)",
            arguments: ["enabled": promptOnly], in: workspaceFrame, in: .defaultClient, completionHandler: nil)
    }

    // Link embeds the server across origins. Run in WebKit's isolated world in the
    // actual terminal document and send only its two resolved chrome colors to UIKit.
    private static let workspaceLayout = """
        (() => {
          const app = document.querySelector('#app.terminal-page');
          const header = document.querySelector('#mobile-topbar');
          if (!app || !header) return;
          const style = document.createElement('style');
          style.textContent = `
            #app.terminal-page { padding-bottom: 0 !important; }
            @media (max-width: 768px) {
              #app .adaptive-footer-dock:not([data-composer-expanded="true"]) { padding-bottom: 4px; }
            }
            #app .smart-input-textarea, #app .smart-input-rich-composer .ProseMirror {
              font-size: max(16px, var(--terminal-font-size, 16px)) !important;
            }
          `;
          // Keep the live editor and its selection intact across rotations.
          const dock = '#adaptive-footer-dock:has(.smart-input-editor:focus-within)';
          const focus = 'html[data-tlbx-prompt-only] ' + dock;
          style.textContent += `
            ${focus} {
              position: fixed !important; inset: 0 !important; z-index: 1250;
              width: 100% !important; height: 100% !important; max-height: none !important;
              padding: 4px !important; background: var(--bg-terminal); overflow: hidden;
            }
            ${focus} > :not(#adaptive-footer-primary),
            ${focus} .smart-input-docked > :not(.smart-input-row) { display:none !important; }
            ${focus} :is(#adaptive-footer-primary,.smart-input-docked.visible,.smart-input-row,
              .smart-input-editor,.smart-input-textarea-shell,.smart-input-rich-composer) {
              height: 100% !important; max-height:none !important; min-height:0 !important;
              box-sizing:border-box;
            }
            ${focus} :is(.ProseMirror,textarea.smart-input-textarea) {
              min-height:0 !important; height:100% !important; max-height:none !important;
              overflow-y:auto; box-sizing:border-box;
            }
            ${focus} .smart-input-row-tools-open .smart-input-tools-surface:not([hidden]) {
              inset: auto 0 44px auto; max-height: calc(100% - 44px);
              overflow-y: auto; box-sizing: border-box;
            }
            .tlbx-dismiss-keyboard { display:none; }
            ${focus} .tlbx-dismiss-keyboard {
              display:grid; place-items:center; position:absolute; top:4px; right:4px;
              width:44px; height:40px; background:transparent; color:var(--text-primary);
              border:0; z-index:3; padding:0;
            }
          `;
          document.addEventListener('focusin', e => {
            const row = e.target.closest('.smart-input-editor')?.closest('.smart-input-row');
            if (!row || row.querySelector('.tlbx-dismiss-keyboard')) return;
            const close = document.createElement('button');
            close.type = 'button';
            close.className = 'tlbx-dismiss-keyboard';
            close.setAttribute('aria-label', navigator.language.startsWith('de') ? 'Tastatur ausblenden' : 'Dismiss keyboard');
            close.innerHTML = '<svg width="23" height="23" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"><rect x="2" y="3" width="20" height="13" rx="2"/><path d="M6 7h.1M10 7h.1M14 7h.1M18 7h.1M6 10h.1M10 10h.1M14 10h.1M18 10h.1M9 13h6M9 19l3 2 3-2"/></svg>';
            close.onpointerdown = event => event.preventDefault();
            close.onclick = () => document.activeElement?.blur();
            row.append(close);
          });
          document.head.append(style);
          const canvas = document.createElement('canvas');
          canvas.width = canvas.height = 1;
          const ctx = canvas.getContext('2d');
          let pending = false, previous = '';
          function sync() {
            pending = false;
            const css = getComputedStyle(app);
            const base = css.getPropertyValue('--bg-terminal').trim() || '#0b0d12';
            const headerColor = getComputedStyle(header).backgroundColor;
            const footerColor = css.getPropertyValue('--terminal-ui-background').trim() || base;
            const key = [base,headerColor,footerColor].join('|');
            if (previous === key) return;
            previous = key;
            function rgb(color) {
              ctx.fillStyle = '#0b0d12';
              ctx.fillRect(0,0,1,1);
              for (const layer of [base, color]) {
                ctx.fillStyle = layer;
                ctx.fillRect(0,0,1,1);
              }
              return Array.from(ctx.getImageData(0,0,1,1).data).slice(0,3);
            }
            window.webkit.messageHandlers.tlbxChrome.postMessage([rgb(headerColor),rgb(footerColor)]);
          }
          function schedule() {
            if (!pending) { pending = true; requestAnimationFrame(sync); }
          }
          const observer = new MutationObserver(schedule);
          for (const node of [document.documentElement, document.body, app, header])
            observer.observe(node, {attributes:true, attributeFilter:['class','style','data-theme']});
          window.addEventListener('resize', schedule);
          window.addEventListener('pageshow', schedule);
          window.addEventListener('load', schedule);
          schedule();
        })();
        """

    func userContentController(
        _ userContentController: WKUserContentController, didReceive message: WKScriptMessage
    ) {
        guard let url = message.frameInfo.request.url, session.origin.allows(url),
            let colors = message.body as? [[Int]], colors.count == 2,
            colors.allSatisfy({ $0.count == 3 && $0.allSatisfy { (0...255).contains($0) } })
        else { return }
        func color(_ rgb: [Int]) -> UIColor {
            UIColor(
                red: CGFloat(rgb[0]) / 255, green: CGFloat(rgb[1]) / 255, blue: CGFloat(rgb[2]) / 255, alpha: 1)
        }
        workspaceFrame = message.frameInfo
        updatePromptLayout()
        owner?.applyChrome(top: color(colors[0]), bottom: color(colors[1]))
    }

    func stop() {
        web.configuration.userContentController.removeScriptMessageHandler(
            forName: "tlbxChrome", contentWorld: .defaultClient)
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
