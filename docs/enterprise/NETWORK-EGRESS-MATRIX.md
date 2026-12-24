# Network Egress Matrix

All `tlbx` binaries are compiled Native AOT without telemetry SDKs. Outbound connections occur only for explicitly enabled features.

| Destination | Protocol / Port | Purpose | Pedestrian Default | `workstation-ai` | `selfhosted-link` | `airgapped` |
|---|---|---|---|---|---|---|
| `127.0.0.1` / `localhost` | HTTPS (default `2000`) | Local browser UI, API, WebPreview | Enabled | Forced `127.0.0.1` | Forced `127.0.0.1` | Forced `127.0.0.1` |
| `builds.tlbx.ai` | HTTPS `443` | Update check & signed release downloads | Enabled | **Blocked** (`updates.mode=disabled`) | **Blocked** | **Blocked** |
| `lnk.tlbx.ai` | HTTPS / WSS `443` | Hosted tlbx Link signaling | Opt-in (off until enrolled) | **Blocked** (`link.enabled=false`) | **Blocked** (`allowedServerUrls`) | **Blocked** |
| `lnk.corp.internal` | HTTPS / WSS `443` | Self-hosted corporate tlbx Link | N/A | **Blocked** | Allowed (pinned) | **Blocked** |
| `api.openai.com` / `api.anthropic.com` / `generativelanguage.googleapis.com` / `api.x.ai` | HTTPS `443` | Voice assistant & optional worker inference | Opt-in (requires user API key) | Redirected via `ai.forcedEndpoints` | Blocked unless configured | **Blocked** |
| Corporate IdP (`login.microsoftonline.com`, Okta, Keycloak) | HTTPS `443` | OIDC Discovery, JWKS, token exchange | Disabled | Enabled if `auth.mode=oidc` | Enabled if `auth.mode=oidc` | Disabled |
| Corporate SIEM (`audit.syslogEndpoint`) | TCP `514` / `6514` | RFC 5424 structured audit forwarding | Disabled | Optional | Optional | Optional (LAN) |

## Verification in Air-Gapped Mode
With `profileName: "airgapped"`, `tlbx-server`:
- Does not start `ConnectV3Service` signaling loops.
- Does not start `UpdateService` check timers.
- Removes `https://builds.tlbx.ai` and `https://midterm.tlbx.ai` from the HTTP `Content-Security-Policy` `connect-src` header.
- Rejects `/api/connect/*`, `/api/voice/*`, `/api/update/check`, `/api/mods/fetch-asset`, and non-loopback `/webpreview/*` with HTTP `403 TLBX_POLICY_DENIED`.
