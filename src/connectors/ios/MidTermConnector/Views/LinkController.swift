import SwiftUI
import WebKit

final class LinkController: UIViewController {
    private let session = LinkSession()
    private var browser: LinkBrowser?
    private let activity = UIActivityIndicatorView(style: .large)
    private let message = UILabel()
    private let errorPanel = UIStackView()
    private var color = UIColor(red: 11 / 255, green: 13 / 255, blue: 18 / 255, alpha: 1) {
        didSet {
            view.backgroundColor = color
            setNeedsStatusBarAppearanceUpdate()
        }
    }

    override var preferredStatusBarStyle: UIStatusBarStyle {
        var brightness: CGFloat = 0
        color.getHue(nil, saturation: nil, brightness: &brightness, alpha: nil)
        return brightness > 0.7 ? .darkContent : .lightContent
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        overrideUserInterfaceStyle = .dark
        view.backgroundColor = color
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
        NSLayoutConstraint.activate([
            web.topAnchor.constraint(equalTo: guide.topAnchor),
            web.leadingAnchor.constraint(equalTo: guide.leadingAnchor),
            web.trailingAnchor.constraint(equalTo: guide.trailingAnchor),
            web.bottomAnchor.constraint(equalTo: guide.bottomAnchor),
        ])
        open(session.target)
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
        if errorPanel.isHidden && background.cgColor.alpha == 1 { color = background }
    }

    func failed(_ reason: String) {
        activity.stopAnimating()
        browser?.web.isHidden = true
        message.text = reason
        errorPanel.isHidden = false
        color = UIColor(white: 0.06, alpha: 1)
    }
}
