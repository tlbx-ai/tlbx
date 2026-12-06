import Cocoa

final class TlbxAppDelegate: NSObject, NSApplicationDelegate {
    private var statusItem: NSStatusItem!
    private var activeUrl: String = "https://localhost:2000"

    func applicationDidFinishLaunching(_ notification: Notification) {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = statusItem.button {
            if let icon = NSImage(systemSymbolName: "terminal.fill", accessibilityDescription: "tlbx") {
                icon.isTemplate = true
                button.image = icon
            } else {
                button.title = "tlbx"
            }
            button.toolTip = "tlbx — browser control station"
        }

        rebuildMenu()

        DispatchQueue.global(qos: .userInitiated).async {
            self.bootstrapOrOpen()
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        openTlbx(nil)
        return true
    }

    private func rebuildMenu() {
        let menu = NSMenu()
        let openItem = NSMenuItem(title: "Open tlbx", action: #selector(openTlbx(_:)), keyEquivalent: "o")
        openItem.target = self
        menu.addItem(openItem)

        menu.addItem(NSMenuItem.separator())

        let copyItem = NSMenuItem(title: "Copy URL", action: #selector(copyUrl(_:)), keyEquivalent: "c")
        copyItem.target = self
        menu.addItem(copyItem)

        let restartItem = NSMenuItem(title: "Restart tlbx", action: #selector(restartTlbx(_:)), keyEquivalent: "r")
        restartItem.target = self
        menu.addItem(restartItem)

        menu.addItem(NSMenuItem.separator())

        let quitItem = NSMenuItem(title: "Hide Menu Bar Icon", action: #selector(quitMenuBar(_:)), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)

        statusItem.menu = menu
    }

    private func findInstalledTlbx() -> String? {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let candidates = [
            "\(home)/Library/Application Support/tlbx/tlbx",
            "/usr/local/lib/tlbx/tlbx",
            "/usr/local/bin/tlbx"
        ]
        for path in candidates where FileManager.default.isExecutableFile(atPath: path) {
            return path
        }
        return nil
    }

    private func bootstrapOrOpen() {
        if let installed = findInstalledTlbx() {
            runProcess(installed, arguments: ["open"])
            return
        }

        if let resourcePath = Bundle.main.resourcePath {
            let payloadDir = (resourcePath as NSString).appendingPathComponent("payload")
            let bundledTlbx = (payloadDir as NSString).appendingPathComponent("tlbx")
            if FileManager.default.isExecutableFile(atPath: bundledTlbx) {
                runProcess(bundledTlbx, arguments: ["setup", "--user", "--from-dir", payloadDir])
                return
            }
        }

        if let url = URL(string: activeUrl) {
            DispatchQueue.main.async {
                NSWorkspace.shared.open(url)
            }
        }
    }

    @objc private func openTlbx(_ sender: Any?) {
        DispatchQueue.global(qos: .userInitiated).async {
            if let installed = self.findInstalledTlbx() {
                self.runProcess(installed, arguments: ["open"])
            } else {
                self.bootstrapOrOpen()
            }
        }
    }

    @objc private func copyUrl(_ sender: Any?) {
        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.setString(activeUrl, forType: .string)
    }

    @objc private func restartTlbx(_ sender: Any?) {
        DispatchQueue.global(qos: .userInitiated).async {
            let home = FileManager.default.homeDirectoryForCurrentUser.path
            let plist = "\(home)/Library/LaunchAgents/ai.tlbx.agent.plist"
            if FileManager.default.fileExists(atPath: plist) {
                self.runProcess("/bin/launchctl", arguments: ["unload", plist])
                Thread.sleep(forTimeInterval: 0.5)
                self.runProcess("/bin/launchctl", arguments: ["load", "-w", plist])
            } else if let installed = self.findInstalledTlbx() {
                self.runProcess(installed, arguments: ["open"])
            }
        }
    }

    @objc private func quitMenuBar(_ sender: Any?) {
        NSApplication.shared.terminate(nil)
    }

    @discardableResult
    private func runProcess(_ path: String, arguments: [String]) -> Int32 {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: path)
        proc.arguments = arguments
        do {
            try proc.run()
            proc.waitUntilExit()
            return proc.terminationStatus
        } catch {
            return -1
        }
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.accessory)
let delegate = TlbxAppDelegate()
app.delegate = delegate
app.run()
