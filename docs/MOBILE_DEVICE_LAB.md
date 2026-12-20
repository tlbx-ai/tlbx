# Mobile Device Lab

tlbx has two intentionally different mobile preview modes:

- **Responsive frame** constrains the embedded preview to a Pixel-width layout. It is fast, but it remains a desktop iframe and does not claim to emulate a mobile browser.
- **Chrome device** opens a top-level Pixel 8 target in the user's local Chrome. A small tlbx MV3 extension applies CDP device metrics, DPR, touch input, Android User-Agent and Client Hints, orientation, dynamic viewport sizes, focus, lifecycle, and screenshots.

The Chrome device runs on the computer where the user has opened tlbx. The tlbx server and the application under test may be remote. No Chrome process, Node runtime, Playwright runtime, or debugging port is required on the tlbx host.

## Connect Chrome

1. Click the visible install button beside **Responsive frame** in the Dev Browser URL bar, or open [tlbx Mobile Device Bridge in the Chrome Web Store](https://chromewebstore.google.com/detail/mipkpmmedaoighaadeedfedimiaaekcn).
2. Install the extension. **Download Chrome bridge** remains available in the overflow menu as a manual unpacked-extension fallback.
3. Click the **tlbx Mobile Device Bridge** extension icon in the tlbx tab, or press `Ctrl+Shift+Y` (`Cmd+Shift+Y` on macOS).
4. The same button now shows the device icon; click it to open the Pixel 8 target.

Chrome displays its normal debugger notice while the device target is attached.

## Controls

The Dev Browser menu exposes rotate, keyboard viewport, background/foreground lifecycle, and close actions. Existing DOM automation and screenshot commands continue to use tlbx's browser bridge because the device is registered as a normal top-level preview client.

```text
mt_mobile open
mt_mobile rotate
mt_mobile keyboard
mt_mobile background
mt_mobile foreground
mt_mobile reload
mt_mobile screenshot
mt_mobile close
```

The keyboard control approximates the viewport reduction caused by a software keyboard; desktop Chrome cannot summon a mobile operating-system keyboard. The device mode uses Chromium, so it does not reproduce WebKit/Safari rendering or iOS-only browser behavior. Final Safari-specific checks still require Safari or a real iOS device.

## Security Model

The extension has no broad host permission and no always-on content script. The user explicitly grants `activeTab` access by clicking the extension in a tlbx tab. CDP attaches only to the device tab created by the extension. Chrome still describes the powerful `debugger` permission broadly in its extension UI; tlbx limits its use in code to that extension-created tab.

## iOS in the Device tab

The **Device** tab connects to devices on the Mac running the tlbx server. Install Xcode and finish its first launch. For a [physical iPhone](#physical-iphone), pair the phone in Xcode. For a simulator, install an iOS runtime, open **Device** and choose a simulator from the toolbar. Running simulators appear first. Opening an online device or starting a simulator also enables agent access to that device for this session. The toolbar shows a green play button for a stopped simulator and a red stop button for a running simulator. Use the upright or horizontal phone button to set **Portrait** or **Landscape** with `idb`. The highlight follows the live image. The controls menu offers screenshots and short recordings. Closing the tab leaves the simulator running.

Xcode 27 uses Device Hub. Without a configured `idb` installation, the tab shows **View only**. Interact with the simulator in Device Hub and watch the live preview in tlbx. Earlier Xcode versions can use the standalone Simulator app with macOS Accessibility permission.

On an iPhone Duo simulator with `idb hinge` and `idb rotation`, the posture menu combines rotation with **Closed**, **Book**, **Laptop** and **Flat** presets. You can also set a hinge angle from 0° to 180°. The simulator can snap to a nearby angle or keep a different display active depending on the direction of travel. Check the measured angle and active display after each move. Start a new recording when changing displays.

In MCP, check `supportsHinge` in `android_devices` and use a step in `android_batch` on the approved simulator. The open posture menu follows MCP changes through the live stream, even when the image size stays the same. Use the refresh button in the menu to read changes made directly in Device Hub. During a cold boot, let iOS finish starting before retrying a timed-out read.

- `{"action":"pose"}` reads the angle, physical orientation, active display and pixel dimensions.
- `{"action":"pose","preset":"book"}` applies a preset. Other values are `closed`, `laptop` and `flat`.
- `{"action":"pose","angle":95,"orientation":"LANDSCAPE_RIGHT"}` sets either or both axes. The other orientations are `PORTRAIT`, `PORTRAIT_UPSIDE_DOWN` and `LANDSCAPE_LEFT`. Upright hardware presents a wide inner screen.

For iOS Split View, start in Book or Flat, press and hold an app icon on the Home Screen, choose **Open in Split View**, then select the second app. In a batch, use a `tap` with `durationMs` of 800 for the hold. Use a fresh screenshot for taps after a transition.

### Physical iPhone

Connect the unlocked iPhone to the Mac running tlbx, trust the Mac and pair in Xcode. Finish Xcode’s first launch and enable Developer Mode on the phone. Open **Device** (in the actions menu on a small screen) and select the iPhone to allow control and agent access for this session. A restored preview without approval offers **Allow control for this session**. Reconnecting keeps the selected phone and discards pending input.

On Macs where Xcode exposes remote input, click to tap, hold to long-press, drag to swipe, scroll with the wheel or use **Home**. The iPhone follows the pointer while you hold the mouse button. On an iPhone with Face ID, drag up from the bottom edge, pause halfway until the App Switcher appears, then release.

Click a text field and type. Input uses the US hardware keyboard layout and supports ASCII, German umlauts and ß. Paste up to 512 characters at once. **Escape** releases keyboard focus. If a number pad is missing from the mirrored image, select **123** in the toolbar. Each digit or backspace goes directly to the iPhone as a hardware keystroke. If iOS ignores external input at a secure prompt, enter the code on the phone.

Use `android_batch` for taps, swipes, text and keys on an approved `ios-dev:<udid>` using native screenshot pixels. Simulator power, rotation, UI tree and recording controls are unavailable on physical phones.

The default stream uses the Xcode developer connection. The Mac scales the images to a maximum long edge of 1168 pixels and encodes H.264 at up to 12 fps with a target of 720 kbit/s. This works without Camera access. The frame rate depends on the phone and screen content. A smaller JPEG preview is available during the first build and on browsers without H.264 decoding. Explicit screenshots remain full-size PNGs.

For smoother scrolling, **Enable USB video** requests macOS Camera access for **tlbx iPhone Screen**. macOS classifies the wired screen as a camera source. The helper selects only the matching iPhone display and captures no camera or microphone input. Connect one iPhone at a time for this mode. It targets 24 fps and 1.2 Mbit/s and falls back to the developer connection when the USB display is unavailable.

The Mac compiles bundled helper sources locally on first use. Input uses version-dependent Xcode CoreDevice services, tested with Xcode 27.3 and iOS 26.6. A phone without these services remains view-only. If a phone is offline, unlock it and check pairing and developer support in Xcode, then refresh **Device**. No companion app or signing team is required on the phone.
