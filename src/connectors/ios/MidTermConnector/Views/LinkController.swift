import SwiftUI
import WebKit

struct DisplayDivision: Equatable {
    let frame: CGRect
    let active: Bool
    var vertical: Bool { frame.height > frame.width }
}

private final class LinkViewport: UIView {
    private(set) var division: DisplayDivision?

    override func updateConstraints() {
        // UIKit tracks this read even when the fold changes without a bounds change.
        if #available(iOS 27.1, *) {
            let next = reservedRegions(kind: .division, options: .includeInactive).first.map {
                DisplayDivision(frame: $0.frame, active: $0.isActive)
            }
            if next != division {
                division = next
                setNeedsLayout()
            }
        }
        super.updateConstraints()
    }
}

final class LinkController: UIViewController {
    private let session = LinkSession()
    private var browser: LinkBrowser?
    private let model = ComputerModel()
    private var home: UIHostingController<ComputerHome>?
    private var homeVisible: Bool { home?.viewIfLoaded?.isHidden == false }
    private let connecting = UIActivityIndicatorView(style: .medium)
    private let portalBack = UIButton(type: .system)
    private var portalTop: NSLayoutConstraint?
    private var managing = false
    private var timeout: Task<Void, Never>?
    private let viewport = LinkViewport()
    private let commandKeys = UIStackView()
    private let arrowKeys = UIStackView()
    private var webBottom: NSLayoutConstraint?
    private var terminalFocused = false
    var origin: LinkOrigin { session.origin }
    private static let launchColor = UIColor(
        red: 11 / 255, green: 13 / 255, blue: 18 / 255, alpha: 1)
    private let bottomFill = UIView()
    private var statusStyle: UIStatusBarStyle = .lightContent
    override var preferredStatusBarStyle: UIStatusBarStyle { statusStyle }

    override func loadView() {
        view = viewport
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        overrideUserInterfaceStyle = .dark
        view.backgroundColor = Self.launchColor
        bottomFill.isUserInteractionEnabled = false
        bottomFill.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(bottomFill)
        NSLayoutConstraint.activate([
            bottomFill.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            bottomFill.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            bottomFill.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.bottomAnchor),
            bottomFill.bottomAnchor.constraint(equalTo: view.bottomAnchor),
        ])
        model.controller = self
        connecting.translatesAutoresizingMaskIntoConstraints = false
        connecting.accessibilityLabel = String(localized: "Connecting…")
        view.addSubview(connecting)
        NSLayoutConstraint.activate([
            connecting.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            connecting.centerYAnchor.constraint(equalTo: view.centerYAnchor),
        ])
        portalBack.setTitle(String(localized: "Return to tlbx Hosts"), for: .normal)
        portalBack.setImage(UIImage(systemName: "chevron.backward"), for: .normal)
        portalBack.addAction(UIAction { [weak self] _ in self?.refresh() }, for: .touchUpInside)
        portalBack.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(portalBack)
        portalBack.isHidden = true
        for keys in [commandKeys, arrowKeys] {
            keys.isHidden = true
            keys.backgroundColor = Self.launchColor
            keys.distribution = .fillEqually
            view.addSubview(keys)
        }
        for (keys, label, key) in [
            (commandKeys, "Esc", "esc"), (commandKeys, "Tab", "tab"), (commandKeys, "⌃C", "ctrlc"),
            (arrowKeys, "←", "left"), (arrowKeys, "↑", "up"),
            (arrowKeys, "↓", "down"), (arrowKeys, "→", "right"),
        ] {
            let button = UIButton(type: .system)
            button.setTitle(label, for: .normal)
            button.titleLabel?.font = .monospacedSystemFont(ofSize: 15, weight: .medium)
            button.addAction(
                UIAction { [weak self] _ in self?.browser?.sendKey(key) }, for: .touchUpInside)
            keys.addArrangedSubview(button)
        }
        let guide = view.safeAreaLayoutGuide
        NSLayoutConstraint.activate([
            portalBack.leadingAnchor.constraint(equalTo: guide.leadingAnchor, constant: 12),
            portalBack.topAnchor.constraint(equalTo: guide.topAnchor),
            portalBack.heightAnchor.constraint(equalToConstant: 44),
        ])
        start()
    }

    private func start(reset: Bool = false) {
        timeout?.cancel()
        browser?.stop()
        browser = nil
        model.ready = false
        model.unavailable = false
        managing = false
        if reset {
            showHome(true)
            model.connections = []
            WKWebsiteDataStore.default().removeData(
                ofTypes: WKWebsiteDataStore.allWebsiteDataTypes(), modifiedSince: .distantPast
            ) { [weak self] in self?.start() }
            return
        }
        let browser = LinkBrowser(session: session, owner: self)
        self.browser = browser
        let web = browser.web
        web.translatesAutoresizingMaskIntoConstraints = false
        view.insertSubview(web, at: 0)
        let guide = view.safeAreaLayoutGuide
        // UIKit owns the safe area. Floating iPad keyboards must not shrink the entire workspace.
        let keyboard = view.keyboardLayoutGuide
        keyboard.followsUndockedKeyboard = false
        portalTop = web.topAnchor.constraint(equalTo: guide.topAnchor)
        webBottom = web.bottomAnchor.constraint(equalTo: keyboard.topAnchor)
        NSLayoutConstraint.activate([
            portalTop!,
            web.leadingAnchor.constraint(equalTo: guide.leadingAnchor),
            web.trailingAnchor.constraint(equalTo: guide.trailingAnchor),
            webBottom!,
        ])
        let target = session.target
        open(target)
        let restoring = !target.path.isEmpty && target.path != "/"
        showHome(!restoring)
        if restoring { connecting.startAnimating() }
        timeout = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 15_000_000_000)
            guard !Task.isCancelled, let self, !model.ready else { return }
            model.unavailable = true
            if !managing { showHome(true) }
        }
    }

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        let safe = view.safeAreaLayoutGuide.layoutFrame
        let keyboardTop = view.keyboardLayoutGuide.layoutFrame.minY
        let overlap = safe.maxY - keyboardTop
        let visible = terminalFocused && !homeVisible && overlap > 60
        commandKeys.isHidden = !visible
        arrowKeys.isHidden = !visible
        let keyHeight: CGFloat = visible ? 44 : 0
        var bottom = keyboardTop
        if let division = viewport.division, division.active, !division.vertical,
            keyboardTop > division.frame.minY, keyboardTop - keyHeight < division.frame.maxY
        {
            // The keyboard may cover the lower pane and leave only part of the row visible.
            bottom = division.frame.minY
        }
        let webEnd = bottom - keyHeight
        if visible {
            layoutKeys(in: CGRect(x: safe.minX, y: webEnd, width: safe.width, height: keyHeight))
        }
        let offset = webEnd - keyboardTop
        if let webBottom, webBottom.constant != offset {
            // Publish geometry after Auto Layout applies the new keyboard and key-row inset.
            webBottom.constant = offset
            return
        }
        guard let browser else { return }
        browser.setWorkspaceLayout(
            promptOnly: overlap > 100 && view.bounds.width > view.bounds.height
                && (viewport.division == nil || browser.web.bounds.height < 280),
            nativeKeys: visible,
            division: viewport.division)
    }

    private func layoutKeys(in row: CGRect) {
        let rtl = view.effectiveUserInterfaceLayoutDirection == .rightToLeft
        let left = rtl ? arrowKeys : commandKeys
        let right = rtl ? commandKeys : arrowKeys
        let leftCount = CGFloat(left.arrangedSubviews.count)
        let rightCount = CGFloat(right.arrangedSubviews.count)
        var usable = row
        if let division = viewport.division, division.active, division.vertical,
            division.frame.intersects(row)
        {
            let band = division.frame.intersection(row)
            let before = row.divided(atDistance: band.minX - row.minX, from: .minXEdge).slice
            let after = row.divided(atDistance: row.maxX - band.maxX, from: .maxXEdge).slice
            if before.width >= 44 * leftCount, after.width >= 44 * rightCount {
                left.frame = before
                right.frame = after
                return
            }
            // In Split View only the edge of the division may enter this window.
            usable = before.width >= after.width ? before : after
        }
        let cut = usable.width * leftCount / (leftCount + rightCount)
        (left.frame, right.frame) = usable.divided(atDistance: cut, from: .minXEdge)
    }

    func open(_ url: URL) {
        guard session.origin.allows(url, workspace: false) else { return }
        browser?.web.load(URLRequest(url: url))
    }

    func settings() {
        guard presentedViewController == nil, browser != nil else { return }
        let form = LinkSettings(
            server: session.origin.url.absoluteString,
            connect: { [weak self] origin, overview, reset in
                guard let self else { return }
                self.dismiss(animated: true)
                if origin != self.session.origin { self.model.connections = [] }
                self.session.select(origin, overview: true)
                self.start(reset: reset)
                if !overview { self.manage() }
            },
            revoke: browser?.canRevoke == true
                ? { [weak self] in await self?.browser?.revokeAI() ?? false } : nil)
        let sheet = UIHostingController(rootView: form)
        sheet.overrideUserInterfaceStyle = .dark
        present(sheet, animated: true)
    }

    func resume() {
        browser?.web.evaluateJavaScript(
            "window.dispatchEvent(new Event('online'));window.dispatchEvent(new Event('focus'));")
    }

    func loaded() {
        if !session.origin.isAppBound { manage() }
    }

    func refresh() {
        session.select(session.origin, overview: true)
        start()
    }

    private func showHome(_ show: Bool) {
        connecting.stopAnimating()
        if show && home == nil {
            // Direct workspace launches don't need to build the computer list.
            let home = UIHostingController(rootView: ComputerHome(model: model))
            self.home = home
            addChild(home)
            home.view.translatesAutoresizingMaskIntoConstraints = false
            view.insertSubview(home.view, belowSubview: portalBack)
            NSLayoutConstraint.activate([
                home.view.leadingAnchor.constraint(equalTo: view.leadingAnchor),
                home.view.trailingAnchor.constraint(equalTo: view.trailingAnchor),
                home.view.topAnchor.constraint(equalTo: view.topAnchor),
                home.view.bottomAnchor.constraint(equalTo: view.bottomAnchor),
            ])
            home.didMove(toParent: self)
        }
        home?.view.isHidden = !show
        portalBack.isHidden = show || !managing
        portalTop?.constant = portalBack.isHidden ? 0 : 44
        browser?.web.accessibilityElementsHidden = show
        if show {
            terminalFocus(false)
            applyChrome(top: Self.launchColor, bottom: Self.launchColor)
        }
    }

    func manage() {
        managing = true
        showHome(false)
    }

    func openPairingURL(_ urlString: String) {
        guard let url = URL(string: urlString), session.origin.allows(url, workspace: false) else {
            return
        }
        managing = true
        showHome(false)
        browser?.web.load(URLRequest(url: url))
    }

    func overview(_ groups: [Connection], workspace: Bool) {
        model.connections = groups
        model.ready = true
        model.unavailable = false
        if workspace { managing = false }
        showHome(!workspace && !managing)
    }

    func select(_ computer: Computer) {
        browser?.portalAction("connect-box", scope: computer.scope, node: computer.node)
    }

    func remove(_ scope: String) {
        browser?.portalAction("remove-scope", scope: scope)
    }

    func join(_ token: String, scope: String) async -> Bool {
        guard let browser, model.ready, session.origin.isAppBound else { return false }
        return await browser.join(token, scope: scope)
    }

    func terminalFocus(_ focused: Bool) {
        terminalFocused = focused
        view.setNeedsLayout()
    }

    func theme(_ background: UIColor) {
        guard !homeVisible, background.cgColor.alpha == 1 else { return }
        applyChrome(top: background, bottom: background)
    }

    func applyChrome(top: UIColor, bottom: UIColor) {
        view.backgroundColor = top
        bottomFill.backgroundColor = bottom
        var r: CGFloat = 0
        var g: CGFloat = 0
        var b: CGFloat = 0
        top.getRed(&r, green: &g, blue: &b, alpha: nil)
        func linear(_ x: CGFloat) -> CGFloat {
            x <= 0.04045 ? x / 12.92 : pow((x + 0.055) / 1.055, 2.4)
        }
        let luminance = 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b)
        statusStyle = luminance > 0.179 ? .darkContent : .lightContent
        setNeedsStatusBarAppearanceUpdate()
    }

    func failed(_ reason: String) {
        model.unavailable = true
        model.ready = false
        showHome(true)
    }
}
