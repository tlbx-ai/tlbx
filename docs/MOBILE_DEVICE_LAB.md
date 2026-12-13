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

The **Device** tab connects to devices on the Mac running the tlbx server. Install Xcode, finish its first launch, and install an iOS runtime. Open **Device** and choose a simulator from the toolbar. Running simulators appear first. Opening an online device or starting a simulator also enables agent access to that device for this session. The toolbar shows a green play button for a stopped simulator and a red stop button for a running simulator. Use the upright or horizontal phone button to set **Portrait** or **Landscape** with `idb`. The highlight follows the live image. The controls menu offers screenshots and short recordings. Closing the tab leaves the simulator running.

Xcode 27 uses Device Hub. Without a configured `idb` installation, the tab shows **View only**. Interact with the simulator in Device Hub and watch the live preview in tlbx. Earlier Xcode versions can use the standalone Simulator app with macOS Accessibility permission.

On an iPhone Duo simulator with `idb hinge` and `idb rotation`, the posture menu combines rotation with **Closed**, **Book**, **Laptop** and **Flat** presets. You can also set a hinge angle from 0° to 180°. The simulator can snap to a nearby angle or keep a different display active depending on the direction of travel. Check the measured angle and active display after each move. Start a new recording when changing displays.

In MCP, check `supportsHinge` in `android_devices` and use a step in `android_batch` on the approved simulator. The open posture menu follows MCP changes through the live stream, even when the image size stays the same. Use the refresh button in the menu to read changes made directly in Device Hub. During a cold boot, let iOS finish starting before retrying a timed-out read.

- `{"action":"pose"}` reads the angle, physical orientation, active display and pixel dimensions.
- `{"action":"pose","preset":"book"}` applies a preset. Other values are `closed`, `laptop` and `flat`.
- `{"action":"pose","angle":95,"orientation":"LANDSCAPE_RIGHT"}` sets either or both axes. The other orientations are `PORTRAIT`, `PORTRAIT_UPSIDE_DOWN` and `LANDSCAPE_LEFT`. Upright hardware presents a wide inner screen.

For iOS Split View, start in Book or Flat, press and hold an app icon on the Home Screen, choose **Open in Split View**, then select the second app. In a batch, use a `tap` with `durationMs` of 800 for the hold. Use a fresh screenshot for taps after a transition.

To preview an iPhone, pair it with the Mac in Xcode, unlock it, enable Developer Mode if required, and refresh the device list. Select the connected phone to view its screen or take a screenshot. Physical devices use `devicectl device capture screenshot` when available. They do not expose simulator power controls, touch injection, or recording in the tab. A paired phone without a connected developer tunnel is listed as offline.
