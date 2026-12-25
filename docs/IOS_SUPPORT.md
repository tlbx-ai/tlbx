# tlbx for iPhone, iPad and Android

For help, feedback or feature requests, email [kontakt@tlbx.ai](mailto:kontakt@tlbx.ai). Include your device model, operating system version, tlbx version and the steps that led to the problem. Keep invitations, QR codes, recovery keys and private workspace content out of messages and screenshots.

[Provider and postal address](https://tlbx.ai/impressum) · [iOS privacy and data controls](IOS_PRIVACY.md) · [Public issue tracker](https://github.com/tlbx-ai/tlbx/issues)

## Try the app

Tap **Explore demo workspace**. Apply the suggested change, check another task, then open **Terminal** to compare `git status` and `git diff`. The demo uses local sample data and simulated commands. It works without a computer or account.

On foldables, open the inner screen or prop the phone up to use the review and terminal together. A smaller window or the on-screen keyboard can leave room for only one pane. Use **Review** or **Terminal** to switch without losing your edits.

## Connect your computer

Use a computer you control with **tlbx Link v3**. The steps below work with [tlbx v12.24.0](https://github.com/tlbx-ai/tlbx/releases/tag/v12.24.0).

1. Open [tlbx Link](https://lnk.tlbx.ai) in a trusted browser. If your computer is already listed, skip to step 4.
2. Choose **Create Scope** or use an existing scope. A scope groups your computers and trusted devices. Store the Recovery Kit privately.
3. Open **Settings → Link** on the computer, unlock with your local password and choose **Show Connect QR**. In the trusted browser, choose **+ Add tlbx Host**, enter the eight-character code from the computer and approve the connection.
4. Choose **+ Add Browser / App** in the trusted browser. In the app, tap **Connect to a Scope** (**Connect a computer** in earlier versions). On iOS 1.1.0 or later, tap **Scan QR code** and scan the QR code in the browser. To pair without the camera, expand **Manual pairing token (fallback)** in the browser, choose **Copy Token**, paste the token into the app and tap **Connect**.
5. Select the online computer in the app. When prompted, enter that computer’s tlbx password. Commands run on that computer. Keep it awake and connected.

## If something goes wrong

- **Invalid or expired invitation** — Choose **+ Add Browser / App** in the correct scope to get a new QR code or single-use token. The eight-character code from the computer belongs in the trusted browser.
- **Camera unavailable** — Paste the invitation directly in the app or allow camera access in your device settings.
- **Android** — Keep Android System WebView up to date. In **Link Settings**, open **Privacy** for data controls or enable **Lock app** after setting up a screen lock.
- **Computer offline** — Check that tlbx is running on the computer and that both devices have network access. Check the scope in **Settings → Link**.
- **Lost device** — Revoke its access from the trusted Link browser. Resetting local app data clears the saved connections on that device only.
