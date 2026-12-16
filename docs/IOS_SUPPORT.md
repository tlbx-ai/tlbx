# tlbx for iPhone, iPad and Android

For help, feedback or feature requests, email [kontakt@tlbx.ai](mailto:kontakt@tlbx.ai). Include your device model, operating system version, tlbx version and the steps that led to the problem. Keep invitations, QR codes, recovery keys and private workspace content out of messages and screenshots.

[Provider and postal address](https://tlbx.ai/impressum) · [iOS privacy and data controls](IOS_PRIVACY.md) · [Public issue tracker](https://github.com/tlbx-ai/tlbx/issues)

## Try the app

Tap **Explore demo workspace**. Apply the suggested change, check another task, then open **Terminal** to compare `git status` and `git diff`. The demo uses local sample data and simulated commands. It works without a computer or account.

On foldables, open the inner screen or prop the phone up to use the review and terminal together. A smaller window or the on-screen keyboard can leave room for only one pane. Use **Review** or **Terminal** to switch without losing your edits.

## Connect your computer

Use a computer you control with **tlbx Link v3**. The [desktop downloads](https://github.com/tlbx-ai/tlbx/releases) include [v12.16.12-dev](https://github.com/tlbx-ai/tlbx/releases/tag/v12.16.12-dev), a compatible prerelease. If your installation asks for registration files, it uses an older version of Link.

1. On the computer, open the local tlbx address shown during setup. In **Settings → Link**, check whether the computer is already connected to a scope. A scope groups your computers and trusted devices. If connected, skip to step 4.
2. Open [tlbx Link](https://lnk.tlbx.ai) in a trusted browser. Choose **Create Scope** or use an existing scope. Keep the recovery key in a safe place.
3. Choose **+ Add Machine** and copy the invitation. In the local **Settings → Link** panel, unlock with your local password, paste the invitation and select **Connect to Scope**.
4. In the same browser, choose **+ Add Browser** to create a separate invitation for the app. In the app, tap **Connect a computer** and paste this invitation. To use the camera instead, paste it into **Link → Add Mobile Device** on the computer and scan the resulting QR code.
5. Select the online computer in the app. When prompted, enter that computer’s tlbx password. Commands run on that computer. Keep it awake and connected.

## If something goes wrong

- **Invalid or expired invitation** — Create a fresh **+ Add Browser** invitation in the right scope. Each invitation works once and expires in 15 minutes.
- **Camera unavailable** — Paste the invitation directly in the app or allow camera access in your device settings.
- **Android** — Keep Android System WebView up to date. In **Link Settings**, open **Privacy** for data controls or enable **Lock app** after setting up a screen lock.
- **Computer offline** — Check that tlbx is running on the computer and that both devices have network access. Check the scope in **Settings → Link**.
- **Lost device** — Revoke its access from the trusted Link browser. Resetting local app data clears the saved connections on that device only.
