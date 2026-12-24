# EDR & Antivirus Operations Guide

## Binary Inventory & Process Tree
`tlbx` ships signed Native AOT executables (Authenticode on Windows, Developer ID + notarized on macOS, SHA-256 manifest verified on Linux):

- `tlbx` (`tlbx.exe`): Lightweight supervisor / service wrapper.
- `tlbx-server` (`tlbx-server.exe`): HTTPS server, policy engine, audit logger, and session manager.
- `tlbx-pty` (`tlbx-pty.exe`): Per-terminal PTY host isolating shell lifetime from web server restarts (uses Windows ConPTY / POSIX PTY).
- `tlbx-agent` (`tlbx-agent.exe`): Optional structured agent host for approved AI CLI harnesses.

## Expected EDR Signals
- `tlbx-server` spawns `tlbx-pty`, which spawns the configured user shell (`pwsh.exe`, `cmd.exe`, `bash`, `zsh`).
- On Windows system-service installs, `tlbx-server` runs under the configured service account and impersonates `runAsUser` for interactive terminal processes.
- In `airgapped` and `workstation-ai` profiles, `tlbx-server` binds strictly to `127.0.0.1` and opens zero outbound internet sockets.
- Disable `computerUse.enabled` and `elevated.enabled` if your EDR policy flags UI automation (`SendInput` / screen capture) or credential elevation helpers.

## Recommended Allowlist Criteria
Prefer **code-signing publisher / certificate thumbprint** rules over path exclusions:
- Install directory (Windows): `%ProgramFiles%\tlbx\`
- Service configuration (Windows): `%ProgramData%\tlbx\`
- OS Policy (Windows): `HKLM\SOFTWARE\Policies\tlbx` (read-only for non-admins)
- Audit logs (default): `%ProgramData%\tlbx\audit\audit-YYYY-MM-DD.jsonl`
