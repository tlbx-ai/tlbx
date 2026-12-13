import SwiftUI
import WebKit

final class LinkController: UIViewController {
    private let session = LinkSession()
    private var browser: LinkBrowser?
    private let model = ComputerModel()
    private lazy var home = UIHostingController(rootView: ComputerHome(model: model))
    private let portalBack = UIButton(type: .system)
    private var portalTop: NSLayoutConstraint?
    private var managing = false
    private var timeout: Task<Void, Never>?
    private let keys = UIStackView()
    private var webBottom: NSLayoutConstraint?
    private var terminalFocused = false
    var origin: LinkOrigin { session.origin }
    private static let launchColor = UIColor(
        red: 11 / 255, green: 13 / 255, blue: 18 / 255, alpha: 1)
    private let bottomFill = UIView()
    private var statusStyle: UIStatusBarStyle = .lightContent
    override var preferredStatusBarStyle: UIStatusBarStyle { statusStyle }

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
        addChild(home)
        home.view.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(home.view)
        NSLayoutConstraint.activate([
            home.view.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            home.view.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            home.view.topAnchor.constraint(equalTo: view.topAnchor),
            home.view.bottomAnchor.constraint(equalTo: view.bottomAnchor),
        ])
        home.didMove(toParent: self)
        portalBack.setTitle(String(localized: "Return to computers"), for: .normal)
        portalBack.setImage(UIImage(systemName: "chevron.backward"), for: .normal)
        portalBack.addAction(UIAction { [weak self] _ in self?.refresh() }, for: .touchUpInside)
        portalBack.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(portalBack)
        portalBack.isHidden = true
        keys.isHidden = true
        keys.backgroundColor = Self.launchColor
        keys.distribution = .fillEqually
        keys.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(keys)
        for (label, key) in [
            ("Esc", "esc"), ("Tab", "tab"), ("⌃C", "ctrlc"),
            ("←", "left"), ("↑", "up"), ("↓", "down"), ("→", "right"),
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
            keys.leadingAnchor.constraint(equalTo: guide.leadingAnchor),
            keys.trailingAnchor.constraint(equalTo: guide.trailingAnchor),
            keys.heightAnchor.constraint(equalToConstant: 44),
            keys.bottomAnchor.constraint(equalTo: view.keyboardLayoutGuide.topAnchor),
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
        showHome(true)
        if reset {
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
        open(session.target)
        timeout = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 15_000_000_000)
            guard !Task.isCancelled, let self, !model.ready else { return }
            model.unavailable = true
        }
    }

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        let safe = view.safeAreaLayoutGuide.layoutFrame
        let overlap = safe.maxY - view.keyboardLayoutGuide.layoutFrame.minY
        let visible = terminalFocused && home.view.isHidden && overlap > 60
        keys.isHidden = !visible
        webBottom?.constant = visible ? -44 : 0
        browser?.setPromptOnly(view.bounds.width > view.bounds.height && overlap > 100)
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
        home.view.isHidden = !show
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
        guard home.view.isHidden, background.cgColor.alpha == 1 else { return }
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
