import SwiftUI
import WebKit

final class LinkController: UIViewController {
    private let session = LinkSession()
    private var browser: LinkBrowser?
    private let activity = UIActivityIndicatorView(style: .large)
    private let message = UILabel()
    private let errorPanel = UIStackView()
    private static let launchColor = UIColor(red: 11 / 255, green: 13 / 255, blue: 18 / 255, alpha: 1)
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
        let title = UILabel()
        title.text = "Could not reach Link server"
        title.font = .preferredFont(forTextStyle: .headline)
        for label in [title, message] {
            label.numberOfLines = 0
            label.textAlignment = .center
            label.adjustsFontForContentSizeCategory = true
        }
        message.textColor = .secondaryLabel
        message.font = .preferredFont(forTextStyle: .body)
        errorPanel.axis = .vertical
        errorPanel.spacing = 12
        errorPanel.addArrangedSubview(title)
        errorPanel.addArrangedSubview(message)
        errorPanel.addArrangedSubview(
            UIButton(
                configuration: .filled(),
                primaryAction: UIAction(title: "Retry") { [weak self] _ in self?.start() }))
        errorPanel.addArrangedSubview(
            UIButton(
                configuration: .tinted(),
                primaryAction: UIAction(title: "Link Settings") { [weak self] _ in self?.settings() }))
        for item in [activity, errorPanel] {
            view.addSubview(item)
            item.translatesAutoresizingMaskIntoConstraints = false
            item.centerXAnchor.constraint(equalTo: view.centerXAnchor).isActive = true
            item.centerYAnchor.constraint(equalTo: view.centerYAnchor).isActive = true
        }
        errorPanel.widthAnchor.constraint(lessThanOrEqualToConstant: 360).isActive = true
        errorPanel.widthAnchor.constraint(lessThanOrEqualTo: view.safeAreaLayoutGuide.widthAnchor, constant: -48)
            .isActive = true
        start()
    }

    private func start(reset: Bool = false) {
        browser?.stop()
        browser = nil
        errorPanel.isHidden = true
        activity.startAnimating()
        if reset {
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
        NSLayoutConstraint.activate([
            web.topAnchor.constraint(equalTo: guide.topAnchor),
            web.leadingAnchor.constraint(equalTo: guide.leadingAnchor),
            web.trailingAnchor.constraint(equalTo: guide.trailingAnchor),
            web.bottomAnchor.constraint(equalTo: keyboard.topAnchor),
        ])
        open(session.target)
    }

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        let safe = view.safeAreaLayoutGuide.layoutFrame
        let overlap = safe.maxY - view.keyboardLayoutGuide.layoutFrame.minY
        browser?.setPromptOnly(view.bounds.width > view.bounds.height && overlap > 100)
    }

    func open(_ url: URL) {
        guard session.origin.allows(url, workspace: false) else { return }
        browser?.web.load(URLRequest(url: url))
    }

    func settings() {
        guard presentedViewController == nil, browser != nil else { return }
        let form = LinkSettings(server: session.origin.url.absoluteString) { [weak self] origin, overview, reset in
            guard let self else { return }
            self.dismiss(animated: true)
            self.session.select(origin, overview: overview)
            self.start(reset: reset)
        }
        let sheet = UIHostingController(rootView: form)
        sheet.overrideUserInterfaceStyle = .dark
        present(sheet, animated: true)
    }

    func resume() {
        browser?.web.evaluateJavaScript(
            "window.dispatchEvent(new Event('online'));window.dispatchEvent(new Event('focus'));")
    }

    func loaded() {
        activity.stopAnimating()
        errorPanel.isHidden = true
        browser?.web.isHidden = false
    }

    func theme(_ background: UIColor) {
        guard errorPanel.isHidden, background.cgColor.alpha == 1 else { return }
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
        activity.stopAnimating()
        browser?.web.isHidden = true
        message.text = reason
        errorPanel.isHidden = false
        applyChrome(top: Self.launchColor, bottom: Self.launchColor)
    }
}
