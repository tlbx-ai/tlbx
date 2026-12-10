// Localhost Link v3 Swarm Diagnostics & password-gated configuration panel.
import { openSettings } from '../settings';

interface SwarmIssue {
  code: string;
  severity: string;
  message: string;
}

interface SwarmPeerDiagnostic {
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

interface SwarmDiagnosticsSnapshot {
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

let bound = false;
let unlockedToken: string | null = null;
let unlockedUntil = 0;
let lastSnapshot: SwarmDiagnosticsSnapshot | null = null;

function byId(id: string): HTMLElement | null {
  return document.getElementById(id);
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
  node.style.color = isError ? 'var(--color-danger, #ef4444)' : '';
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

function updateLockUi(enrolled: boolean): void {
  if (isRemoteLinkSession()) {
    byId('swarm-lock-gate')?.classList.add('hidden');
    byId('swarm-unlocked-config')?.classList.add('hidden');
    setActionStatus('Link configuration can only be changed locally on localhost.');
    return;
  }
  const unlocked = isUnlocked();
  byId('swarm-lock-gate')?.classList.toggle('hidden', unlocked);
  byId('swarm-unlocked-config')?.classList.toggle('hidden', !unlocked);
  byId('swarm-join-form')?.classList.toggle('hidden', !unlocked || enrolled);
  byId('swarm-enrolled-controls')?.classList.toggle('hidden', !unlocked || !enrolled);
}

function updateHeaderDot(snap: SwarmDiagnosticsSnapshot): void {
  const dot = byId('link-swarm-dot');
  if (!dot) return;
  if (!snap.enrolled) {
    dot.dataset.status = 'unknown';
  } else if (snap.signalingConnected) {
    dot.dataset.status = 'ok';
  } else {
    dot.dataset.status = 'error';
  }
}

function renderIssueItem(issue: SwarmIssue): string {
  const cls =
    issue.severity === 'error'
      ? 'hub-machine-pill-danger'
      : issue.severity === 'warning'
        ? 'hub-machine-pill-warning'
        : '';
  return `<div class="hub-machine-row"><span class="hub-machine-pill ${cls}"><strong>${escapeHtml(
    issue.severity.toUpperCase(),
  )}</strong> ${escapeHtml(issue.message)}</span></div>`;
}

function renderPeerCard(peer: SwarmPeerDiagnostic): string {
  const statusClass = peer.online ? 'hub-status-online' : 'hub-status-offline';
  const osSuffix = peer.os ? ` · ${escapeHtml(peer.os)}` : '';
  const certClass = peer.certVerified ? '' : 'hub-machine-pill-danger';
  const certLabel = peer.certVerified ? 'Verified' : 'Invalid';
  return `<article class="hub-machine-row ${statusClass}">
    <div class="hub-machine-main">
      <span class="hub-machine-indicator" aria-hidden="true"></span>
      <div class="hub-machine-identity">
        <span class="hub-machine-name">${escapeHtml(peer.name)}</span>
        <span class="hub-machine-url">${escapeHtml(peer.kind)} · ${escapeHtml(peer.nodeId.slice(0, 8))}${osSuffix}</span>
      </div>
    </div>
    <div class="hub-machine-meta">
      <span class="hub-machine-pill"><strong>Sessions</strong> ${peer.sessionCount}</span>
      <span class="hub-machine-pill ${certClass}"><strong>Cert</strong> ${certLabel}</span>
    </div>
  </article>`;
}

function renderSummary(snap: SwarmDiagnosticsSnapshot): void {
  const boxInput = document.getElementById('swarm-box-name') as HTMLInputElement | null;
  if (boxInput && !boxInput.value) {
    boxInput.value = snap.boxName ?? snap.machineName;
  }

  const identity = byId('swarm-diag-identity');
  if (identity) {
    const scopeLabel = snap.scopeName ?? snap.scopeId?.slice(0, 8) ?? '';
    const boxLabel = snap.boxName ?? snap.machineName;
    identity.textContent = snap.enrolled
      ? `${scopeLabel} · ${boxLabel} (${snap.nodeId?.slice(0, 8) ?? ''})`
      : 'Not enrolled';
  }

  const conn = byId('swarm-diag-connectivity');
  if (conn) {
    const state = snap.signalingConnected ? 'Online' : 'Offline';
    conn.textContent = snap.enrolled
      ? `${state} · Tunnels: ${snap.activeIncomingTunnels} · Epoch ${snap.epoch}`
      : '-';
  }
}

function renderDiagnostics(snap: SwarmDiagnosticsSnapshot): void {
  lastSnapshot = snap;
  updateHeaderDot(snap);
  updateLockUi(snap.enrolled);
  renderSummary(snap);

  const policy = document.getElementById('swarm-peer-mcp-policy') as HTMLSelectElement | null;
  if (policy) {
    policy.value = snap.peerMcpPolicy === 'allow_scope' ? 'allow_scope' : 'off';
  }

  const issuesEl = byId('swarm-diag-issues');
  if (issuesEl) {
    issuesEl.innerHTML = snap.issues
      .filter((i) => i.code !== 'not_enrolled')
      .map(renderIssueItem)
      .join('');
  }

  const peersEl = byId('swarm-diag-peers');
  if (peersEl) {
    peersEl.innerHTML = snap.enrolled ? snap.peers.map(renderPeerCard).join('') : '';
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
    setActionStatus(`Peer MCP policy set to ${value}.`);
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Policy update failed.', true);
  }
}

async function handleJoinScope(): Promise<void> {
  try {
    if (!isUnlocked()) throw new Error('Unlock Link configuration first.');
    setActionStatus('Joining scope...');
    const inviteToken = inputValue('swarm-join-invite');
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
    const res = (await resp.json()) as { scopeName: string; nodeId: string };
    setActionStatus(`Enrolled in "${res.scopeName}" (${res.nodeId.slice(0, 8)}).`);
    const invInput = document.getElementById('swarm-join-invite') as HTMLInputElement | null;
    if (invInput) invInput.value = '';
    await refreshSwarmDiagnostics();
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Join failed.', true);
  }
}

async function handleLeaveScope(): Promise<void> {
  try {
    if (!isUnlocked()) throw new Error('Unlock Link configuration first.');
    setActionStatus('Leaving scope...');
    const resp = await fetch('/api/connect/v3/disconnect', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ unlockToken: unlockedToken }),
    });
    if (!resp.ok) throw new Error(await resp.text());
    setActionStatus('Box removed from scope.');
    await refreshSwarmDiagnostics();
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Leave failed.', true);
  }
}

export function bindHubSettings(): void {
  if (bound) return;
  bound = true;

  byId('btn-link-swarm')?.addEventListener('click', () => {
    openSettings();
    window.setTimeout(() => {
      document.querySelector<HTMLButtonElement>('.settings-tab[data-tab="security"]')?.click();
      void refreshSwarmDiagnostics();
      byId('swarm-diagnostics-section')?.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }, 60);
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

  byId('btn-swarm-lock')?.addEventListener('click', () => {
    unlockedToken = null;
    unlockedUntil = 0;
    updateLockUi(lastSnapshot?.enrolled ?? false);
  });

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
