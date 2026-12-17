// The Xcode stream reads developer screenshots. macOS classifies the optional
// muxed USB display as a camera. Only the explicit setup command requests access.
import AppKit
import AVFoundation
import CoreMediaIO
import Foundation
import IOKit
import VideoToolbox

func fail(_ message: String, _ code: Int32 = 1) -> Never {
    if !started, linked {
        startResponse(UInt8(clamping: code))
        try? FileHandle.standardOutput.write(contentsOf: Data((message + "\n").utf8))
    } else {
        FileHandle.standardError.write(Data((message + "\n").utf8))
    }
    exit(code)
}

// LaunchServices gives the background-only helper its own permission identity
// instead of asking for Camera on behalf of tlbx-server or the terminal host.
// Both ends of the private, one-use socket must be this very executable.
func privateSocket(_ path: String, listenForChild: Bool) -> Int32 {
    let fd = socket(AF_UNIX, SOCK_STREAM, 0)
    var address = sockaddr_un()
    let bytes = Array(path.utf8) + [0]
    guard fd >= 0, bytes.count <= MemoryLayout.size(ofValue: address.sun_path) else { fail("Invalid video pipe.") }
    address.sun_family = sa_family_t(AF_UNIX)
    address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
    withUnsafeMutableBytes(of: &address.sun_path) { $0.copyBytes(from: bytes) }
    let status = withUnsafePointer(to: &address) { ptr in
        ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
            listenForChild ? bind(fd, sa, socklen_t(sa.pointee.sa_len)) : connect(fd, sa, socklen_t(sa.pointee.sa_len))
        }
    }
    guard status == 0 else { fail("Cannot open private video pipe.") }
    return fd
}

func verifyPeer(_ fd: Int32) {
    var uid: uid_t = 0, gid: gid_t = 0, pid: pid_t = -1
    var count = socklen_t(MemoryLayout<pid_t>.size)
    var path = [CChar](repeating: 0, count: 4096)
    guard getpeereid(fd, &uid, &gid) == 0, uid == geteuid(),
          getsockopt(fd, SOL_LOCAL, LOCAL_PEERPID, &pid, &count) == 0, pid > 0,
          proc_pidpath(pid, &path, UInt32(path.count)) > 0,
          String(cString: path) == Bundle.main.executableURL?.resolvingSymlinksInPath().path
    else { fail("Invalid video pipe peer.") }
}

let socketKey = "TLBX_IPHONE_SCREEN_SOCKET"

func launchBackgroundHelper() -> Never {
    var template = Array("/private/tmp/tlbx-iphone.XXXXXXXXXXXX".utf8CString)
    guard mkdtemp(&template) != nil else { fail("Cannot create private video directory.") }
    let directory = String(cString: template)
    let path = directory + "/stream"
    let listener = privateSocket(path, listenForChild: true)
    guard listen(listener, 1) == 0 else { fail("Cannot listen for video helper.") }
    let config = NSWorkspace.OpenConfiguration()
    config.activates = false
    config.hides = true
    config.createsNewApplicationInstance = true
    config.addsToRecentItems = false
    config.arguments = Array(CommandLine.arguments.dropFirst())
    config.environment = [socketKey: path]
    NSWorkspace.shared.openApplication(at: Bundle.main.bundleURL, configuration: config) { _, _ in }
    var event = pollfd(fd: listener, events: Int16(POLLIN), revents: 0)
    let fd = poll(&event, 1, 5000) > 0 ? accept(listener, nil, nil) : -1
    close(listener)
    unlink(path)
    rmdir(directory)
    guard fd >= 0 else { fail("Cannot start the iPhone video helper.") }
    verifyPeer(fd)
    var ack: UInt8 = 1
    guard write(fd, &ack, 1) == 1 else { fail("Video helper disconnected.") }
    var eof: DispatchSourceRead?
    if CommandLine.arguments.count == 5 {
        let watch = DispatchSource.makeReadSource(fileDescriptor: STDIN_FILENO, queue: .global())
        watch.setEventHandler { shutdown(fd, SHUT_RDWR) }
        watch.resume()
        eof = watch
    }
    defer { eof?.cancel() }
    var status: UInt8 = 0
    guard read(fd, &status, 1) == 1 else { fail("Video helper unavailable.") }
    let output = status == 0 ? STDOUT_FILENO : STDERR_FILENO
    // FileHandle.read(upToCount:) can block until a 64 KiB chunk fills.
    // Forward each available fragment immediately, including tiny deltas.
    var buffer = [UInt8](repeating: 0, count: 65_536)
    return buffer.withUnsafeMutableBytes { (raw: UnsafeMutableRawBufferPointer) -> Never in
        let base = raw.baseAddress!
        while true {
            let count = read(fd, base, raw.count)
            if count < 0, errno == EINTR { continue }
            guard count > 0 else { exit(Int32(status)) }
            var offset = 0
            while offset < count {
                let sent = write(output, base + offset, count - offset)
                if sent < 0, errno == EINTR { continue }
                guard sent > 0 else { exit(0) }
                offset += sent
            }
        }
    }
}

var started = false
func startResponse(_ code: UInt8 = 0) {
    if !started {
        started = true
        do { try FileHandle.standardOutput.write(contentsOf: Data([code])) } catch { exit(0) }
    }
}

func attachToLauncher() {
    guard Bundle.main.bundleIdentifier == "ai.tlbx.iphone-video" else { fail("Missing video helper bundle.") }
    guard let path = ProcessInfo.processInfo.environment[socketKey] else { launchBackgroundHelper() }
    let fd = privateSocket(path, listenForChild: false)
    verifyPeer(fd)
    // Keep both processes alive until each has verified the other's PID.
    var ack: UInt8 = 0
    var event = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
    guard poll(&event, 1, 5000) > 0, read(fd, &ack, 1) == 1, ack == 1 else { exit(1) }
    guard dup2(fd, STDIN_FILENO) >= 0, dup2(fd, STDOUT_FILENO) >= 0 else { exit(1) }
    close(fd)
}

var linked = false
func showAuthorization(request: Bool) -> Never {
    if request, AVCaptureDevice.authorizationStatus(for: .video) == .notDetermined {
        let parent = DispatchSource.makeReadSource(fileDescriptor: STDIN_FILENO, queue: .main)
        parent.setEventHandler { exit(0) }
        parent.resume()
        defer { parent.cancel() }
        guard Bundle.main.object(forInfoDictionaryKey: "NSCameraUsageDescription") != nil else {
            fail("Missing video access usage description.", 77)
        }
        AVCaptureDevice.requestAccess(for: .video) { _ in
            DispatchQueue.main.async { showAuthorization(request: false) }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 120) { exit(1) }
        RunLoop.main.run()
    }
    startResponse()
    switch AVCaptureDevice.authorizationStatus(for: .video) {
    case .authorized: print("authorized")
    case .notDetermined: print("notDetermined")
    case .restricted: print("restricted")
    default: print("denied")
    }
    exit(0)
}

func normalize(_ udid: String) -> String {
    udid.replacingOccurrences(of: "-", with: "").uppercased()
}

// Recent macOS releases expose an opaque capture UUID, unrelated to the
// CoreDevice identifier. Never guess which of several USB screens is wanted.
func onlyUSBPhone(_ udid: String) -> Bool {
    var services: io_iterator_t = 0
    guard IOServiceGetMatchingServices(kIOMainPortDefault, IOServiceMatching("IOUSBHostDevice"), &services) == KERN_SUCCESS
    else { return false }
    defer { IOObjectRelease(services) }
    var matched = false
    while true {
        let device = IOIteratorNext(services)
        guard device != 0 else { return matched }
        defer { IOObjectRelease(device) }
        func property(_ key: String) -> Any? {
            IORegistryEntryCreateCFProperty(device, key as CFString, nil, 0)?.takeRetainedValue()
        }
        guard property("idVendor") as? Int == 0x05ac, let product = property("USB Product Name") as? String,
              ["iPhone", "iPad", "iPod"].contains(product) else { continue }
        guard !matched, product == "iPhone", let serial = property("USB Serial Number") as? String,
              normalize(serial) == normalize(udid) else { return false }
        matched = true
    }
}

func screen(_ udid: String, _ name: String) -> AVCaptureDevice {
    guard onlyUSBPhone(udid) else { fail("USB iPhone missing or ambiguous.") }
    var address = CMIOObjectPropertyAddress(
        mSelector: UInt32(kCMIOHardwarePropertyAllowScreenCaptureDevices),
        mScope: UInt32(kCMIOObjectPropertyScopeGlobal), mElement: UInt32(kCMIOObjectPropertyElementMain))
    var enabled: UInt32 = 1
    let system = CMIOObjectID(kCMIOObjectSystemObject)
    guard CMIOObjectSetPropertyData(system, &address, 0, nil, 4, &enabled) == noErr else {
        fail("Cannot enable wired screen discovery.")
    }
    let external: AVCaptureDevice.DeviceType
    if #available(macOS 14.0, *) { external = .external } else { external = .externalUnknown }
    let discovery = AVCaptureDevice.DiscoverySession(deviceTypes: [external], mediaType: .muxed, position: .unspecified)
    let deadline = Date().addingTimeInterval(2)
    repeat {
        let devices = discovery.devices.filter { $0.modelID == "iOS Device" && $0.isConnected }
        if devices.count == 1, let device = devices.first, !device.isSuspended,
           device.localizedName == name, onlyUSBPhone(udid) {
            return device
        }
        RunLoop.main.run(until: Date().addingTimeInterval(0.025))
    } while Date() < deadline
    fail("Matching iPhone screen unavailable.")
}

struct Geometry {
    let sourceWidth: Int
    let sourceHeight: Int
    let width: Int
    let height: Int

    init(_ image: CVPixelBuffer) {
        sourceWidth = CVPixelBufferGetWidth(image)
        sourceHeight = CVPixelBufferGetHeight(image)
        guard (2...16384).contains(sourceWidth), (2...16384).contains(sourceHeight) else {
            fail("Invalid USB display size.")
        }
        let scale = min(1.0, 1168.0 / Double(max(sourceWidth, sourceHeight)))
        width = max(2, Int((Double(sourceWidth) * scale / 2).rounded()) * 2)
        height = max(2, Int((Double(sourceHeight) * scale / 2).rounded()) * 2)
    }
}

// One complete access unit per record. The 16-byte network-order header is
// payload size, touch width/height, encoded width/height, kind and AVC profile,
// compatibility and level. Keyframes carry in-band Annex B SPS/PPS.
func sendSample(_ sample: CMSampleBuffer, _ geometry: Geometry, _ h264: Bool) {
    guard let block = sample.dataBuffer, let format = sample.formatDescription else { fail("Empty encoded sample.") }
    let count = CMBlockBufferGetDataLength(block)
    guard (1...4_194_304).contains(count) else { fail("Invalid encoded sample size.") }
    var packet = Data(count: 16)
    var kind: UInt8 = 4
    if h264 {
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString: Any]]
        kind = (attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool == true) ? 2 : 1
        if kind == 1 {
            for index in 0...1 {
                var pointer: UnsafePointer<UInt8>?
                var size = 0
                var nalSize: Int32 = 0
                guard CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
                    format, parameterSetIndex: index, parameterSetPointerOut: &pointer, parameterSetSizeOut: &size,
                    parameterSetCountOut: nil, nalUnitHeaderLengthOut: &nalSize) == noErr,
                    nalSize == 4, let pointer, size > 1, index != 0 || size >= 4
                else { fail("Invalid H.264 parameter set.") }
                if index == 0 {
                    packet[13] = pointer[1]
                    packet[14] = pointer[2]
                    packet[15] = pointer[3]
                }
                packet.append(contentsOf: [0, 0, 0, 1])
                packet.append(pointer, count: size)
            }
        }
    }
    let offset = packet.count
    packet.count += count
    packet.withUnsafeMutableBytes { raw in
        let base = raw.baseAddress!
        guard CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: count, destination: base + offset) == noErr
        else { fail("Cannot copy encoded sample.") }
        if h264 {
            var pos = offset
            while pos < raw.count {
                guard raw.count - pos >= 4 else { fail("Truncated H.264 length.") }
                let length = Int(UInt32(bigEndian: raw.loadUnaligned(fromByteOffset: pos, as: UInt32.self)))
                guard length > 0, length <= raw.count - pos - 4 else { fail("Invalid H.264 length.") }
                raw.storeBytes(of: UInt32(1).bigEndian, toByteOffset: pos, as: UInt32.self)
                pos += 4 + length
            }
        }
        raw.storeBytes(of: UInt32(raw.count - 16).bigEndian, as: UInt32.self)
        raw.storeBytes(of: UInt16(geometry.sourceWidth).bigEndian, toByteOffset: 4, as: UInt16.self)
        raw.storeBytes(of: UInt16(geometry.sourceHeight).bigEndian, toByteOffset: 6, as: UInt16.self)
        raw.storeBytes(of: UInt16(geometry.width).bigEndian, toByteOffset: 8, as: UInt16.self)
        raw.storeBytes(of: UInt16(geometry.height).bigEndian, toByteOffset: 10, as: UInt16.self)
        raw[12] = kind
    }
    do { try FileHandle.standardOutput.write(contentsOf: packet) } catch { exit(0) }
}

final class Encoder {
    let size: Geometry
    let session: VTCompressionSession
    let transfer: VTPixelTransferSession
    let pool: CVPixelBufferPool
    let h264: Bool

    init(image: CVPixelBuffer, h264: Bool, fps: Int, bitRate: Int = 1_200_000) {
        size = Geometry(image)
        self.h264 = h264
        let attrs: [CFString: Any] = [kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
                                      kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any]]
        let options: CFDictionary? = h264 ? [kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true] as CFDictionary : nil
        var encoder: VTCompressionSession?
        let status = VTCompressionSessionCreate(
            allocator: nil, width: Int32(size.width), height: Int32(size.height),
            codecType: h264 ? kCMVideoCodecType_H264 : kCMVideoCodecType_JPEG,
            encoderSpecification: options, imageBufferAttributes: attrs as CFDictionary,
            compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &encoder)
        guard status == noErr, let encoder else { fail("Video encoder unavailable (\(status)).") }
        session = encoder
        var properties: [CFString: Any] = [kVTCompressionPropertyKey_RealTime: true,
                                            kVTCompressionPropertyKey_ExpectedFrameRate: fps]
        if h264 {
            properties[kVTCompressionPropertyKey_AllowFrameReordering] = false
            properties[kVTCompressionPropertyKey_AverageBitRate] = bitRate
            properties[kVTCompressionPropertyKey_MaxKeyFrameInterval] = 2 * fps
        } else {
            properties[kVTCompressionPropertyKey_Quality] = 0.58
        }
        let configured = VTSessionSetProperties(encoder, propertyDictionary: properties as CFDictionary)
        var converter: VTPixelTransferSession?
        guard configured == noErr, VTCompressionSessionPrepareToEncodeFrames(encoder) == noErr,
              let buffers = VTCompressionSessionGetPixelBufferPool(encoder),
              VTPixelTransferSessionCreate(allocator: nil, pixelTransferSessionOut: &converter) == noErr, let converter
        else { fail("Cannot configure video encoder (\(configured)).") }
        pool = buffers
        transfer = converter
    }

    deinit {
        VTCompressionSessionInvalidate(session)
        VTPixelTransferSessionInvalidate(transfer)
    }

    func encode(_ source: CVPixelBuffer, _ time: CMTime, _ ready: DispatchSemaphore) {
        var image: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(nil, pool, &image) == kCVReturnSuccess, let image,
              VTPixelTransferSessionTransferImage(transfer, from: source, to: image) == noErr
        else { fail("Cannot scale iPhone video.") }
        let status = VTCompressionSessionEncodeFrame(
            session, imageBuffer: image, presentationTimeStamp: time, duration: .invalid,
            frameProperties: nil, infoFlagsOut: nil
        ) { [size, h264] result, flags, sample in
            defer { ready.signal() }
            guard result == noErr else { fail("Video encoder failed (\(result)).") }
            if let sample, !flags.contains(.frameDropped) { sendSample(sample, size, h264) }
        }
        guard status == noErr else { fail("Cannot submit video frame (\(status)).") }
    }
}

final class ScreenOutput: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate {
    let h264: Bool
    let fps: Int
    let ready = DispatchSemaphore(value: 1)
    var encoder: Encoder?
    var nextFrame = 0.0

    init(h264: Bool, fps: Int) {
        self.h264 = h264
        self.fps = fps
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sample: CMSampleBuffer, from connection: AVCaptureConnection) {
        // Drop *before* encoding under backpressure. Dropping queued H.264
        // samples would break the decoder's reference chain until the next IDR.
        let now = ProcessInfo.processInfo.systemUptime
        guard now >= nextFrame, let image = sample.imageBuffer, ready.wait(timeout: .now()) == .success else { return }
        let interval = 1.0 / Double(fps)
        nextFrame = (now - nextFrame > interval ? now : nextFrame) + interval
        if encoder?.size.sourceWidth != CVPixelBufferGetWidth(image) || encoder?.size.sourceHeight != CVPixelBufferGetHeight(image) {
            encoder = Encoder(image: image, h264: h264, fps: fps)
        }
        encoder?.encode(image, CMTime(seconds: now, preferredTimescale: 90_000), ready)
    }
}

// CoreDevice accepts one outstanding request. Overlap it with PNG decoding
// and video encoding on the Mac. The semaphore hands off just one image and
// the next request only starts when the consumer takes it.
final class DeveloperScreens {
    private let queue = DispatchQueue(label: "tlbx.iphone.capture")
    private let ready = DispatchSemaphore(value: 0)
    private var frame: CGImage?
    private var arrived = 0.0

    private let fps: Int32

    init(_ fps: Int) {
        self.fps = Int32(fps)
        grab()
    }

    private func grab() {
        queue.async {
            autoreleasepool {
                self.frame = copyScreenImage(self.fps)
                self.arrived = ProcessInfo.processInfo.systemUptime
                self.ready.signal()
            }
        }
    }

    func next() -> CGImage? {
        while ready.wait(timeout: .now() + 5) == .success {
            let image = frame
            let age = ProcessInfo.processInfo.systemUptime - arrived
            grab()
            // Discard a stale preview after network backpressure.
            if age < 0.12 { return image }
        }
        return nil
    }
}

func developerScreen(_ id: String, _ fps: Int) -> Never {
    guard UUID(uuidString: id) != nil else { exit(64) }
    id.withCString { startScreenshots($0) }
    var encoder: Encoder?
    let screens = fps >= 8 ? DeveloperScreens(fps) : nil
    var storage: CVPixelBuffer?
    let ready = DispatchSemaphore(value: 0)
    while readLine() == "V" {
        autoreleasepool {
            let frame = if let screens { screens.next() } else { copyScreenImage(Int32(fps)) }
            guard let cg = frame else { exit(1) }
            let w = cg.width, h = cg.height
            guard (2...16384).contains(w), (2...16384).contains(h) else { exit(1) }
            if encoder?.size.sourceWidth != w || encoder?.size.sourceHeight != h {
                let attrs: [CFString: Any] = [kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any]]
                guard CVPixelBufferCreate(nil, w, h, kCVPixelFormatType_32BGRA, attrs as CFDictionary, &storage) == kCVReturnSuccess,
                      let image = storage else { exit(1) }
                encoder = Encoder(image: image, h264: true, fps: fps, bitRate: 720_000)
            }
            guard let image = storage, let encoder else { exit(1) }
            guard CVPixelBufferLockBaseAddress(image, []) == kCVReturnSuccess else { exit(1) }
            let flags = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.noneSkipFirst.rawValue
            guard let context = CGContext(data: CVPixelBufferGetBaseAddress(image), width: w, height: h,
                bitsPerComponent: 8, bytesPerRow: CVPixelBufferGetBytesPerRow(image), space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: flags)
            else { exit(1) }
            context.draw(cg, in: CGRect(x: 0, y: 0, width: w, height: h))
            CVPixelBufferUnlockBaseAddress(image, [])
            encoder.encode(image, CMTime(seconds: ProcessInfo.processInfo.systemUptime, preferredTimescale: 90_000), ready)
            guard ready.wait(timeout: .now() + 3) == .success else { exit(1) }
        }
    }
    exit(0)
}

if CommandLine.arguments.count == 4, CommandLine.arguments[1] == "--developer-stream",
   let fps = Int(CommandLine.arguments[3]), (1...12).contains(fps) {
    developerScreen(CommandLine.arguments[2], fps)
}

attachToLauncher()
linked = true
let args = CommandLine.arguments
if args.count == 2, args[1] == "--authorization" || args[1] == "--request-authorization" {
    showAuthorization(request: args[1] == "--request-authorization")
}
guard args.count == 5, let fps = Int(args[2]), (1...30).contains(fps),
      ["h264", "jpeg"].contains(args[3]), !args[4].isEmpty else {
    fail("Expected device ID, FPS, h264|jpeg, and iPhone name.", 64)
}
guard AVCaptureDevice.authorizationStatus(for: .video) == .authorized else {
    fail("USB video needs macOS camera permission.", 77)
}

let device = screen(args[1], args[4])
let session = AVCaptureSession()
let output = AVCaptureVideoDataOutput()
let sink = ScreenOutput(h264: args[3] == "h264", fps: fps)
guard let input = try? AVCaptureDeviceInput(device: device), session.canAddInput(input) else {
    fail("Cannot open USB screen.")
}
session.addInput(input)
guard session.canAddOutput(output) else { fail("Cannot add video output.") }
output.alwaysDiscardsLateVideoFrames = true
output.setSampleBufferDelegate(sink, queue: DispatchQueue(label: "tlbx.iphone.video"))
session.addOutput(output)

func stop() { CFRunLoopStop(CFRunLoopGetMain()) }
let center = NotificationCenter.default
let disconnect = center.addObserver(forName: AVCaptureDevice.wasDisconnectedNotification, object: device, queue: .main) { _ in stop() }
let failure = center.addObserver(forName: AVCaptureSession.runtimeErrorNotification, object: session, queue: .main) { _ in stop() }
let eof = DispatchSource.makeReadSource(fileDescriptor: STDIN_FILENO, queue: .main)
eof.setEventHandler(handler: stop)
eof.resume()
signal(SIGTERM, SIG_IGN)
let terminate = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
terminate.setEventHandler(handler: stop)
terminate.resume()

startResponse()
session.startRunning()
if session.isRunning { CFRunLoopRun() }
session.stopRunning()
