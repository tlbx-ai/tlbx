# tlbx for iPhone and iPad · Privacy

Updated 13 December 2026

For questions or requests about the app and the default Link service, contact Johannes Schmidt at [kontakt@tlbx.ai](mailto:kontakt@tlbx.ai). See [iPhone and iPad support](IOS_SUPPORT.md) for pairing instructions and troubleshooting. Full contact details and information about the website and email support are in the [tlbx privacy notice](https://tlbx.ai/privacy).

## On your device

The app stores your selected server, last workspace path, lock preference and WebKit website data, including local keys, to reconnect. The app has no advertising or analytics SDK. The demo uses local examples and sends no demo inputs to a computer or model provider. The Link overview may connect in the background while you explore the demo.

Camera scanning reads a pairing code locally. Pairing uses the invitation to enroll this device with Link. Anyone with an unused invitation may gain access. Keep it private. When you enable the app lock, iOS verifies your identity. The app receives the authentication result and has no access to your biometric template or device passcode.

## Connections and workspace content

Link groups your computers and trusted devices in a scope. When you pair the app, Link stores a scope identifier and a device registration identifier together with public keys, a token hash and signed enrollment records. These identifiers let Link recognize your device and check which computers it can access. They are linked to each other for that purpose. The app does not use them for advertising or tracking.

Link keeps the device registration so it can authenticate future connections. Removing a connection on your phone or tablet only clears local access. Revoking the device in Link removes its active registration on the server. The scope and signed revocation records can remain so Link can enforce that decision for other devices. For questions about retention or deletion, contact the Link operator. For the default service, use the address above.

Link uses network addresses and connection identifiers to route traffic. Workspace content travels through an encrypted connection to your selected computer. Link may relay encrypted traffic.

Your connected computer receives the inputs and files you send. It can store session history, commands, results, recordings and files under its own settings. People who administer or have access to that workspace may see them. Access to the local network is used to reach computers or services on your network.

When you use video, voice, dictation or AI tools, your computer and its configured services may receive audio, video, prompts, attachments and project context. Check the provider and workspace settings before sharing personal information. Provider retention and use depend on the service and account. A terminal command, automation or older host may send data independently of the app’s AI permission prompts.

## Your controls

- In Link Settings, revoke AI permissions for the active supported workspace. This does not recall data or stop jobs already submitted. Manage ongoing work on the computer.
- Remove a connection from Computers or choose Reset Link data to clear local keys, cookies and website data for all connections. Save recovery keys first. Revoke a device from Link to invalidate its remote access.
- Change camera, microphone, Face ID and local network permissions in iOS Settings. Files you explicitly save or share remain at their destinations.
- Ask the computer administrator or model provider to delete history held there. For access, correction or deletion requests about the default Link service, email the contact above. Never include a private key, invitation or password.
