# tlbx mobile app distribution

Android and iOS open tlbx Link v3. Use the Link Settings shortcut on the app icon to change servers or return to the scopes overview.

## Fixed application identity

- Store name: `tlbx`
- Android application ID: `ai.tlbx.app`
- Apple bundle ID: `ai.tlbx.app`
- The iOS version defaults to the Xcode project setting. Pass the Android store version explicitly.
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

## Store commands

Run these commands from the repository root with Python 3.9 or newer. `plan` works offline without signing keys. `export` creates signed files. Only `upload` builds and delivers to a store.

```sh
python3 scripts/ios-appstore.py plan
python3 scripts/android-playstore.py plan --version 1.0.0
```

Both scripts use the next number after `src/connectors/build-number`. Pass `--build N` to skip numbers consumed elsewhere. Upload requires a higher number (maximum 9999). Use `--version X.Y.Z` to override the iOS project version. Neither command edits the project settings.

A successful upload records the number locally. Commit the updated counter via PR before the next mobile upload. Avoid concurrent uploads from other checkouts or CI. After any interruption, check the store before retrying. Logs and the latest packages are under `.artifacts/ios-appstore/` and `.artifacts/android-playstore/`.

## Google Play

### Prepare the signed Android bundle

Use the existing tlbx upload key. Keep it and both passwords outside the repository. Set the Android SDK, JDK and signing variables in the build environment. The example uses PowerShell and assumes `KEYSTORE_PASSWORD` and `KEY_PASSWORD` are already provided by your secret manager.

```powershell
$env:ANDROID_HOME = 'C:\Program Files (x86)\Android\android-sdk'
$env:KEYSTORE_PATH = 'C:\private\tlbx-upload.jks'
$env:KEY_ALIAS = 'upload'
python scripts/android-playstore.py export --version 1.0.0
```

The script uses the Gradle wrapper, platform 36 and build tools 37.0.0. It checks the release metadata and the AAB signature against the upload key. Use `tlbx.aab` for Play and `tlbx.apk` for direct installation. The debug key is unsuitable for Play.

### Enable track uploads

1. `tlbx` (`ai.tlbx.app`) is configured in Play Console with Play App Signing and Closed Testing (`alpha`). Keep the upload key separate from Google's app-signing key.
2. Google Play Developer API (`androidpublisher.googleapis.com`) is enabled on GCP project `jpa-agent` with service account `tlbx-play-publisher@jpa-agent.iam.gserviceaccount.com` (granted app-scoped testing-track release and store-presence permissions in Play Console). For local uploads, supply a short-lived `GOOGLE_PLAY_ACCESS_TOKEN` scoped to `https://www.googleapis.com/auth/androidpublisher`.
3. Uploads are disabled by default. Only when ready, set `GOOGLE_PLAY_UPLOAD_ENABLED=true` in the process environment and run `python3 scripts/android-playstore.py upload --version 1.0.0 --track alpha --status draft` (optionally with `--sync-assets src/connectors/android/store-assets` to sync store listings and graphics).

The script checks the bundle hash and version code returned by Google and creates a [closed-track (`alpha`) release](https://developers.google.com/android-publisher/tracks#draft_releases) by default (use `--track internal` or `--track beta` for other tracks, and `--status completed` when rolling out directly). It refuses to overwrite a pending release unless `--replace-draft` is passed, and never cancels an active review. Verify scope invitations, machine switching, login persistence, external links, background/foreground return, rotation and the keyboard before a wider rollout.

### Complete Play Console declarations

- App category: Tools
- Ads: No
- Target audience: adults/general productivity; do not target children
- Data safety: the native layer has no analytics or ad SDK and stores the Link origin and machine path locally. Recheck the declaration against the actual tlbx server features and privacy policy before submitting.
- App access: provide a reachable review instance and test credentials in the review instructions. A reviewer cannot validate a blank user-supplied URL without them.
- Add the privacy-policy URL, support URL, screenshots, 512x512 icon, feature graphic, short description, full description, and content rating.

## Apple App Store

Use the existing [tlbx record](https://appstoreconnect.apple.com/apps/6846586314/distribution/ios/version/inflight) with SKU `tlbx-ios`, bundle ID `ai.tlbx.app` and team `FK7G5C74WH`.

### Build and upload on macOS

Sign in to the team in Xcode and run as the user with access to the login keychain. No GitHub secrets are required on that Mac.

```sh
./scripts/ios-appstore.py export
./scripts/ios-appstore.py upload
```

Xcode archives for generic iOS, checks the identity, privacy manifest and localized permission prompts, then signs for distribution. Export also verifies the signed `tlbx.ipa` and entitlements. Upload starts [App Store Connect processing](https://developer.apple.com/help/app-store-connect/manage-builds/upload-builds/). Check TestFlight, resolve processing or export compliance messages, and select the intended build. Submission for review and release are separate actions.

### App Store Connect

- Name: `tlbx`
- Subtitle: `Remote terminals, agents & Git`
- Category: Developer Tools
- Privacy policy URL: https://github.com/tlbx-ai/tlbx/blob/dev/docs/IOS_PRIVACY.md
- Support URL: https://github.com/tlbx-ai/tlbx/blob/dev/docs/IOS_SUPPORT.md
- Check that the linked desktop release supports Link v3. Machine and browser invitations serve different purposes. The iOS app uses a fresh browser invitation.
- Verify Link metadata retention and subprocessors with the operator and reconcile the policy and App Privacy answers with WebKit traffic, hosting, provider access and any remote logs. The native privacy manifest alone does not determine the answers.
- Export compliance: this client uses Apple-provided HTTPS, WebRTC and WebKit Web Crypto. It ships no additional cryptographic implementation. Revisit `ITSAppUsesNonExemptEncryption` if that changes.
- EU distribution: complete the current DSA trader-status fields before submission.
- Age rating: complete the current questionnaire.
- App Review information: provide a reachable review instance, test credentials, and the notes below.

Use an isolated, resettable review computer with a sample repository and no personal files, production credentials or network access to private machines. Provide a renewable pairing method in App Store Connect and verify it on a second clean device. A normal Add Browser invitation expires in 15 minutes and is single-use. Do not put an invitation in the review notes. If relying on a built-in demo in lieu of required demo credentials, obtain Apple’s approval in advance.

Suggested review note:

> Open Explore demo workspace without an account. Apply or undo the suggested change, check the live preview, then switch to Terminal and try git status and git diff. The offline demo simulates these commands. For live access, select Connect a computer and use an invitation from Link on a computer you control. Scan the QR code or paste a fresh invitation, then choose the online computer. Terminal commands and agents run on that computer. The app displays workspace content, including device previews when enabled. The phone icon in the workspace sidebar opens Link Settings. Privacy, app lock and local data removal are available there.

## Store assets and device checks

Use clean devices or simulators with sample data for screenshots. Before submission, check the signed build on representative devices, including camera access and biometric unlock. Cover these scenarios with a dedicated workspace.

1. the native Computers overview on iOS or the Link scopes overview on Android;
2. a connected tlbx terminal;
3. switching between two machines;
4. return from background with the session restored.

Do not submit placeholder servers, dead URLs, or fabricated review credentials.

## Manual GitHub Actions

Use **iOS Release** or **Android Release** on a protected branch that contains these scripts. Choose an explicit version, build and operation. The default `export` retains only the signed packages as Actions artifacts for seven days. `upload` sends them to the selected store. Neither operation creates a GitHub release or pushes commits. After a successful upload, transfer the build number from the run summary to `src/connectors/build-number` via PR.

- iOS requires `APPSTORE_CONNECT_API_KEY_ID`, `APPSTORE_CONNECT_API_ISSUER_ID` and `APPSTORE_CONNECT_API_PRIVATE_KEY` (raw .p8 contents) with distribution signing access for this team. For local API key use, provide the first two variables and `APPSTORE_CONNECT_API_KEY_PATH` instead of the raw key.
- Android signing uses `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS` and `ANDROID_KEY_PASSWORD`. Play upload additionally requires repository variable `GOOGLE_PLAY_UPLOAD_ENABLED` set to `true` and secret `GOOGLE_PLAY_SERVICE_ACCOUNT_JSON`. Grant the service account [permission to mint its own access tokens](https://github.com/google-github-actions/auth#inputs-service-account-key-json) and enable the IAM Service Account Credentials API. Leave the variable unset until activation.
