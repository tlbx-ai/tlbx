# Security & Compliance Questionnaire Answers

## Authentication & Identity
- **Does tlbx support enterprise SSO?** Yes. Set `auth.mode: "oidc"` with any OpenID Connect 1.0 provider (Microsoft Entra ID, Okta, Keycloak, Ping, Google Workspace). Uses Authorization Code + PKCE (`S256`), validates JWT signatures (RS256/384/512 and ES256/384/512) against IdP JWKS, enforces `iss`/`aud`/`exp`/`nonce`, and supports `allowedGroups` / `allowedEmails` authorization.
- **Can local passwords and long-lived API keys be disabled?** Yes: `auth.allowLocalPasswordFallback: false`, `auth.allowApiKeys: false` (or cap lifetime via `auth.apiKeyMaxTtlDays`), and cap web sessions via `auth.sessionMaxLifetimeMinutes`.

## Encryption & PKI
- **Is HTTP ever exposed?** No. `tlbx-server` serves HTTPS exclusively.
- **Can corporate PKI certificates be enforced?** Yes. Set `tls.certificateSource: "windows-store"` (`LocalMachine\My` thumbprint) or `"file"` (PEM cert + key), set `tls.allowSelfSignedGeneration: false`, and optionally require TLS 1.3 only (`tls.minTlsVersion: "1.3"`).

## Data Protection, GDPR & DACH Betriebsrat (Employee Privacy)
- **Does audit logging record terminal keystrokes or screen contents?** **No.** `audit.logTerminalInput` defaults to `false` across all profiles. Audit events record accountability metadata only (timestamp, actor, source IP, category, action, target path/tool, policy decision).
- **Are credentials scrubbed from audit logs?** Yes. `AuditSecretRedactor` automatically strips Bearer tokens, `mtk_*` API keys, `sk-*`/`ghp_*`/`xai-*`/`AIza*` keys, `password=`/`secret=` pairs, private key PEM blocks, and registered runtime secret values before writing to any sink.
- **Can sensitive files be blocked from browser download/preview?** Yes: `files.allowDownload: false`, `files.allowedRoots`, and `files.blockedPathGlobs` (defaulting to `*.pem`, `*.pfx`, `*.p12`, `*.key`, `.env*`, `id_rsa*`, `id_ed25519*`).

## Policy Tamper Resistance
- **Can a standard user override corporate policy via CLI flags or `settings.json`?** No. Policy is loaded exclusively from OS administrator-protected stores (`HKLM\SOFTWARE\Policies\tlbx`, `/Library/Managed Preferences/ai.tlbx.ade.plist`, or root-owned `0644` `/etc/tlbx/policy.json`). Malformed or tampered policy causes fail-closed exit code `78`.
