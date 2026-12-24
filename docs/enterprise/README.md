# tlbx Enterprise Administration Guide

`tlbx` defaults to standard single-user (pedestrian) mode. Corporate Mode is strictly opt-in at installation time or via OS-protected administrator policy stores.

## OS Policy Stores (Tamper-Resistant)

`tlbx-server` loads enterprise policy strictly from OS administrator-protected locations at startup, prior to reading user `settings.json`, Kestrel binding, or starting background services:

| OS | Policy Store | Management Tool |
|---|---|---|
| Windows | `HKLM\SOFTWARE\Policies\tlbx` | Group Policy (`deploy/enterprise/windows/tlbx.admx`), Microsoft Intune, or MSI |
| macOS | `/Library/Managed Preferences/ai.tlbx.ade.plist` (or root-owned `/etc/tlbx/policy.json`) | Jamf / Kandji / Intune MDM (`deploy/enterprise/macos/tlbx-policy.mobileconfig`) |
| Linux | `/etc/tlbx/policy.json` (must be `root:root`, mode `0644` or `0640`) | Ansible, Puppet, Chef, Salt, systemd (`deploy/enterprise/linux/tlbx-hardened.service`) |

If an OS policy store exists but is malformed, fails schema validation, fails Unix root/permission checks, or fails cryptographic signature verification, `tlbx-server` refuses to start with exit code `78` (`EX_CONFIG`).

## Quickstart Deployments

### Windows MSI (SCCM / Intune / GPO)
Standard pedestrian install (`CORPORATE_MODE=0` by default):
```powershell
msiexec /i tlbx-setup-win-x64.msi /qn
```
Corporate opt-in install:
```powershell
msiexec /i tlbx-setup-win-x64.msi /qn CORPORATE_MODE=1 POLICY_PROFILE=airgapped ORG_NAME="Acme Corp"
```

### PowerShell / Shell Installers (Opt-In)
```powershell
# Windows (elevated)
.\install.ps1 -SystemMode -CorporateMode -CorporateProfile selfhosted-link -OrganizationName "Acme Corp" -LinkServerUrl "https://lnk.corp.internal"
```
```sh
# Linux / macOS (root)
./install.sh --system --corporate --corporate-profile airgapped --org "Acme Corp"
```

### Verification Commands
```sh
tlbx-server --policy-status
tlbx-server --policy-status --json
tlbx-server --policy-dump
```

## Starter Profiles (`deploy/enterprise/profiles/`)
- `airgapped.json`: Zero internet egress, loopback-only bind (`127.0.0.1`), Link/Updates/Voice/RDP/VNC/Vault/Mods/ComputerUse/Elevated disabled, metadata-only audit log enabled.
- `workstation-ai.json`: Loopback-only local workstation with corporate AI gateway endpoints, no Link/RDP/VNC/Mods/Vault/personal keys.
- `selfhosted-link.json`: Pinned strictly to an internal `tlbx-link` origin (`lnk.corp.internal`), Peer MCP Dispatch forced off, QR pairing and incoming tunnels disabled.
- `agentic-lab.json`: Sandboxed agent & MCP engineering profile without `--yolo`, Computer Use, Elevated, or Link.
- `break-glass.json`: Short-lived incident/maintenance profile (2h max session, 7d API key TTL, 180d audit retention).
