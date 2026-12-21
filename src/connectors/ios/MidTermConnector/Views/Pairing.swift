import AVFoundation
import SwiftUI
import VisionKit

struct Pairing: View {
    @ObservedObject var model: ComputerModel
    @Environment(\.dismiss) private var dismiss
    @State private var key = ""
    @State private var scanning = false
    @State private var cameraError = false
    @State private var busy = false
    @State private var failed = false

    var body: some View {
        NavigationStack {
            Form {
                Section("How to connect") {
                    Text(
                        "On a signed-in device, open lnk.tlbx.ai and choose “+ Add Device”. Scan the QR code or paste the pairing token. You can also use your Recovery Kit."
                    )
                    Link("Set up tlbx", destination: TlbxApp.supportURL)
                }
                Section {
                    Button {
                        Task {
                            if DataScannerViewController.isSupported,
                                await AVCaptureDevice.requestAccess(for: .video),
                                DataScannerViewController.isAvailable
                            {
                                scanning = true
                            } else {
                                cameraError = true
                            }
                        }
                    } label: {
                        Label("Scan QR code", systemImage: "qrcode.viewfinder")
                    }
                    if cameraError {
                        Text(
                            "Camera unavailable. Allow camera access in Settings or paste an invitation."
                        )
                        Link(
                            "Open Settings",
                            destination: URL(string: UIApplication.openSettingsURLString)!)
                    }
                    SecureField("Pairing token or Recovery Kit", text: $key)
                        .autocorrectionDisabled().textInputAutocapitalization(.never)
                        .onChange(of: key) { _ in failed = false }
                    if failed {
                        Text("Couldn’t connect. Get a new pairing token on lnk.tlbx.ai or check your Recovery Kit.")
                            .foregroundStyle(.orange)
                    }
                }
                Section {
                    Button {
                        let token = key.trimmingCharacters(in: .whitespacesAndNewlines)
                        guard let scope = valid(token), let controller = model.controller else {
                            failed = true
                            return
                        }
                        if scope == "__link_url__" {
                            controller.openPairingURL(token)
                            dismiss()
                            return
                        }
                        busy = true
                        Task {
                            if await controller.join(token, scope: scope) {
                                dismiss()
                            } else {
                                failed = true
                            }
                            busy = false
                        }
                    } label: {
                        if busy { ProgressView("Connecting…") } else { Text("Connect") }
                    }
                    .disabled(key.isEmpty || !model.ready || busy)
                    if !model.ready {
                        Text("Link is unavailable. Check your connection and try again.")
                        Button("Retry") { model.controller?.refresh() }
                    }
                }
            }
            .disabled(busy)
            .interactiveDismissDisabled(busy)
            .navigationTitle("Connect a computer")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { dismiss() }.disabled(busy)
                }
            }
            .fullScreenCover(isPresented: $scanning) {
                NavigationStack {
                    Scanner { value in
                        scanning = false
                        if let value {
                            let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
                            if valid(trimmed) == "__link_url__", let controller = model.controller {
                                controller.openPairingURL(trimmed)
                                dismiss()
                            } else {
                                key = trimmed
                                failed = valid(trimmed) == nil
                            }
                        } else {
                            cameraError = true
                        }
                    }
                    .navigationTitle("Scan pairing QR code")
                    .navigationBarTitleDisplayMode(.inline)
                    .toolbar {
                        ToolbarItem(placement: .cancellationAction) {
                            Button("Cancel") { scanning = false }
                        }
                    }
                }
            }
        }
    }

    // Accept compact Link v3 pairing/courier QR URLs (/c/... or /p/...), Recovery Kits (tlbx-s3-...),
    // and legacy browser invitations (tlbx-i3-...) for the configured origin.
    private func valid(_ token: String) -> String? {
        func object(_ value: String) -> [String: Any]? {
            var b64 = value.replacingOccurrences(of: "-", with: "+").replacingOccurrences(
                of: "_", with: "/")
            b64 += String(repeating: "=", count: (4 - b64.count % 4) % 4)
            guard let data = Data(base64Encoded: b64) else { return nil }
            return try? JSONSerialization.jsonObject(with: data) as? [String: Any]
        }
        guard token.count < 16384 else { return nil }
        if token.lowercased().hasPrefix("https://"),
            let url = URL(string: token),
            let origin = model.controller?.origin,
            origin.allows(url, workspace: false),
            url.path.hasPrefix("/c/") || url.path.hasPrefix("/p/")
        {
            return "__link_url__"
        }
        if token.hasPrefix("tlbx-s3-"),
            let payload = object(String(token.dropFirst(8))), payload["v"] as? Int == 3,
            let origin = payload["origin"] as? String,
            origin == model.controller?.origin.url.absoluteString
        {
            return payload["scopeId"] as? String
        }
        guard token.hasPrefix("tlbx-i3-"),
            let payload = object(String(token.dropFirst(8))), payload["v"] as? Int == 3,
            let origin = payload["origin"] as? String,
            origin == model.controller?.origin.url.absoluteString,
            let raw = payload["grant"] as? String, let grant = object(raw),
            grant["kind"] as? String == "browser", let expires = grant["expiresAt"] as? Double
        else { return nil }
        return expires > Date().timeIntervalSince1970 ? payload["scopeId"] as? String : nil
    }
}

private struct Scanner: UIViewControllerRepresentable {
    let result: (String?) -> Void
    func makeCoordinator() -> Coordinator { Coordinator(result: result) }
    func makeUIViewController(context: Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(
            recognizedDataTypes: [.barcode(symbologies: [.qr])],
            qualityLevel: .accurate, recognizesMultipleItems: false, isHighlightingEnabled: true)
        scanner.delegate = context.coordinator
        return scanner
    }
    func updateUIViewController(_ scanner: DataScannerViewController, context: Context) {
        guard !scanner.isScanning else { return }
        do { try scanner.startScanning() } catch { DispatchQueue.main.async { result(nil) } }
    }
    static func dismantleUIViewController(
        _ scanner: DataScannerViewController, coordinator: Coordinator
    ) {
        scanner.stopScanning()
    }
    final class Coordinator: NSObject, DataScannerViewControllerDelegate {
        var result: ((String?) -> Void)?
        init(result: @escaping (String?) -> Void) { self.result = result }
        func dataScanner(
            _ scanner: DataScannerViewController, didAdd items: [RecognizedItem],
            allItems: [RecognizedItem]
        ) {
            for case .barcode(let barcode) in items {
                guard let text = barcode.payloadStringValue else { continue }
                result?(text)
                result = nil
                scanner.stopScanning()
                return
            }
        }
        func dataScanner(
            _ scanner: DataScannerViewController,
            becameUnavailableWithError error: DataScannerViewController.ScanningUnavailable
        ) {
            result?(nil)
            result = nil
        }
    }
}
