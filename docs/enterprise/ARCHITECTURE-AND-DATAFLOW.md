# Architecture & Data Flow (Enterprise Mode)

## Four-Layer Policy Enforcement

Every enterprise guardrail is enforced independently across four layers so no UI bypass, API call, or agent tool invocation can evade administrator policy:

1. **Startup & DI Layer (`Program.cs`, `ServerSetup.cs`, `CertificateSetup.cs`)**
   - `EnterprisePolicyLoader.LoadFromOs()` runs before `SettingsService` and Kestrel.
   - `network.forcedBindAddress` and `network.forcedPort` override CLI/env/user settings.
   - Disabled background services (`ConnectV3Service` when `link.enabled=false` or `egressMode=airgapped`; `UpdateService` timer when `updates.mode=disabled`) never open outbound sockets.
   - `tls.certificateSource` supports `windows-store` (`LocalMachine\My` thumbprint) and explicit PEM `file` paths; `tls.allowSelfSignedGeneration=false` prevents fallback cert generation; `tls.minTlsVersion="1.3"` enforces TLS 1.3 only.
   - Malformed or tampered OS policy exits fail-closed with exit code `78` (`EX_CONFIG`).

2. **HTTP / WebSocket Middleware & Settings API (`PolicyEnforcementMiddleware`, `EndpointSetup.cs`, `WebPreviewProxyMiddleware`)**
   - Every denied route returns HTTP `403 Forbidden` with JSON body `{ "errorCode": "TLBX_POLICY_DENIED", "policyKey": "...", "message": "..." }` and emits an audit event.
   - `PUT`/`PATCH /api/settings` rejects mutations to policy-locked settings with HTTP `403 TLBX_POLICY_DENIED`.
   - `webPreview.loopbackOnly=true` blocks SSRF to RFC 1918 networks, link-local cloud metadata (`169.254.169.254`), and any non-loopback host on both primary preview routes and `/webpreview/.../_ext`.
   - `files.allowedRoots` and `files.blockedPathGlobs` enforce canonicalized path restrictions and DLP glob blocking (`*.pem`, `*.pfx`, `*.key`, `.env*`, `id_rsa*`).

3. **MCP Tool Surface (`TlbxMcpEndpoints.cs`, `TlbxMcpDiscoveryTools.cs`)**
   - Disallowed Tier-1 tools and Tier-2 subtools are stripped from `tools/list` and `tools_discover`.
   - Direct invocation via `tools/call` or `tool_call` is rejected with `TLBX_POLICY_DENIED` and recorded in the audit log.

4. **Frontend UI (`policyLocks.ts`, `login.ts`)**
   - In pedestrian mode (`isCorporateManaged == false`), no corporate banners, locks, or sections are rendered.
   - In corporate mode, locked controls are disabled with a muted organization note, disabled tabs show a read-only policy notice, and `Settings -> Security` reveals the read-only Organization Policy view.
   - When `auth.mode == "oidc"`, the login screen renders OIDC Authorization Code + PKCE SSO and optionally hides local password login (`allowLocalPasswordFallback == false`).
