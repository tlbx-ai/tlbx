<p align="center">
  <img src="docs/marketing/readme/tlbx-wordmark.svg" alt="tlbx — self-hosted, browser-first Agentic Development Environment" width="100%">
</p>

<p align="center">say &ldquo;toolbox&rdquo;</p>

<p align="center">
  <a href="https://tlbx.ai"><strong>Website</strong></a>
  ·
  <a href="#install"><strong>Install</strong></a>
  ·
  <a href="#working-with-agents"><strong>Working with agents</strong></a>
  ·
  <a href="#private-remote-access"><strong>Remote access</strong></a>
  ·
  <a href="https://lnk.tlbx.ai"><strong>tlbx Link</strong></a>
  ·
  <a href="https://tlbx.ai/security"><strong>Security</strong></a>
  ·
  <a href="https://tlbx.ai/features"><strong>All features</strong></a>
</p>

<p align="center">
  <a href="https://github.com/tlbx-ai/tlbx/releases/latest"><img src="https://img.shields.io/github/v/release/tlbx-ai/tlbx?style=flat-square&color=80b6f2" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-AGPL--3.0-80b6f2?style=flat-square" alt="AGPL-3.0 license"></a>
  <img src="https://img.shields.io/badge/Windows%20%C2%B7%20macOS%20%C2%B7%20Linux-ready-80b6f2?style=flat-square" alt="Windows, macOS and Linux">
</p>

# tlbx — Self-hosted, browser-first ADE

tlbx is a free, open-source, self-hosted **[Agentic Development Environment (ADE)](https://tlbx.ai/agentic-development-environment)** and **[web terminal](https://tlbx.ai/self-hosted-web-terminal)** for Windows, macOS and Linux. Run structured coding agents and real native terminals on your own machines, and work with them from any browser.

Instead of splitting agent chats, terminal CLIs, diffs and app previews across separate tools, tlbx brings them into one browser workspace: direct structured agents, switch models or harnesses mid-thread, resume conversations across harnesses, inspect Git diffs and verify the running app in the built-in Dev Browser.

Open the same workspace from desktop, tablet or phone over a trusted LAN, private VPN or **[tlbx Link](https://lnk.tlbx.ai)** (encrypted WebRTC, no inbound port forwarding). Sessions stay alive on the host when the browser disconnects, while the host remains awake and online. Your agent provider's usual charges still apply.

**[Install tlbx](https://tlbx.ai/install)** · **[Agent Controller & ACP](https://tlbx.ai/agent-controller)** · **[ADE guide](https://tlbx.ai/agentic-development-environment)** · **[Explore the features](https://tlbx.ai/features)** · **[How it works](https://tlbx.ai/architecture)**

## Product screenshots

Follow structured agent conversations, review collapsed tool and file-change groups, switch harnesses on the fly, run native terminals and check the running app in one browser tab.

<p align="center">
  <img src="docs/marketing/readme/agent-controller.webp" alt="A tlbx v11.8.3 Agent Controller session showing a Codex-to-Antigravity handoff divider, collapsed Tools group, inline shell approval and the 2-level Harness and Model selector beside live terminal sessions" width="100%">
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
| **Agent Controller Session** | Structured coding agents (ACP and native protocols) | Streamed conversation timeline, collapsed **Tools** & **Changes** groups, inline diffs, approvals, `/usage`, **Global Resume**, and token-saving mid-thread harness handoff |
| **Terminal Session** | Shells, Claude Code, Codex, OpenCode, `btop`, `vim`, `lazygit`, tests and dev servers | Real native PTY (ConPTY / Unix PTY), with output retained on the host |

Choose the session type when you launch a tool. Both share the sidebar, files, Git view, Global Resume and Dev Browser. [See supported agents and ACP details](https://tlbx.ai/agent-controller).

### Structured Agent Controller & ACP

The **[Agent Client Protocol (ACP)](https://agentclientprotocol.com/)** lets compatible coding agents exchange structured turns, tool calls, file changes and approvals with a client instead of raw terminal text. tlbx runs an ACP client directly in `mtagenthost` alongside native integrations for **Codex** (app-server), **Claude Code** (Claude Agent SDK) and **OpenCode** (HTTP/SSE):

- **Global Resume (`Resume` in the sidebar):** Search and continue recent conversations across Codex, Claude Code, Google Antigravity and other harnesses in one view—showing both the live tlbx topic and the agent's own topic, working directory, harness and model.
- **2-level Harness & Model Selector:** Pick harness on the left and model on the right directly in the prompt bar. Same-harness changes reconfigure live; picking another harness triggers an in-place handoff.
- **Token-saving Harness Handoff:** Switch harnesses mid-conversation (or use `/handoff` and terminal-to-agent handoff). tlbx transfers user/assistant turns, changed file paths and errors while omitting routine tool noise, rendered as a clean collapsible divider.
- **Collapsed Tools & Changes + inline viewers:** Keep long turns readable with expandable tool and diff groups, live `/usage` quota info, timestamps on user and agent turns, and built-in code, image and PDF viewers.

## Any shell, any terminal app

Use **PowerShell, bash or zsh**, and terminal apps such as `btop`, `vim`, `lazygit` and database shells. Split sessions into panes to watch a build, edit files and run commands side by side. See the [self-hosted web terminal comparison](https://tlbx.ai/self-hosted-web-terminal) for how tlbx compares with ttyd, WeTTY, Cockpit and tmux.

<p align="center">
  <img src="docs/marketing/readme/any-terminal.webp" alt="btop system monitor running full-screen in a tlbx terminal session, with CPU, memory, disk, network and process panels" width="100%">
</p>

Codex fullscreen image previews work through the tmux-compatible passthrough path, including pane-local Kitty Unicode placements. Use Codex 0.168 or later with its fullscreen workspace enabled. This requires a full tlbx runtime update; existing terminal hosts must be refreshed.

## Working with agents

Keep several agents running and make their work easier to follow:

- **Organize sessions:** name, split, reorder and bookmark agents, shells and servers.
- **Send screenshots:** `Ctrl+V` / `Cmd+V` uploads an image and gives the terminal its file path. Agent Controller adds it as an attachment.
- **Write longer prompts:** use multiline input, saved drafts, file attachments and scheduled follow-ups.
- **Follow progress:** see session activity and requests for attention; supported Agent Controller runtimes expose tool calls, questions, approvals and changes.
- **Reuse input:** open **History** (`Alt+H`) to resend commands, prompts, images or files.
- **Let agents use the workspace:** the `mt` helpers let them send prompts, read terminal output and inspect or control the app preview.
- **Check the result:** open your app beside the agent, try different window sizes and inspect screenshots or browser logs.
- **Continue elsewhere:** reconnect to the same work from another browser.

Agent Controller has built-in launch options for **Codex**, **Claude Code**, **OpenCode**, **Google Antigravity** (official `agy acp`), **Grok Build**, **Gemini CLI** and **GitHub Copilot CLI**. Features depend on the agent and its configured provider. You can add custom [ACP](https://agentclientprotocol.com/) agents through `acp-agents.json`. **Claude Code** uses the official Claude Agent SDK; **OpenCode** uses its native HTTP/SSE server and requires CLI 1.14.19 or newer.

## Access your working machines

Install tlbx on each workstation or server you want to use. Open them in separate browser tabs, or connect them through tlbx's Hub. Each machine keeps its own files, tools and sessions.

## Install

Run one command on the machine where your tools should run (see the [full install guide](https://tlbx.ai/install)). The installer sets up tlbx with password-protected HTTPS and updates.

**macOS / Linux**

```bash
curl -fsSL https://get.tlbx.ai/install.sh | bash
```

**Windows PowerShell**

```powershell
irm https://get.tlbx.ai/install.ps1 | iex
```

Open the address printed by the installer. Choose service mode to start tlbx automatically after login or reboot; user mode needs no administrator access. Running programs still require the host to stay awake.

These commands install the current stable release. Add `--dev` on macOS/Linux or `-Dev` on Windows only when you explicitly want the prerelease channel.

## Private remote access

**[tlbx Link — lnk.tlbx.ai](https://lnk.tlbx.ai)** opens your real tlbx workspace through encrypted WebRTC. A direct connection is preferred; relay fallback carries encrypted traffic when the networks prevent a direct path. The host needs no inbound port forwarding.

On a host with **Link v3**, use a separate invitation for each computer or device.

1. In a trusted browser, open [Link](https://lnk.tlbx.ai) and create a scope. Store its recovery key securely.
2. Choose **+ Add Machine**. On the host, open tlbx on localhost, unlock **Settings → Link** with the local password, paste the invitation and select **Connect to Scope**.
3. To connect another browser or the [iPhone and iPad app](docs/IOS_SUPPORT.md), choose **+ Add Browser** in the trusted browser. Paste the new invitation on the device. For a QR code, use **Link → Add Mobile Device** on the host.
4. Open the computer in Link and enter **that computer’s tlbx password**. Each paired browser or computer signs in separately. Reconnecting with a valid session skips this prompt.

Invitations pair one device and expire after 15 minutes. Keep them private. Update every linked host to enforce password sign-in. Logging out, session expiry, a host restart or a password change can require signing in again. Revoke a lost device in Link.

Link currently buffers HTTP request/response bodies up to 20 MiB; streaming HTTP responses such as server-sent events are not supported through the tunnel. Direct HTTPS remains available for those workflows.

You can also connect host and client devices through a trusted LAN or a private VPN such as [Tailscale](https://tailscale.com/), then open the host's private tlbx address in your browser.

Keep HTTPS and password authentication enabled. Restrict network access to the people and devices that need it, and keep tlbx and your VPN updated.

Cloudflare Tunnel, nginx/Caddy, LAN, and other private-network setups also work.

> [!IMPORTANT]
> Repositories, credentials and processes stay on your host. Coding agents may send data to their model provider according to their configuration and terms.

## Where things run

| Part          | Behavior                                                                                   |
| ------------- | ------------------------------------------------------------------------------------------ |
| **Host**      | Your workstation or server runs tlbx and your tools |
| **Execution** | `mthost` runs terminals; `mtagenthost` runs Agent Controller sessions |
| **Client**    | A browser on your desktop, tablet or phone |
| **Lifetime**  | Sessions keep running when the browser disconnects, while the host stays awake |
| **Context**   | Files, Git changes, retained output, notes and previews belong to the session |

Closing a browser keeps sessions running. Shutting down the host stops its processes.

## Quick local trial

For a temporary local session:

```bash
npx @tlbx-ai/midterm
```

The launcher downloads the stable native binary and opens a browser. Use the native installer above for a service you can return to. The npm launcher is published separately and may lag behind native releases.

## Architecture and source

```text
browser anywhere
   ├── HTTPS / WebSocket ──► tlbx on home workstation ──► agents / repos / apps
   └── HTTPS / WebSocket ──► tlbx on office laptop ─────► agents / repos / apps
```

tlbx uses .NET 11 Native AOT, TypeScript and xterm.js. The x86/x64 binaries require the [.NET 11 CPU baseline](https://learn.microsoft.com/dotnet/core/compatibility/jit/11/minimum-hardware-requirements), including SSE4.2 and POPCNT.

Previously named **MidTerm**. Existing installations update in place; executable names such as `mt`, `mthost` and `mtagenthost` remain compatible.

- [Architecture](docs/ARCHITECTURE.md)
- [Feature guide](docs/FEATURES.md)
- [Contributing](docs/CONTRIBUTING.md)

## Security and release integrity

Report vulnerabilities through [GitHub private vulnerability reporting](https://github.com/tlbx-ai/tlbx/security/advisories/new), not a public issue. The [security policy](SECURITY.md) describes disclosure handling and the [support policy](SUPPORT.md) identifies the supported release lines.

Every native release archive has a matching platform-specific SPDX SBOM plus GitHub build-provenance and SBOM attestations. Installers and the built-in updater additionally verify a signed manifest and every packaged-file hash. See [Release integrity](docs/RELEASE-INTEGRITY.md) for verification commands and trust boundaries.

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
