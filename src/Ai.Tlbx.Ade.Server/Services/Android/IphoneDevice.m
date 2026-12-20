// Narrow CoreDevice bridge for a paired developer iPhone. The server resolves
// the exact CoreDevice UUID and owns both pipes. No listener or agent on iOS.
// Protocol reference: https://github.com/ipbtools/ipb/blob/main/docs/protocol.md
#import <Foundation/Foundation.h>
#import <ImageIO/ImageIO.h>
#import <dlfcn.h>
#import <fcntl.h>
#import <poll.h>
#import <sys/event.h>
#import <sys/file.h>
#import <xpc/xpc.h>

#ifndef TLBX_SCREEN_SOURCE
static const char *digitizer = "com.apple.coredevice.feature.remote.hid.digitizer";
static const char *buttons = "com.apple.coredevice.feature.remote.hid.button";
static const char *universal = "com.apple.coredevice.feature.remote.universalhidservice";
static const char *display = "com.apple.coredevice.feature.getdisplayinfo";
#endif
static const char *screenshot = "com.apple.coredevice.feature.capturescreenshot";

// Xcode ships these interfaces with its developer tools. Resolve at runtime
// so missing or changing interfaces only disable this provider.
typedef void *Remote;
static Remote (*makeRemote)(int, dispatch_queue_t, uint64_t, uint64_t);
static void (*activate)(Remote), (*setHandler)(Remote, xpc_handler_t), (*sendEvent)(Remote, xpc_object_t);
static xpc_object_t (*request)(Remote, xpc_object_t) __attribute__((ns_returns_retained));
static xpc_connection_t local;
static xpc_object_t version;
static const char *device;

static void require(bool ok) {
    if (!ok) exit(1);
}

static bool dictionary(xpc_object_t obj) {
    return obj && xpc_get_type(obj) == XPC_TYPE_DICTIONARY;
}

static void setup(void) {
    NSBundle *bundle = [NSBundle bundleWithPath:@"/Library/Developer/PrivateFrameworks/CoreDevice.framework"];
    require(bundle.executablePath != nil);
    void *cd = dlopen(bundle.executablePath.fileSystemRepresentation, RTLD_NOW | RTLD_LOCAL);
    require(cd);
    void (*add)(NSBundle *) = dlsym(cd, "_coredevice_xpc_add_bundle");
    void (*init)(void) = dlsym(cd, "_coredevice_xpc_init_services");
    makeRemote = dlsym(cd, "xpc_remote_connection_create_with_connected_fd");
    activate = dlsym(cd, "xpc_remote_connection_activate");
    setHandler = dlsym(cd, "xpc_remote_connection_set_event_handler");
    request = dlsym(cd, "xpc_remote_connection_send_message_with_reply_sync");
    sendEvent = dlsym(cd, "xpc_remote_connection_send_message");
    require(add && init && makeRemote && activate && setHandler && request && sendEvent);
    add(bundle);
    init();

    NSString *vs = [bundle objectForInfoDictionaryKey:@"CFBundleVersion"];
    require(vs.length > 0);
    NSArray<NSString *> *parts = [vs componentsSeparatedByString:@"."];
    version = xpc_dictionary_create_empty();
    xpc_object_t components = xpc_array_create_empty();
    for (NSString *n in parts) xpc_array_set_uint64(components, XPC_ARRAY_APPEND, n.integerValue);
    xpc_dictionary_set_value(version, "components", components);
    xpc_dictionary_set_int64(version, "originalComponentsCount", parts.count);
    xpc_dictionary_set_string(version, "stringValue", vs.UTF8String);
    local = xpc_connection_create("com.apple.CoreDevice.CoreDeviceService", dispatch_get_global_queue(0, 0));
    xpc_connection_set_event_handler(local, ^(xpc_object_t event) {
        if (xpc_get_type(event) == XPC_TYPE_ERROR) _exit(1);
    });
    xpc_connection_activate(local);
}

static xpc_object_t envelope(const char *action, const char *feature, xpc_object_t input) {
    xpc_object_t msg = xpc_dictionary_create_empty();
    xpc_dictionary_set_string(msg, "CoreDevice.deviceIdentifier", device);
    xpc_dictionary_set_value(msg, "CoreDevice.coreDeviceVersion", version);
    xpc_dictionary_set_int64(msg, "CoreDevice.CoreDeviceDDIProtocolVersion", feature ? 2 : 1);
    xpc_dictionary_set_string(msg, "CoreDevice.invocationIdentifier", NSUUID.UUID.UUIDString.UTF8String);
    if (action) xpc_dictionary_set_string(msg, "CoreDevice.actionIdentifier", action);
    if (feature) {
        xpc_dictionary_set_value(msg, "CoreDevice.action", xpc_dictionary_create_empty());
        xpc_dictionary_set_string(msg, "CoreDevice.featureIdentifier", feature);
    }
    xpc_dictionary_set_value(msg, "CoreDevice.input", input);
    return msg;
}

static Remote channel(const char *feature) {
    xpc_object_t params = xpc_dictionary_create_empty();
    xpc_dictionary_set_string(params, "featureIdentifier", feature);
    xpc_object_t msg = envelope("com.apple.coredevice.action.createservicesocket", NULL, params);
    xpc_object_t reply = xpc_connection_send_message_with_reply_sync(local, msg);
    require(dictionary(reply));
    xpc_object_t output = xpc_dictionary_get_dictionary(reply, "CoreDevice.output");
    require(output != nil);
    int fd = xpc_dictionary_dup_fd(output, "fileDescriptor");
    require(fd >= 0);
    dispatch_queue_t queue = dispatch_queue_create("ai.tlbx.iphone", DISPATCH_QUEUE_SERIAL);
    Remote rc = makeRemote(fd, queue, xpc_dictionary_get_uint64(output, "remoteXPCVersionFlags"), 0);
    require(rc);
    setHandler(rc, ^(xpc_object_t event) {
        if (xpc_get_type(event) == XPC_TYPE_ERROR) _exit(1);
    });
    activate(rc);
    return rc;
}

static xpc_object_t query(Remote rc, const char *action, const char *feature, xpc_object_t params) {
    xpc_object_t reply = request(rc, envelope(action, feature, params));
    require(dictionary(reply));
    xpc_object_t output = xpc_dictionary_get_dictionary(reply, "CoreDevice.output");
    require(output != nil);
    return output;
}

static NSData *screenData(Remote rc) {
    // CoreDevice can reject concurrent shots even on separate sockets. A Mac
    // may have multiple viewers and an agent requesting a native screenshot.
    // Share only the acquisition lock. No image ever goes into the file.
    static int gate = -1;
    if (gate < 0) {
        NSString *cache = NSSearchPathForDirectoriesInDomains(NSCachesDirectory, NSUserDomainMask, YES).firstObject;
        NSString *name = [NSString stringWithFormat:@"ai.tlbx.iphone/capture-%s.lock", device];
        NSString *path = [cache stringByAppendingPathComponent:name];
        require(path && (gate = open(path.fileSystemRepresentation, O_CREAT | O_RDWR | O_NOFOLLOW | O_CLOEXEC, 0600)) >= 0);
    }
    xpc_object_t params = xpc_dictionary_create_empty();
    xpc_dictionary_set_string(params, "requestedFormat", "png");
    require(flock(gate, LOCK_EX) == 0);
    xpc_object_t output = query(rc, "com.apple.coredevice.action.capturescreenshot", screenshot, params);
    require(flock(gate, LOCK_UN) == 0);
    size_t length = 0;
    const void *bytes = xpc_dictionary_get_data(output, "image", &length);
    require(bytes && length > 24 && length <= 32 * 1024 * 1024);
    return [NSData dataWithBytes:bytes length:length];
}

// macOS coalesces ordinary background timers by up to ~125 ms per sample.
// Only arm this non-coalescing timer for active input and live video.
static void delayMicros(int microseconds) {
    static int queue = -1;
    if (queue < 0) queue = kqueue();
    struct kevent timer, tick;
    EV_SET(&timer, 1, EVFILT_TIMER, EV_ADD | EV_ONESHOT, NOTE_CRITICAL | NOTE_USECONDS, microseconds, NULL);
    require(kevent(queue, &timer, 1, &tick, 1, NULL) == 1 && !(tick.flags & EV_ERROR));
}

#ifdef TLBX_SCREEN_SOURCE
#import "IphoneCapture.h"

static Remote captureChannel;

void startScreenshots(const char *id) {
    require([[NSUUID alloc] initWithUUIDString:@(id)] != nil);
    device = strdup(id);
    setup();
    captureChannel = channel(screenshot);
}

CGImageRef copyScreenImage(int fps) {
    // One serial producer per helper. Limit requests before acquisition so a
    // freshly captured image never waits behind the server's timer.
    require(fps > 0 && fps <= 12);
    static uint64_t previous;
    uint64_t now = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
    uint64_t next = previous + 1000000000u / fps;
    if (previous && next > now + 1000) delayMicros((int)((next - now) / 1000));
    previous = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
    NSData *data = screenData(captureChannel);
    CGImageSourceRef source = CGImageSourceCreateWithData((__bridge CFDataRef)data, NULL);
    require(source);
    CGImageRef image = CGImageSourceCreateImageAtIndex(source, 0, NULL);
    CFRelease(source);
    return image;
}
#else

// Same network-order header as IphoneVideo.swift. Only explicit screenshot
// requests need the native PNG. The dock uses a bounded JPEG thumbnail.
static void capture(Remote rc, bool jpeg) {
    NSData *data = screenData(rc);
    CGImageSourceRef source = CGImageSourceCreateWithData((__bridge CFDataRef)data, NULL);
    require(source);
    NSDictionary *props = CFBridgingRelease(CGImageSourceCopyPropertiesAtIndex(source, 0, NULL));
    int w = [props[(__bridge NSString *)kCGImagePropertyPixelWidth] intValue];
    int h = [props[(__bridge NSString *)kCGImagePropertyPixelHeight] intValue];
    require(w > 0 && h > 0 && w <= 16384 && h <= 16384);
    int vw = w, vh = h;
    if (jpeg) {
        NSDictionary *options = @{
            (__bridge NSString *)kCGImageSourceCreateThumbnailFromImageAlways: @YES,
            (__bridge NSString *)kCGImageSourceThumbnailMaxPixelSize: @(MIN(1168, MAX(w, h)))
        };
        CGImageRef image = CGImageSourceCreateThumbnailAtIndex(source, 0, (__bridge CFDictionaryRef)options);
        require(image);
        vw = (int)CGImageGetWidth(image);
        vh = (int)CGImageGetHeight(image);
        NSMutableData *small = [NSMutableData data];
        CGImageDestinationRef dest = CGImageDestinationCreateWithData((__bridge CFMutableDataRef)small, CFSTR("public.jpeg"), 1, NULL);
        require(dest);
        NSDictionary *quality = @{ (__bridge NSString *)kCGImageDestinationLossyCompressionQuality: @0.68 };
        CGImageDestinationAddImage(dest, image, (__bridge CFDictionaryRef)quality);
        require(CGImageDestinationFinalize(dest));
        CFRelease(dest);
        CGImageRelease(image);
        data = small;
    }
    CFRelease(source);
    uint32_t header[] = { htonl((uint32_t)data.length), htonl((w << 16) | h), htonl((vw << 16) | vh),
                          htonl((jpeg ? 4u : 3u) << 24) };
    require(fwrite(header, 1, sizeof(header), stdout) == sizeof(header));
    require(fwrite(data.bytes, 1, data.length, stdout) == data.length);
}

static xpc_object_t event(const char *feature, const char *type, xpc_object_t payload) {
    xpc_object_t msg = xpc_dictionary_create_empty();
    xpc_dictionary_set_string(msg, "featureIdentifier", feature);
    xpc_dictionary_set_string(msg, "messageType", type);
    xpc_dictionary_set_value(msg, "payload", payload);
    return msg;
}

typedef struct { int width, height, rotation; } Screen;
static Screen currentScreen(Remote rc) {
    xpc_object_t output = query(rc, NULL, display, xpc_dictionary_create_empty());
    xpc_object_t screens = xpc_dictionary_get_array(output, "displays");
    require(screens != nil);
    for (size_t i = 0; i < xpc_array_get_count(screens); i++) {
        xpc_object_t screen = xpc_array_get_dictionary(screens, i);
        if (!screen || !xpc_dictionary_get_bool(screen, "primary")) continue;
        xpc_object_t size = xpc_dictionary_get_array(screen, "nativeSize");
        const char *orientation = xpc_dictionary_get_string(screen, "currentOrientation");
        require(size && xpc_array_get_count(size) == 2 && orientation);
        int w = (int)xpc_array_get_double(size, 0), h = (int)xpc_array_get_double(size, 1);
        require(w > 0 && h > 0 && w <= 16384 && h <= 16384);
        if (!strcmp(orientation, "rot0")) return (Screen){w, h, 0};
        if (!strcmp(orientation, "rot90")) return (Screen){h, w, 90};
        if (!strcmp(orientation, "rot180")) return (Screen){w, h, 180};
        if (!strcmp(orientation, "rot270")) return (Screen){h, w, 270};
    }
    exit(1);
}

// Indigo identifies a system gesture by the edge at touch-down. Keep that
// edge for the entire contact, even after the pointer has left the home bar.
static int touchEdge(Screen screen, int y) {
    return screen.height - y <= MIN(screen.width, screen.height) / 20 ? 3 : 0;
}

static void finger(Remote rc, Screen screen, double px, double py, int phase, int edge) {
    double x = (px + 0.5) / screen.width, y = (py + 0.5) / screen.height;
    double u = x, v = y;
    if (screen.rotation == 90) { u = y; v = 1 - x; }
    if (screen.rotation == 180) { u = 1 - x; v = 1 - y; }
    if (screen.rotation == 270) { u = 1 - y; v = x; }
    xpc_object_t payload = xpc_dictionary_create_empty(), point = xpc_dictionary_create_empty();
    xpc_dictionary_set_double(point, "x", u);
    xpc_dictionary_set_double(point, "y", v);
    xpc_dictionary_set_value(payload, "pointOne", point);
    xpc_dictionary_set_uint64(payload, "eventType", phase);
    xpc_dictionary_set_uint64(payload, "edge", edge);
    xpc_dictionary_set_uint64(payload, "target", 0);
    sendEvent(rc, event(digitizer, "IndigoDigitizerEvent", payload));
}

typedef struct {
    Screen screen;
    int x, y, edge;
    uint64_t started;
} Contact;

static void lift(Remote rc, Contact *touch) {
    if (!touch->screen.width) return;
    // A quick click can arrive in one network packet.
    uint64_t elapsed = (clock_gettime_nsec_np(CLOCK_UPTIME_RAW) - touch->started) / 1000;
    if (elapsed < 25000) delayMicros(25000 - (int)elapsed);
    finger(rc, touch->screen, touch->x, touch->y, 2, touch->edge);
    *touch = (Contact){0};
}

static bool contact(Remote rc, Remote displayChannel, Contact *touch, const char *args) {
    int phase, w, h, x, y;
    require(sscanf(args, "%d %d %d %d %d", &phase, &w, &h, &x, &y) == 5);
    require(phase >= 0 && phase <= 2);
    Screen screen = phase == 0 ? currentScreen(displayChannel) : touch->screen;
    if ((phase == 0 && touch->screen.width) || w != screen.width || h != screen.height ||
        x < 0 || y < 0 || x >= w || y >= h) {
        lift(rc, touch);
        return false;
    }
    if (phase == 0) {
        touch->screen = screen;
        touch->edge = touchEdge(screen, y);
        touch->started = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
    }
    if (phase != 2 || x != touch->x || y != touch->y)
        finger(rc, screen, x, y, phase == 0 ? 0 : 1, touch->edge);
    touch->x = x;
    touch->y = y;
    if (phase == 2) lift(rc, touch);
    return true;
}

static bool disconnected(void) {
    struct pollfd parent = { .fd = STDIN_FILENO };
    return poll(&parent, 1, 0) > 0 && (parent.revents & (POLLERR | POLLHUP));
}

static bool gesture(Remote rc, Screen screen, const char *args) {
    int w, h, x, y, endX, endY, ms;
    require(sscanf(args, "%d %d %d %d %d %d %d", &w, &h, &x, &y, &endX, &endY, &ms) == 7);
    if ((w || h) && (w != screen.width || h != screen.height)) return false;
    if (MIN(x, endX) < 0 || MIN(y, endY) < 0 || MAX(x, endX) >= screen.width || MAX(y, endY) >= screen.height) return false;
    require(ms >= 20 && ms <= 5000);
    bool drag = x != endX || y != endY;
    int count = drag ? MAX(2, (ms + 8) * 60 / 1000) : (ms + 59) / 60;
    int edge = endY < y ? touchEdge(screen, y) : 0;
    finger(rc, screen, x, y, 0, edge);
    for (int i = 1; i <= count; i++) {
        delayMicros(ms * 1000 / count);
        double t = (double)i / count;
        bool end = i == count || disconnected();
        if (drag || end) finger(rc, screen, x + (endX - x) * t, y + (endY - y) * t, end ? 2 : 1, edge);
        if (end) break;
    }
    return true;
}

static uint64_t keyboardId(Remote rc) {
    xpc_object_t params = xpc_dictionary_create_empty();
    xpc_dictionary_set_value(params, "connectedServices", xpc_dictionary_create_empty());
    xpc_object_t reply = request(rc, event(universal, "Request", params));
    require(dictionary(reply));
    xpc_object_t list = xpc_dictionary_get_array(reply, "connectedServices");
    require(list != nil);
    for (size_t i = 0; i < xpc_array_get_count(list); i++) {
        xpc_object_t service = xpc_array_get_dictionary(list, i);
        if (!service) continue;
        const char *type = xpc_dictionary_get_string(service, "DeviceTypeHint");
        if (type && !strcmp(type, "Keyboard")) return xpc_dictionary_get_uint64(service, "_ServiceID");
    }
    return 0;
}

// Universal HID keyboard report ID 1, 240 usage bits and a 48-bit timestamp.
static void report(Remote rc, uint64_t service, int code) {
    uint8_t bytes[39] = { 1 };
    int usage = code & 255;
    if (usage) bytes[1 + usage / 8] |= 1u << (usage % 8);
    if (code & 256) bytes[1 + 225 / 8] |= 1u << (225 % 8);
    if (code & 512) bytes[1 + 226 / 8] |= 1u << (226 % 8);
    uint64_t time = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
    memcpy(bytes + 31, &time, 6);
    xpc_object_t payload = xpc_dictionary_create_empty(), args = xpc_dictionary_create_empty();
    xpc_dictionary_set_uint64(args, "_1", service);
    xpc_dictionary_set_data(args, "_0", bytes, sizeof(bytes));
    xpc_dictionary_set_value(payload, "send", args);
    sendEvent(rc, event(universal, "Request", payload));
}

static void keys(Remote rc, char *line) {
    uint64_t service = keyboardId(rc);
    require(service);
    char *state = NULL;
    for (char *s = strtok_r(line, " \n", &state); s; s = strtok_r(NULL, " \n", &state)) {
        if (disconnected()) break;
        int code = atoi(s);
        require(code >= 0 && code < 768 && (code & 255) >= 4 && (code & 255) <= 82);
        if (code & 768) report(rc, service, code & 768);
        report(rc, service, code);
        delayMicros(10000);
        report(rc, service, 0);
        delayMicros(6000);
    }
    require(keyboardId(rc) == service);
}

static void home(Remote rc) {
    for (int state = 0; state < 2; state++) {
        xpc_object_t payload = xpc_dictionary_create_empty();
        xpc_dictionary_set_uint64(payload, "usagePage", 0x0c);
        xpc_dictionary_set_uint64(payload, "usageCode", 0x40);
        xpc_dictionary_set_uint64(payload, "state", state + 1);
        sendEvent(rc, event(buttons, "IndigoButtonEvent", payload));
        if (!state) delayMicros(60000);
    }
}

int main(int argc, char **argv) {
    @autoreleasepool {
        require(argc == 3 && [[NSUUID alloc] initWithUUIDString:@(argv[1])] != nil);
        device = argv[1];
        setbuf(stdout, NULL);
        alarm(10);
        setup();
        bool frames = !strcmp(argv[2], "frames");
        require(frames || !strcmp(argv[2], "control"));
        Remote primary = channel(frames ? screenshot : digitizer);
        Remote screen = NULL, keyboard = NULL, button = NULL;
        if (!frames) {
            screen = channel(display);
            Screen size = currentScreen(screen);
            printf("ready %d %d\n", size.width, size.height);
        }
        alarm(0);
        char line[8192];
        Contact touch = {0};
        while (fgets(line, sizeof(line), stdin)) {
            @autoreleasepool {
                alarm(30);
                require(strchr(line, '\n') != NULL);
                if (frames) {
                    require(!strcmp(line, "J\n") || !strcmp(line, "P\n"));
                    capture(primary, line[0] == 'J');
                } else {
                    bool ok = true;
                    if (!strncmp(line, "contact ", 8)) {
                        ok = contact(primary, screen, &touch, line + 8);
                    } else if (!strcmp(line, "lift\n")) {
                        lift(primary, &touch);
                    } else if (!strncmp(line, "touch ", 6)) {
                        ok = gesture(primary, currentScreen(screen), line + 6);
                    } else if (!strncmp(line, "keys ", 5)) {
                        if (!keyboard) keyboard = channel(universal);
                        keys(keyboard, line + 5);
                    } else {
                        require(!strcmp(line, "home\n"));
                        if (!button) button = channel(buttons);
                        home(button);
                    }
                    puts(ok ? "ok" : "stale");
                }
                alarm(0);
            }
        }
        lift(primary, &touch);
        return 0;
    }
}
#endif
