# tlbx mobile app: manual store handoff

Android and iOS open tlbx Link v3. Use the Link Settings shortcut on the app icon to change servers or return to the scopes overview.

## Fixed application identity

- Store name: `tlbx`
- Android application ID: `ai.tlbx.app`
- Apple bundle ID: `ai.tlbx.app`
- Version: `1.0.0`
- Minimum Android: API 26 (Android 8)
- Android target/compile SDK: API 36 (Android 16)
- Minimum Apple OS: iOS/iPadOS 16

The application identity is final for the first store publication. Do not create a second store record with another identifier after signing or publication starts.

## What the app does natively

- Opens the last machine on the configured HTTPS Link server and preserves WebView data locally.
- Uses the Link portal for invitations and scope keys. Reset removes all local WebView data after confirmation.
- Opens external links outside the app and uses system TLS validation.
- Requests camera and microphone access when needed and resumes Link on foreground return.

The iOS workspace requires a service worker. For a self-hosted build, include the portal, workspace and preview hosts in `WKAppBoundDomains` before signing. Changing the server URL alone cannot grant service worker access to a new domain.

## Google Play: manual path

### 1. Create the app record

1. In Play Console, create an app named `tlbx` with default language English.
2. Use package name `ai.tlbx.app`.
3. Enable Play App Signing. Keep the upload key described below separate from Google's app-signing key.

New submissions after 31 August 2026 must target API 36. The project already does.

### 2. Generate and back up the upload key

Run once in a private directory outside the repository:

```powershell
keytool -genkeypair -v -keystore tlbx-upload.jks -keyalg RSA -keysize 4096 -validity 10000 -alias upload -dname "CN=tlbx, O=tlbx.ai, C=DE"
```

Back up the keystore and both passwords in the password manager. Never commit the keystore.

### 3. Build the signed Android artifacts

From `src/connectors/android`:

```powershell
$env:ANDROID_HOME = 'C:\Program Files (x86)\Android\android-sdk'
$env:KEYSTORE_PATH = 'C:\private\tlbx-upload.jks'
$env:KEYSTORE_PASSWORD = '<keystore password>'
$env:KEY_ALIAS = 'upload'
$env:KEY_PASSWORD = '<key password>'
.\gradlew.bat clean assembleRelease bundleRelease --no-daemon
```

Outputs:

- Play upload: `app/build/outputs/bundle/release/app-release.aab`
- Direct test install: `app/build/outputs/apk/release/app-release.apk`

Upload the AAB to Internal testing first. Add at least one tester, install from the Play-generated link, and verify scope invitations, machine switching, login persistence, external links, background/foreground return, rotation, and the software keyboard.

### 4. Complete Play Console declarations

- App category: Tools
- Ads: No
- Target audience: adults/general productivity; do not target children
- Data safety: the native layer has no analytics or ad SDK and stores the Link origin and machine path locally. Recheck the declaration against the actual tlbx server features and privacy policy before submitting.
- App access: provide a reachable review instance and test credentials in the review instructions. A reviewer cannot validate a blank user-supplied URL without them.
- Add the privacy-policy URL, support URL, screenshots, 512x512 icon, feature graphic, short description, full description, and content rating.

## Apple App Store: manual path

Apple has required uploads to use Xcode 26 and the iOS 26 SDK since 28 April 2026.

### 1. Register identity and signing

1. In Certificates, Identifiers & Profiles, register explicit App ID `ai.tlbx.app` with display name `tlbx`.
2. Open `src/connectors/ios/MidTermConnector.xcodeproj` in Xcode 26 or newer.
3. Select the `MidTermConnector` target, then Signing & Capabilities.
4. Select team `FK7G5C74WH` if it is still the correct developer team. Keep Automatically manage signing enabled for the shortest path.
5. For manual signing instead, create an Apple Distribution certificate and an App Store distribution profile for `ai.tlbx.app`, install both on the Mac, disable automatic signing for Release, and select that profile.

The project includes localized camera, microphone, Face ID and local network usage descriptions, and `PrivacyInfo.xcprivacy` for local preferences. Verify all ten compiled InfoPlist.strings files in the distribution build.

### 2. Archive and upload

1. Select `Any iOS Device (arm64)`.
2. Product -> Archive.
3. In Organizer, run Validate App.
4. Choose Distribute App -> App Store Connect -> Upload.
5. Resolve signing, entitlement, privacy-manifest, or validation errors before continuing.

### 3. Complete App Store Connect

- Name: `tlbx`
- Subtitle: `Terminals, AI Agents & Git`
- Category: Developer Tools or Productivity
- Privacy policy URL: https://github.com/tlbx-ai/tlbx/blob/dev/docs/IOS_PRIVACY.md
- Support URL: https://github.com/tlbx-ai/tlbx/issues
- Verify Link metadata retention and subprocessors with the operator and reconcile the policy and App Privacy answers with WebKit traffic, hosting, provider access and any remote logs. The native privacy manifest alone does not determine the answers.
- Export compliance: review Link v3 end-to-end encryption and HTTPS; complete App Store Connect's current questionnaire rather than copying an old answer.
- EU distribution: complete the current DSA trader-status fields before submission.
- Age rating: complete the current questionnaire.
- App Review information: provide a reachable review instance, test credentials, and the notes below.

Use an isolated, resettable review computer with a sample repository and no personal files, production credentials or network access to private machines. Provide a renewable pairing method in App Store Connect and verify it on a second clean device. A normal Add Browser invitation expires in 15 minutes and is single-use. Do not put an invitation in the review notes. If relying on a built-in demo in lieu of required demo credentials, obtain Apple’s approval in advance.

Suggested review note:

> Open Explore demo workspace without an account. Apply or undo the suggested change, check the live preview, then switch to Terminal and try git status and git diff. The offline demo simulates these commands. For live access, use the dedicated environment supplied in App Review Information and select Connect a computer. Scan the QR code or paste a fresh invitation, then choose the online computer. Terminal commands and agents run on that computer. The app displays workspace content, including device previews when enabled. The phone icon in the workspace sidebar opens Link Settings. Privacy, app lock and local data removal are available there.

## Store assets still requiring real devices

Capture final screenshots only after the signed builds run on a representative Android phone, iPhone, and iPad. Show:

1. the native Computers overview on iOS or the Link scopes overview on Android;
2. a connected tlbx terminal;
3. switching between two machines;
4. return from background with the session restored.

Do not submit placeholder servers, dead URLs, or fabricated review credentials.

## Optional CI automation later

The existing Android and iOS release workflows can automate signed uploads after the manual store records work. They require the keystore/certificate/profile and store API secrets. CI setup is optional and is not a prerequisite for the first manual archive/upload.
