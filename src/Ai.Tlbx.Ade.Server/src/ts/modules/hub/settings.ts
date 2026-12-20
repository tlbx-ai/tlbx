// Localhost Link (v3) status, machines overview, and password-gated configuration tab.
import qrcode from 'qrcode-generator';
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
const DEFAULT_LINK_SERVER_URL = 'https://lnk.tlbx.ai';
const LINK_SERVER_STORAGE_KEY = 'tlbx.link.serverUrl';

function sanitizeLinkServerUrl(raw: string | null | undefined): string {
  const trimmed = raw?.trim();
  if (!trimmed) return DEFAULT_LINK_SERVER_URL;
  try {
    const parsed = new URL(trimmed);
    const isLoopback =
      parsed.hostname === 'localhost' ||
      parsed.hostname === '127.0.0.1' ||
      parsed.hostname === '[::1]';
    if (parsed.protocol !== 'https:' && !(parsed.protocol === 'http:' && isLoopback)) {
      return DEFAULT_LINK_SERVER_URL;
    }
    return parsed.origin;
  } catch {
    return DEFAULT_LINK_SERVER_URL;
  }
}

function getConfiguredLinkServerUrl(): string {
  const input = document.getElementById('swarm-server-url') as HTMLInputElement | null;
  const fromInput = input?.value.trim();
  if (fromInput) return sanitizeLinkServerUrl(fromInput);
  try {
    const saved = localStorage.getItem(LINK_SERVER_STORAGE_KEY)?.trim();
    if (saved) return sanitizeLinkServerUrl(saved);
  } catch {
    // Ignore storage errors
  }
  return DEFAULT_LINK_SERVER_URL;
}

function saveConfiguredLinkServerUrl(url: string): void {
  const clean = sanitizeLinkServerUrl(url);
  try {
    if (clean === DEFAULT_LINK_SERVER_URL) {
      localStorage.removeItem(LINK_SERVER_STORAGE_KEY);
    } else {
      localStorage.setItem(LINK_SERVER_STORAGE_KEY, clean);
    }
  } catch {
    // Ignore storage errors
  }
}

function formatServerHost(url: string): string {
  try {
    return new URL(url).host;
  } catch {
    return 'lnk.tlbx.ai';
  }
}

let unlockedToken: string | null = null;
let unlockedUntil = 0;
let lastSnapshot: SwarmDiagnosticsSnapshot | null = null;
let hostPairPollTimer: number | null = null;
let activeHostPairCode: string | null = null;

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
  setHidden('link-server-readonly', !enrolled && !isRemoteLinkSession());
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

function syncPortalLink(serverUrl: string): void {
  const safeUrl = sanitizeLinkServerUrl(serverUrl);
  const serverInput = document.getElementById('swarm-server-url') as HTMLInputElement | null;
  if (serverInput && !serverInput.value) serverInput.value = safeUrl;
  const readonlyServer = byId('link-server-readonly-value');
  if (readonlyServer) readonlyServer.textContent = safeUrl;
  const portalLink = byId('link-open-portal') as HTMLAnchorElement | null;
  if (!portalLink) return;
  portalLink.setAttribute('href', safeUrl);
  const labelNode = portalLink.firstChild;
  if (labelNode?.nodeType === Node.TEXT_NODE) {
    labelNode.textContent = `Open ${formatServerHost(safeUrl)} `;
  }
}

function renderHero(snap: SwarmDiagnosticsSnapshot, summary: LinkScopeSummary): void {
  const boxInput = document.getElementById('swarm-box-name') as HTMLInputElement | null;
  if (boxInput && !boxInput.value) {
    boxInput.value = snap.boxName ?? snap.machineName;
  }

  const effectiveServerUrl = snap.serverUrl?.trim() || getConfiguredLinkServerUrl();
  setHidden('link-add-mobile', !mobilePairingTarget(snap));
  syncPortalLink(effectiveServerUrl);

  if (!snap.enrolled) {
    setText('link-scope-title', 'Not linked');
    setHeroBadge('Disconnected', 'idle');
    setText(
      'link-hero-subtitle',
      `Connect this computer to a Scope on ${formatServerHost(effectiveServerUrl)} for encrypted remote access.`,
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
      summary.machines.length === 1 ? '1 computer' : `${summary.machines.length} computers`;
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
    if (!resp.ok) {
      updateLockUi(lastSnapshot?.enrolled ?? false);
      setActionStatus(`Could not load Link status (${resp.status}).`, true);
      return;
    }
    renderDiagnostics((await resp.json()) as SwarmDiagnosticsSnapshot);
  } catch {
    updateLockUi(lastSnapshot?.enrolled ?? false);
  }
}

async function readApiErrorMessage(resp: Response, fallback: string): Promise<string> {
  try {
    const raw = (await resp.text()).trim();
    if (!raw) return fallback;
    try {
      const parsed = JSON.parse(raw) as { detail?: string; title?: string; error?: string };
      if (parsed.detail) return parsed.detail;
      if (parsed.title) return parsed.title;
      if (parsed.error) return parsed.error;
    } catch {
      // Plain text error body
    }
    return raw;
  } catch {
    return fallback;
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
    if (!resp.ok) {
      const fallback =
        resp.status === 403
          ? 'Link setup requires a direct HTTPS connection from localhost or the same LAN segment.'
          : resp.status === 429
            ? 'Too many attempts. Try again shortly.'
            : 'Incorrect tlbx password.';
      throw new Error(await readApiErrorMessage(resp, fallback));
    }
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

function stopHostPairingPoll(): void {
  if (hostPairPollTimer !== null) {
    window.clearInterval(hostPairPollTimer);
    hostPairPollTimer = null;
  }
  activeHostPairCode = null;
}

function drawHostPairQr(canvas: HTMLCanvasElement, text: string): void {
  const code = qrcode(0, 'M');
  code.addData(text, 'Byte');
  code.make();
  const count = code.getModuleCount();
  const ctx = canvas.getContext('2d');
  if (!ctx) return;
  const scale = Math.max(3, Math.floor(320 / (count + 8)));
  canvas.width = canvas.height = (count + 8) * scale;
  ctx.fillStyle = '#fff';
  ctx.fillRect(0, 0, canvas.width, canvas.height);
  ctx.fillStyle = '#0b0f17';
  for (let row = 0; row < count; row++) {
    for (let col = 0; col < count; col++) {
      if (code.isDark(row, col)) ctx.fillRect((col + 4) * scale, (row + 4) * scale, scale, scale);
    }
  }
}

async function handleStartHostPairQr(): Promise<void> {
  try {
    if (!isUnlocked()) throw new Error('Unlock Link configuration first.');
    stopHostPairingPoll();
    const boxName = inputValue('swarm-box-name');
    const serverUrl = getConfiguredLinkServerUrl();
    saveConfiguredLinkServerUrl(serverUrl);
    setActionStatus(`Starting Connect QR session on ${formatServerHost(serverUrl)}…`);
    const resp = await fetch('/api/connect/v3/pair-start', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({
        serverUrl,
        boxName: boxName || undefined,
        unlockToken: unlockedToken,
      }),
    });
    if (!resp.ok) throw new Error(await resp.text());
    const data = (await resp.json()) as { code: string; pairUrl: string; expiresAt: number };
    activeHostPairCode = data.code;

    const stage = byId('swarm-qr-stage');
    const canvas = byId('swarm-pair-qr-canvas') as HTMLCanvasElement | null;
    const codeEl = byId('swarm-pair-code');
    const statusEl = byId('swarm-pair-status');
    if (stage) stage.hidden = false;
    if (canvas) drawHostPairQr(canvas, data.pairUrl);
    if (codeEl) codeEl.textContent = data.code;
    if (statusEl) statusEl.textContent = 'Waiting for phone or browser approval…';
    setActionStatus('');

    hostPairPollTimer = window.setInterval(() => {
      void pollHostPairOnce(stage, statusEl);
    }, 1500);
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Could not start Connect QR.', true);
  }
}

async function pollHostPairOnce(
  stage: HTMLElement | null,
  statusEl: HTMLElement | null,
): Promise<void> {
  if (!activeHostPairCode || !isUnlocked()) {
    stopHostPairingPoll();
    return;
  }
  try {
    const pollResp = await fetch('/api/connect/v3/pair-poll', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({
        code: activeHostPairCode,
        boxName: inputValue('swarm-box-name') || undefined,
        unlockToken: unlockedToken,
      }),
    });
    if (!pollResp.ok) return;
    const poll = (await pollResp.json()) as {
      status: string;
      scopeName?: string;
      message?: string;
    };
    if (poll.status === 'connected') {
      stopHostPairingPoll();
      if (stage) stage.hidden = true;
      setActionStatus(`Connected to "${poll.scopeName || 'Scope'}".`);
      await refreshSwarmDiagnostics();
    } else if (poll.status === 'expired' || poll.status === 'rejected') {
      stopHostPairingPoll();
      if (statusEl) {
        statusEl.textContent = poll.message || 'Code expired. Click Show Connect QR to refresh.';
      }
    }
  } catch {
    // Retry on next poll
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

  byId('swarm-server-url')?.addEventListener('change', (evt) => {
    const input = evt.currentTarget as HTMLInputElement;
    const url = sanitizeLinkServerUrl(input.value);
    input.value = url;
    saveConfiguredLinkServerUrl(url);
    syncPortalLink(url);
  });

  byId('btn-swarm-pair-qr')?.addEventListener('click', () => {
    void handleStartHostPairQr();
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
