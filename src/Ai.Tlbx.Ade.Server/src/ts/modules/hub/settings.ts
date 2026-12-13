// Localhost Link (v3) status, machines overview, and password-gated configuration tab.
import { openMobilePairing } from './mobilePairing';
import { showConfirm } from '../../utils/dialog';
import { openSettings, switchSettingsTab } from '../settings';
import { isLocalConnectSetup } from '../settings/connectSetup';

export interface SwarmIssue {
  code: string;
  severity: string;
  message: string;
}

export interface SwarmPeerDiagnostic {
  nodeId: string;
  name: string;
  kind: string;
  online: boolean;
  certVerified: boolean;
  revoked: boolean;
  os?: string | null;
  version?: string | null;
  sessionCount: number;
  needsAttention: boolean;
}

export interface SwarmDiagnosticsSnapshot {
  enrolled: boolean;
  serverUrl?: string | null;
  scopeId?: string | null;
  scopeName?: string | null;
  nodeId?: string | null;
  boxName?: string | null;
  peerMcpPolicy: string;
  signalingConnected: boolean;
  signalingConnectedAt?: number | null;
  lastError?: string | null;
  reconnectAttempts: number;
  epoch: number;
  revokedCount: number;
  activeIncomingTunnels: number;
  activeOutgoingTunnels: number;
  machineName: string;
  peers: SwarmPeerDiagnostic[];
  issues: SwarmIssue[];
}

export interface LinkMachineItem {
  name: string;
  isSelf: boolean;
  online: boolean;
  os: string | null;
  sessionCount: number;
  activeTunnels: number;
  certVerified: boolean;
  revoked: boolean;
}

export interface LinkScopeSummary {
  machines: LinkMachineItem[];
  onlineMachineCount: number;
  onlineBrowserCount: number;
  visibleIssues: SwarmIssue[];
}

export interface LinkPanelVisibility {
  showMachines: boolean;
  showReadonlyPolicy: boolean;
  showRemoteNote: boolean;
  showLockGate: boolean;
  showJoinForm: boolean;
  showEnrolledControls: boolean;
}

let bound = false;
let unlockedToken: string | null = null;
let unlockedUntil = 0;
let lastSnapshot: SwarmDiagnosticsSnapshot | null = null;

function byId(id: string): HTMLElement | null {
  return document.getElementById(id);
}

function setHidden(id: string, hidden: boolean): void {
  const node = byId(id);
  if (node) node.hidden = hidden;
}

function inputValue(id: string): string {
  const node = document.getElementById(id) as HTMLInputElement | null;
  return node?.value.trim() ?? '';
}

function escapeHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function setActionStatus(message: string, isError = false): void {
  const node = byId('swarm-action-status');
  if (!node) return;
  node.textContent = message;
  node.hidden = !message;
  node.dataset.tone = isError ? 'error' : 'info';
}

function isUnlocked(): boolean {
  if (!unlockedToken) return false;
  if (Date.now() >= unlockedUntil) {
    unlockedToken = null;
    unlockedUntil = 0;
    return false;
  }
  return true;
}

function isRemoteLinkSession(): boolean {
  return window.location.pathname.startsWith('/remote/');
}

function formatPolicyLabel(policy: string): string {
  return policy === 'allow_scope' ? 'Allow within Scope' : 'Off (Human UI only)';
}

export function partitionLinkPeers(snap: SwarmDiagnosticsSnapshot): LinkScopeSummary {
  const selfMachine: LinkMachineItem = {
    name: snap.boxName?.trim() || snap.machineName,
    isSelf: true,
    online: snap.signalingConnected,
    os: null,
    sessionCount: 0,
    activeTunnels: snap.activeIncomingTunnels,
    certVerified: true,
    revoked: false,
  };

  const remoteMachines: LinkMachineItem[] = snap.peers
    .filter((peer) => peer.kind === 'box')
    .sort((a, b) => Number(b.online) - Number(a.online) || a.name.localeCompare(b.name))
    .map((peer) => ({
      name: peer.name,
      isSelf: false,
      online: peer.online,
      os: peer.os ?? null,
      sessionCount: peer.sessionCount,
      activeTunnels: 0,
      certVerified: peer.certVerified,
      revoked: peer.revoked,
    }));

  const machines = snap.enrolled ? [selfMachine, ...remoteMachines] : [];
  const onlineMachineCount = machines.filter((machine) => machine.online).length;
  const onlineBrowserCount = snap.peers.filter(
    (peer) => peer.kind === 'browser' && peer.online,
  ).length;
  const visibleIssues = snap.issues.filter((issue) => issue.code !== 'not_enrolled');

  return { machines, onlineMachineCount, onlineBrowserCount, visibleIssues };
}

export function resolveLinkPanelVisibility(args: {
  enrolled: boolean;
  unlocked: boolean;
  isRemote: boolean;
}): LinkPanelVisibility {
  return {
    showMachines: args.enrolled,
    showReadonlyPolicy: args.enrolled && (args.isRemote || !args.unlocked),
    showRemoteNote: args.isRemote,
    showLockGate: !args.isRemote && !args.unlocked,
    showJoinForm: !args.isRemote && args.unlocked && !args.enrolled,
    showEnrolledControls: !args.isRemote && args.unlocked && args.enrolled,
  };
}

function updateLockUi(enrolled: boolean): void {
  const visibility = resolveLinkPanelVisibility({
    enrolled,
    unlocked: isUnlocked(),
    isRemote: isRemoteLinkSession(),
  });

  setHidden('link-machines-section', !visibility.showMachines);
  setHidden('link-policy-readonly', !visibility.showReadonlyPolicy);
  setHidden('link-remote-note', !visibility.showRemoteNote);
  setHidden('swarm-lock-gate', !visibility.showLockGate);
  setHidden('swarm-join-form', !visibility.showJoinForm);
  setHidden('swarm-enrolled-controls', !visibility.showEnrolledControls);

  const heading = byId('link-config-heading');
  if (heading) {
    heading.textContent = enrolled ? 'Access & Configuration' : 'Connect this Machine';
  }
  const lockHint = byId('link-lock-hint');
  if (lockHint) {
    lockHint.textContent = enrolled
      ? 'Confirm your local tlbx password to change access policy or leave this Scope.'
      : 'Confirm your local tlbx password to connect this machine to a Scope.';
  }
}

function updateHeaderDot(snap: SwarmDiagnosticsSnapshot): void {
  const status = !snap.enrolled ? 'unknown' : snap.signalingConnected ? 'ok' : 'error';
  const headerDot = byId('link-swarm-dot');
  if (headerDot) headerDot.dataset.status = status;
  const heroDot = byId('link-hero-dot');
  if (heroDot) heroDot.dataset.status = status;
}

function renderIssueItem(issue: SwarmIssue): string {
  const cls =
    issue.severity === 'error'
      ? 'link-issue-error'
      : issue.severity === 'warning'
        ? 'link-issue-warning'
        : 'link-issue-info';
  return `<div class="link-issue-banner ${cls}"><strong>${escapeHtml(
    issue.severity.toUpperCase(),
  )}</strong><span>${escapeHtml(issue.message)}</span></div>`;
}

function renderMachineRow(machine: LinkMachineItem): string {
  const statusClass = machine.online ? 'hub-status-online' : 'hub-status-offline';
  const stateLabel = machine.online ? 'Online' : 'Offline';
  const subtitleParts = [stateLabel];
  if (machine.os) subtitleParts.push(machine.os);

  const selfBadge = machine.isSelf
    ? '<span class="link-this-machine-badge">This machine</span>'
    : '';

  const pills: string[] = [];
  if (machine.isSelf && machine.activeTunnels > 0) {
    const label =
      machine.activeTunnels === 1 ? '1 active tunnel' : `${machine.activeTunnels} active tunnels`;
    pills.push(`<span class="hub-machine-pill">${label}</span>`);
  } else if (!machine.isSelf && machine.online) {
    const label =
      machine.sessionCount > 0
        ? machine.sessionCount === 1
          ? '1 session'
          : `${machine.sessionCount} sessions`
        : 'Idle';
    pills.push(`<span class="hub-machine-pill">${label}</span>`);
  }

  if (!machine.certVerified) {
    pills.push('<span class="hub-machine-pill hub-machine-pill-danger">Unverified</span>');
  }
  if (machine.revoked) {
    pills.push('<span class="hub-machine-pill hub-machine-pill-danger">Revoked</span>');
  }

  return `<article class="hub-machine-row ${statusClass}">
    <div class="hub-machine-main">
      <span class="hub-machine-indicator" aria-hidden="true"></span>
      <div class="hub-machine-identity">
        <div class="link-machine-name-row">
          <span class="hub-machine-name">${escapeHtml(machine.name)}</span>
          ${selfBadge}
        </div>
        <span class="hub-machine-url">${escapeHtml(subtitleParts.join(' · '))}</span>
      </div>
    </div>
    <div class="hub-machine-meta">${pills.join('')}</div>
  </article>`;
}

function buildMetaLine(snap: SwarmDiagnosticsSnapshot, summary: LinkScopeSummary): string {
  const parts: string[] = [];
  parts.push(
    summary.onlineMachineCount === 1
      ? '1 machine online'
      : `${summary.onlineMachineCount} of ${summary.machines.length} machines online`,
  );
  if (summary.onlineBrowserCount > 0) {
    parts.push(
      summary.onlineBrowserCount === 1
        ? '1 browser connected'
        : `${summary.onlineBrowserCount} browsers connected`,
    );
  }
  if (snap.activeIncomingTunnels > 0) {
    parts.push(
      snap.activeIncomingTunnels === 1
        ? '1 active remote session'
        : `${snap.activeIncomingTunnels} active remote sessions`,
    );
  }
  return parts.join(' · ');
}

function setText(id: string, value: string): void {
  const node = byId(id);
  if (node) node.textContent = value;
}

function setHeroBadge(label: string, state: 'idle' | 'online' | 'offline'): void {
  const badge = byId('link-status-badge');
  if (!badge) return;
  badge.textContent = label;
  badge.dataset.state = state;
}

function mobilePairingTarget(
  snap: SwarmDiagnosticsSnapshot | null,
): { serverUrl: string; scopeId: string } | null {
  if (
    !snap?.enrolled ||
    !snap.serverUrl ||
    !snap.scopeId ||
    !isLocalConnectSetup() ||
    isRemoteLinkSession()
  )
    return null;
  return { serverUrl: snap.serverUrl, scopeId: snap.scopeId };
}

function renderHero(snap: SwarmDiagnosticsSnapshot, summary: LinkScopeSummary): void {
  const boxInput = document.getElementById('swarm-box-name') as HTMLInputElement | null;
  if (boxInput && !boxInput.value) {
    boxInput.value = snap.boxName ?? snap.machineName;
  }

  setHidden('link-add-mobile', !mobilePairingTarget(snap));
  const portalLink = byId('link-open-portal') as HTMLAnchorElement | null;
  if (portalLink && snap.serverUrl) {
    portalLink.href = snap.serverUrl;
  }

  if (!snap.enrolled) {
    setText('link-scope-title', 'Not linked');
    setHeroBadge('Disconnected', 'idle');
    setText(
      'link-hero-subtitle',
      'Connect this machine to a Scope on lnk.tlbx.ai for encrypted remote access.',
    );
    setText('link-meta-line', '');
    setHidden('link-meta-line', true);
    return;
  }

  setText('link-scope-title', snap.scopeName?.trim() || 'Linked Scope');
  setHeroBadge(
    snap.signalingConnected ? 'Online' : 'Offline',
    snap.signalingConnected ? 'online' : 'offline',
  );
  setText('link-hero-subtitle', `This machine: ${snap.boxName?.trim() || snap.machineName}`);
  setText('link-meta-line', buildMetaLine(snap, summary));
  setHidden('link-meta-line', false);
}

function renderDiagnostics(snap: SwarmDiagnosticsSnapshot): void {
  lastSnapshot = snap;
  const summary = partitionLinkPeers(snap);

  updateHeaderDot(snap);
  updateLockUi(snap.enrolled);
  renderHero(snap, summary);

  const policy = document.getElementById('swarm-peer-mcp-policy') as HTMLSelectElement | null;
  if (policy) {
    policy.value = snap.peerMcpPolicy === 'allow_scope' ? 'allow_scope' : 'off';
  }
  const readonlyPolicy = byId('link-policy-readonly-value');
  if (readonlyPolicy) {
    readonlyPolicy.textContent = formatPolicyLabel(snap.peerMcpPolicy);
  }

  const issuesEl = byId('swarm-diag-issues');
  if (issuesEl) {
    issuesEl.innerHTML = summary.visibleIssues.map(renderIssueItem).join('');
    issuesEl.hidden = summary.visibleIssues.length === 0;
  }

  const countEl = byId('link-machines-count');
  if (countEl) {
    countEl.textContent =
      summary.machines.length === 1 ? '1 machine' : `${summary.machines.length} machines`;
  }

  const peersEl = byId('swarm-diag-peers');
  if (peersEl) {
    peersEl.innerHTML = summary.machines.map(renderMachineRow).join('');
  }
}

export async function refreshSwarmDiagnostics(): Promise<void> {
  try {
    const resp = await fetch('/api/connect/v3/diagnostics', {
      credentials: 'same-origin',
      cache: 'no-store',
    });
    if (!resp.ok) return;
    renderDiagnostics((await resp.json()) as SwarmDiagnosticsSnapshot);
  } catch {
    // Ignore transient network errors while settings are closed.
  }
}

async function handleUnlock(): Promise<void> {
  try {
    const pwEl = document.getElementById('swarm-unlock-password') as HTMLInputElement | null;
    const password = pwEl?.value ?? '';
    if (!password) throw new Error('Enter your local tlbx password.');
    const resp = await fetch('/api/connect/unlock', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ password }),
    });
    if (!resp.ok) throw new Error('Password confirmation failed.');
    const data = (await resp.json()) as { unlockToken?: string; expiresIn?: number };
    if (!data.unlockToken) throw new Error('Missing unlock token.');
    unlockedToken = data.unlockToken;
    unlockedUntil = Date.now() + (data.expiresIn ?? 600) * 1000;
    if (pwEl) pwEl.value = '';
    setActionStatus('');
    updateLockUi(lastSnapshot?.enrolled ?? false);
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Unlock failed.', true);
  }
}

function handleLock(): void {
  unlockedToken = null;
  unlockedUntil = 0;
  setActionStatus('');
  updateLockUi(lastSnapshot?.enrolled ?? false);
}

async function handlePolicyChange(value: string): Promise<void> {
  try {
    if (!isUnlocked()) throw new Error('Unlock Link configuration first.');
    const resp = await fetch('/api/connect/v3/policy', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ peerMcpPolicy: value, unlockToken: unlockedToken }),
    });
    if (!resp.ok) throw new Error('Failed to update policy.');
    renderDiagnostics((await resp.json()) as SwarmDiagnosticsSnapshot);
    setActionStatus(`Peer MCP access set to ${formatPolicyLabel(value)}.`);
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Policy update failed.', true);
  }
}

async function handleJoinScope(): Promise<void> {
  try {
    if (!isUnlocked()) throw new Error('Unlock Link configuration first.');
    const inviteToken = inputValue('swarm-join-invite');
    if (!inviteToken) throw new Error('Paste an invite token from lnk.tlbx.ai first.');
    setActionStatus('Connecting to Scope…');
    const boxName = inputValue('swarm-box-name');
    const resp = await fetch('/api/connect/v3/join', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({
        inviteToken,
        boxName: boxName || undefined,
        unlockToken: unlockedToken,
      }),
    });
    if (!resp.ok) throw new Error(await resp.text());
    const res = (await resp.json()) as { scopeName: string };
    setActionStatus(`Connected to "${res.scopeName}".`);
    const invInput = document.getElementById('swarm-join-invite') as HTMLInputElement | null;
    if (invInput) invInput.value = '';
    await refreshSwarmDiagnostics();
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Connection failed.', true);
  }
}

async function handleLeaveScope(): Promise<void> {
  try {
    if (!isUnlocked()) throw new Error('Unlock Link configuration first.');
    const scopeName = lastSnapshot?.scopeName?.trim() || 'this Scope';
    const confirmed = await showConfirm(
      `Disconnect this machine from "${scopeName}"? Remote access via lnk.tlbx.ai will stop until you enroll it again.`,
      {
        title: 'Leave Scope',
        confirmLabel: 'Leave Scope',
      },
    );
    if (!confirmed) return;

    setActionStatus('Disconnecting from Scope…');
    const resp = await fetch('/api/connect/v3/disconnect', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ unlockToken: unlockedToken }),
    });
    if (!resp.ok) throw new Error(await resp.text());
    setActionStatus('Machine disconnected from Scope.');
    await refreshSwarmDiagnostics();
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Disconnect failed.', true);
  }
}

export function bindHubSettings(): void {
  if (bound) return;
  bound = true;

  byId('btn-link-swarm')?.addEventListener('click', () => {
    openSettings();
    switchSettingsTab('link');
    void refreshSwarmDiagnostics();
  });

  byId('link-add-mobile')?.addEventListener('click', () => {
    const target = mobilePairingTarget(lastSnapshot);
    if (target) openMobilePairing(target.serverUrl, target.scopeId);
  });

  byId('btn-swarm-refresh')?.addEventListener('click', () => {
    void refreshSwarmDiagnostics();
  });

  byId('btn-swarm-unlock')?.addEventListener('click', () => {
    void handleUnlock();
  });

  byId('swarm-unlock-password')?.addEventListener('keydown', (evt) => {
    if (evt.key === 'Enter') void handleUnlock();
  });

  byId('btn-swarm-lock')?.addEventListener('click', handleLock);
  byId('btn-swarm-lock-join')?.addEventListener('click', handleLock);

  byId('swarm-peer-mcp-policy')?.addEventListener('change', (evt) => {
    const select = evt.currentTarget as HTMLSelectElement;
    void handlePolicyChange(select.value);
  });

  byId('btn-swarm-join')?.addEventListener('click', () => {
    void handleJoinScope();
  });

  byId('btn-swarm-leave')?.addEventListener('click', () => {
    void handleLeaveScope();
  });

  void refreshSwarmDiagnostics();
  window.setInterval(() => {
    void refreshSwarmDiagnostics();
  }, 15000);
}

export function renderHubSettings(): void {
  void refreshSwarmDiagnostics();
}
