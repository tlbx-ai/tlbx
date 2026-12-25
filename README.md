<p align="center">
  <img src="docs/marketing/readme/tlbx-wordmark.svg" alt="tlbx — self-hosted, browser-first Agentic Development Environment" width="100%">
</p>

<p align="center">say &ldquo;toolbox&rdquo;</p>

<p align="center">
  <a href="https://tlbx.ai"><strong>Website</strong></a>
  ·
  <a href="#quick-start"><strong>Quick start</strong></a>
  ·
  <a href="#working-with-agents"><strong>Working with agents</strong></a>
  ·
  <a href="#desktop-and-device-control"><strong>Desktop &amp; devices</strong></a>
  ·
  <a href="#private-remote-access"><strong>tlbx Link</strong></a>
  ·
  <a href="https://github.com/tlbx-ai/tlbx/discussions"><strong>Discussions</strong></a>
  ·
  <a href="https://tlbx.ai/enterprise"><strong>Enterprise</strong></a>
  ·
  <a href="https://tlbx.ai/security"><strong>Security</strong></a>
</p>

<p align="center">
  <a href="https://github.com/tlbx-ai/tlbx/releases/latest"><img src="https://img.shields.io/github/v/release/tlbx-ai/tlbx?style=flat-square&color=80b6f2" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-AGPL--3.0-80b6f2?style=flat-square" alt="AGPL-3.0 license"></a>
  <img src="https://img.shields.io/badge/Windows%20%C2%B7%20macOS%20%C2%B7%20Linux-ready-80b6f2?style=flat-square" alt="Windows, macOS and Linux">
  <a href="https://github.com/tlbx-ai/tlbx/discussions"><img src="https://img.shields.io/badge/GitHub-Discussions-80b6f2?style=flat-square" alt="GitHub Discussions"></a>
</p>

# tlbx — Agentic Development Environment

tlbx is a free, open-source, self-hosted **[Agentic Development Environment (ADE)](https://tlbx.ai/agentic-development-environment)** and **[web terminal](https://tlbx.ai/self-hosted-web-terminal)** for Windows, macOS and Linux. Run Claude Code, Codex, OpenCode, Antigravity and ordinary shells on your own machines—and steer sessions, inspect Git diffs, view desktops and preview running apps from any browser, including your phone.

Sessions keep running on the host when the browser disconnects. Connect over LAN, VPN (e.g. Tailscale) or end-to-end encrypted **[tlbx Link](https://lnk.tlbx.ai)** with zero inbound port forwarding. Your agent provider's usual charges still apply.

**[Install guide](https://tlbx.ai/install)** · **[Agent Controller & ACP](https://tlbx.ai/agent-controller)** · **[tlbx vs. T3 Code](https://tlbx.ai/t3code-alternative)** · **[ADE guide](https://tlbx.ai/agentic-development-environment)** · **[Engineering blog](https://tlbx.ai/blog)**

## Quick start

1. **Install on your machine** (native binary with password-protected HTTPS and signed updates; user mode requires no admin rights):

   **macOS / Linux**
   ```bash
   curl -fsSL https://get.tlbx.ai/install.sh | bash
   ```

   **Windows PowerShell**
   ```powershell
   irm https://get.tlbx.ai/install.ps1 | iex
   ```

   *(Stable channel by default. Add `--dev` on macOS/Linux or `-Dev` on Windows for continuous prereleases.)*

2. **Open the workspace:** Open the HTTPS URL printed by the installer and sign in with the password you set. Because tlbx generates a private self-signed certificate locally on your host rather than routing traffic through a cloud server, your browser will show a one-time certificate prompt—verify the printed fingerprint and proceed.

3. **Continue from another device (optional):** Open **Settings → Link** to pair your machine with [lnk.tlbx.ai](https://lnk.tlbx.ai) (or a self-hosted [tlbx-link](https://github.com/tlbx-ai/tlbx-link) instance) via QR / 8-character code, or open the host directly over your LAN or Tailscale VPN.

> **Why tlbx vs. T3 Code?** Both bring coding agents, ACP and terminals into one workspace. tlbx focuses on a browser-first, self-hosted host workspace that combines structured Agent Controller sessions (Global Resume across harnesses, mid-thread harness handoff) side by side with full native PTYs, a docked Dev Browser preview, live VNC/RDP tabs and zero-knowledge WebRTC access (`AGPL-3.0`). See the full factual comparison: **[tlbx vs. T3 Code](https://tlbx.ai/t3code-alternative)**.

## Product screenshots

Follow structured agent conversations, review collapsed tool and file-change groups, switch harnesses on the fly, run native terminals and check the running app in one browser tab.

<p align="center">
  <img src="docs/marketing/readme/agent-controller.webp" alt="A tlbx Agent Controller session showing a Codex-to-Antigravity handoff divider, collapsed Tools group, inline shell approval and the 2-level Harness and Model selector beside live terminal sessions" width="100%">
</p>

<p align="center">
  <img src="docs/marketing/readme/codex-session.webp" alt="A Codex session in tlbx showing a diff, a git-diff tool call, and its run summary while validating a POST route" width="100%">
</p>

<p align="center">
  <img src="docs/marketing/readme/opencode-session.webp" alt="An OpenCode session in tlbx adding a GET /api/status route and running the test suite green, with Codex and Claude Code sessions in the sidebar" width="100%">
</p>

<p align="center">
  <img src="docs/marketing/readme/console-and-app.webp" alt="A tlbx dev server session beside the docked Dev Browser showing the live app it serves" width="100%">
</p>

## Two session types, one workspace

| Session type | Use it for | What tlbx renders |
| ------------ | ---------- | ----------------- |
| **Agent Controller Session** | Structured coding agents (ACP and native protocols) | Streamed conversation timeline with prompt queueing, collapsed **Tools** & **Changes** groups, inline diffs, approvals, `/usage`, **Global Resume**, Antigravity Swarm tracking, and token-saving mid-thread harness handoff |
| **Terminal Session** | Shells, Claude Code, Codex, OpenCode, `btop`, `vim`, `lazygit`, tests and dev servers | Real native PTY (ConPTY / Unix PTY), with scrollback and output retained on the host |

Choose the session type when you launch a tool. Both share the sidebar, File Explorer (with mapped Windows drives and built-in code, image, PDF, `.docx`, `.xlsx` and `.pptx` viewers), Git view, Global Resume and Dev Browser. [See supported agents and ACP details](https://tlbx.ai/agent-controller).

### Structured Agent Controller & ACP

The **[Agent Client Protocol (ACP)](https://agentclientprotocol.com/)** lets compatible coding agents exchange structured turns, tool calls, file changes and approvals instead of raw terminal text. tlbx runs an ACP client directly in `mtagenthost` alongside native integrations for **Codex** (app-server), **Claude Code** (Claude Agent SDK), **OpenCode 2** (HTTP/SSE with native model selection) and **Google Antigravity 1.6+** (`agy acp`, `--add-dir`, custom `--agent` picker and `/usage`):

- **Global Resume (`Resume` in the sidebar):** Search and continue recent conversations across Codex, Claude Code, Google Antigravity and other harnesses in one view—showing both the tlbx topic and the agent's own topic, working directory, harness and model.
- **2-level Harness & Model Selector:** Pick harness on the left and model on the right directly in the prompt bar. Same-harness changes reconfigure live; picking another harness triggers an in-place handoff.
- **Token-saving Harness Handoff:** Switch harnesses mid-conversation (or use `/handoff` and terminal-to-agent handoff). tlbx transfers user/assistant turns, changed file paths and errors while omitting routine tool noise.
- **Antigravity Swarm Sidebar:** Expand the Swarm group under an Antigravity coordinator session to follow spawned workers, assignments and completion counts live.
- **Prompt Queueing & Virtualized History:** Queue follow-up prompts while a session starts and scroll smoothly through long chats.

## Any shell, any terminal app

Use **PowerShell, bash or zsh**, and terminal apps such as `btop`, `vim`, `lazygit` and database shells. Split sessions into panes to watch a build, edit files and run commands side by side. See the [self-hosted web terminal comparison](https://tlbx.ai/self-hosted-web-terminal) for how tlbx compares with ttyd, WeTTY, Cockpit and tmux.

<p align="center">
  <img src="docs/marketing/readme/any-terminal.webp" alt="btop system monitor running full-screen in a tlbx terminal session, with CPU, memory, disk, network and process panels" width="100%">
</p>

Codex fullscreen image previews work through the tmux-compatible passthrough path, including pane-local Kitty Unicode placements (Codex 0.168+ with fullscreen workspace enabled).

## Working with agents

- **Organize sessions:** name, split, reorder and bookmark agents, shells and servers; view connected computers in the same Link Scope side by side in the sidebar.
- **Send screenshots & files:** `Ctrl+V` / `Cmd+V` uploads an image and inserts its path in terminals, or attaches it directly in Agent Controller sessions.
- **Command Bay:** write multiline prompts with per-session drafts, file attachments, reusable actions, **History** (`Alt+H`) and scheduled follow-ups.
- **TLBX MCP control plane:** native MCP tools let agents inspect and steer terminals, ACP sessions, Git diffs, docked Dev Browser previews and peer computers across a Link Scope.
- **Interactive approvals & Secrets Vault:** approve **elevated / `sudo`** commands and **`secrets_prompt`** requests inline in the UI—never exposing vault secrets in agent transcripts.
- **Direct Voice Orchestration:** talk to your workspace over WebSocket voice sessions that act through your authenticated browser session.

Built-in Agent Controller launchers include **Codex**, **Claude Code**, **OpenCode**, **Google Antigravity**, **Grok Build**, **Gemini CLI** and **GitHub Copilot CLI**. Add custom [ACP](https://agentclientprotocol.com/) agents through `acp-agents.json`.

## Desktop and device control

- **Live VNC & RDP tabs:** Open macOS Screen Sharing / Linux VNC or Windows RDP directly inside tlbx session tabs, with saved encrypted vault credentials, adaptive scaling over Link and automatic pause when hidden.
- **Computer Use (with explicit approval):** Agents can request in-memory desktop observation (`computer_see` with OCR anchors and `computer_watch`), verified UI actions (`computer_do`) and visible desktop terminal commands (`computer_run`) across Windows, macOS and Linux. Every request shows its purpose in the sidebar with a live action counter and Stop button.
- **Android & developer iPhone control:** Inspect and interact with connected Android devices and developer iPhones directly from the Device tab.

## Private remote access

**[tlbx Link (`lnk.tlbx.ai`)](https://lnk.tlbx.ai)** connects your browser or mobile app to your host through an end-to-end encrypted, post-quantum hardened WebRTC tunnel (direct P2P preferred, encrypted TURN relay fallback, zero inbound port forwarding). Keys are generated locally (`non-extractable` WebCrypto); the signaling server sees only public keys and ciphertext. Use hosted `https://lnk.tlbx.ai` or self-host **[tlbx-ai/tlbx-link](https://github.com/tlbx-ai/tlbx-link)** (AGPL-3.0).

1. **Create a Scope** on [lnk.tlbx.ai](https://lnk.tlbx.ai) (or your self-hosted Link server) and save your **Recovery Kit**.
2. **Pair a host:** Open **Settings → Link** on `localhost` / LAN, unlock with your local password, and scan the **Connect QR** (or enter its 8-character code) under **+ Add Computer**.
3. **Add devices or sign in on the go:** Pair phones, tablets or browsers via QR/code (including RAM-only temporary Incognito sessions and optional WebAuthn Passkey Vault), or use the native iOS/iPadOS ([guide](docs/IOS_SUPPORT.md)) and Android apps.
4. **Revoke anytime:** Manage connected computers and trusted devices directly inside your Scope.

Direct access over a trusted LAN, [Tailscale](https://tailscale.com/), WireGuard, Cloudflare Tunnel or nginx/Caddy with HTTPS and password authentication is also supported.

## Enterprise and corporate guardrails

tlbx defaults to single-user mode with zero corporate UI or restrictions. Organizations can opt in to **Corporate Mode** via OS-enforced policy stores (Windows GPO/Intune `HKLM\SOFTWARE\Policies\tlbx`, macOS MDM plist, or root-owned `/etc/tlbx/policy.json`, fail-closed):

- **Four-layer enforcement** across startup/DI, HTTP/WebSocket middleware, MCP tool discovery/invocation, and locked read-only settings.
- **Capability & DLP guardrails:** air-gap egress mode, internal Link server pinning, feature kill-switches (RDP, VNC, Computer Use, Elevated/Sudo, Voice, self-updates), loopback-only WebPreview guard, and file DLP rules.
- **Enterprise identity, PKI & audit:** Native AOT OIDC SSO (PKCE for Entra ID, Okta, Keycloak), Windows Cert Store / PEM TLS 1.3, and GDPR-/Betriebsrat-safe structured audit logs (terminal keystrokes excluded by default).

See **[tlbx.ai/enterprise](https://tlbx.ai/enterprise)**, the **[Enterprise Administration Guide & CISO Trust Pack](docs/enterprise/README.md)**, and ready-to-deploy templates/profiles in **[`deploy/enterprise/`](deploy/enterprise/)**.

> [!IMPORTANT]
> Repositories, credentials and processes stay on your host. Coding agents may send prompts and context to their configured model provider according to that provider's terms.

## Where things run

| Part          | Behavior                                                                                   |
| ------------- | ------------------------------------------------------------------------------------------ |
| **Host**      | Your workstation or server runs tlbx and your tools |
| **Execution** | `mthost` runs terminals; `mtagenthost` runs Agent Controller sessions |
| **Client**    | Any browser on desktop, tablet or phone (or native iOS/Android Link app) |
| **Lifetime**  | Sessions keep running when the browser disconnects, while the host stays awake |
| **Context**   | Files, Git changes, retained output, notes and previews belong to the session |

## Quick local trial

For a temporary local session without installing a persistent service:

```bash
npx @tlbx-ai/midterm
```

The launcher downloads the stable native binary and opens a browser. It is published separately and may lag behind native releases; use the native installer in [Quick start](#quick-start) for daily use.

## Architecture and source

```text
browser anywhere
   ├── Direct HTTPS / VPN / tlbx Link (E2EE WebRTC) ──► tlbx on workstation ──► agents / repos / desktops
   └── Direct HTTPS / VPN / tlbx Link (E2EE WebRTC) ──► tlbx on server      ──► agents / repos / apps
```

tlbx uses .NET 11 Native AOT, TypeScript and xterm.js. The x86/x64 binaries require the [.NET 11 CPU baseline](https://learn.microsoft.com/dotnet/core/compatibility/jit/11/minimum-hardware-requirements), including SSE4.2 and POPCNT.

Previously named **MidTerm**. Existing installations update in place; executable names such as `mt`, `mthost` and `mtagenthost` remain compatible.

- [Architecture](docs/ARCHITECTURE.md)
- [Feature guide](docs/FEATURES.md)
- [Contributing](docs/CONTRIBUTING.md)

## Security and release integrity

Report vulnerabilities through [GitHub private vulnerability reporting](https://github.com/tlbx-ai/tlbx/security/advisories/new), not a public issue. The [security policy](SECURITY.md) describes disclosure handling and the [support policy](SUPPORT.md) identifies the supported release lines.

Every native release archive has a matching platform-specific SPDX SBOM plus GitHub build-provenance and SBOM attestations. Windows binaries and `.msi` installers are Authenticode-signed; macOS binaries, `.dmg` and `.pkg` installers are Developer ID-signed and notarized. Installers and the built-in updater verify a signed manifest and every packaged-file hash. See [Release integrity](docs/RELEASE-INTEGRITY.md) for verification commands and trust boundaries.

## Community & feedback

- **[GitHub Discussions](https://github.com/tlbx-ai/tlbx/discussions)** — questions, workflows, and feedback
- **[Issues](https://github.com/tlbx-ai/tlbx/issues)** — bug reports and feature requests
- **[@spaceMonster on X](https://x.com/spaceMonster)** — development updates
- **[Contributing guide](docs/CONTRIBUTING.md)** — build setup, code style, and PR checklist

### Community client

[midterm-gtk](https://github.com/elsirion/midterm-gtk) is an independent,
community-maintained GTK4/libadwaita desktop client with VTE terminals. It
connects through tlbx's REST and WebSocket mux/state channels. It is
unofficial and is not maintained or support-guaranteed by the tlbx project.

```bash
git clone https://github.com/tlbx-ai/tlbx.git tlbx
cd tlbx
dotnet build src/Ai.Tlbx.Ade.Server/Ai.Tlbx.Ade.Server.csproj
```

Uninstallers: [macOS/Linux](https://get.tlbx.ai/uninstall.sh) · [Windows](https://get.tlbx.ai/uninstall.ps1)

tlbx is [GNU AGPL v3](LICENSE). Commercial licensing is available from [tlbx-ai](https://github.com/tlbx-ai).
