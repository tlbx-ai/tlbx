// Localhost Link v3 Swarm Diagnostics & Scope Enrollment panel.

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

async function unlockLocal(): Promise<string> {
  const password = (document.getElementById('swarm-unlock-password') as HTMLInputElement | null)
    ?.value;
  if (!password) {
    throw new Error('Enter your local tlbx password to authorize this Link v3 change.');
  }
  const resp = await fetch('/api/connect/unlock', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    credentials: 'same-origin',
    body: JSON.stringify({ password }),
  });
  if (!resp.ok) {
    throw new Error('Local password confirmation failed.');
  }
  const data = (await resp.json()) as { unlockToken?: string };
  if (!data.unlockToken) throw new Error('Missing unlock token.');
  return data.unlockToken;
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
  const revokedBadge = peer.revoked
    ? '<span class="hub-machine-pill hub-machine-pill-danger">Revoked</span>'
    : '';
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
      ${revokedBadge}
    </div>
  </article>`;
}

function renderSummaryFields(snap: SwarmDiagnosticsSnapshot): void {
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
    const state = snap.signalingConnected ? 'Connected' : 'Offline';
    conn.textContent = snap.enrolled
      ? `${state} (${snap.serverUrl ?? ''}) · In: ${snap.activeIncomingTunnels} · Out: ${snap.activeOutgoingTunnels}`
      : '-';
  }

  const epoch = byId('swarm-diag-epoch');
  if (epoch) {
    epoch.textContent = snap.enrolled ? `Epoch ${snap.epoch} · Revoked: ${snap.revokedCount}` : '-';
  }
}

function renderPeersList(snap: SwarmDiagnosticsSnapshot): void {
  const peersEl = byId('swarm-diag-peers');
  if (!peersEl) return;
  if (!snap.enrolled) {
    peersEl.innerHTML = '';
    return;
  }
  peersEl.innerHTML =
    snap.peers.length === 0
      ? '<div class="hub-machine-empty">No other peers enrolled in this scope yet.</div>'
      : snap.peers.map(renderPeerCard).join('');
}

function renderDiagnostics(snap: SwarmDiagnosticsSnapshot): void {
  renderSummaryFields(snap);

  const policy = document.getElementById('swarm-peer-mcp-policy') as HTMLSelectElement | null;
  if (policy) {
    policy.value = snap.peerMcpPolicy === 'allow_scope' ? 'allow_scope' : 'off';
    policy.disabled = !snap.enrolled;
  }

  const issuesEl = byId('swarm-diag-issues');
  if (issuesEl) {
    issuesEl.innerHTML = snap.issues.map(renderIssueItem).join('');
  }

  renderPeersList(snap);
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

async function handlePolicyChange(value: string): Promise<void> {
  try {
    const resp = await fetch('/api/connect/v3/policy', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ peerMcpPolicy: value }),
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
    setActionStatus('Joining scope...');
    const unlockToken = await unlockLocal();
    const inviteToken = inputValue('swarm-join-invite');
    const boxName = inputValue('swarm-box-name');
    const resp = await fetch('/api/connect/v3/join', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ inviteToken, boxName: boxName || undefined, unlockToken }),
    });
    if (!resp.ok) throw new Error(await resp.text());
    const res = (await resp.json()) as { scopeName: string; nodeId: string };
    setActionStatus(`Enrolled in scope "${res.scopeName}" as node ${res.nodeId.slice(0, 8)}.`);
    const invInput = document.getElementById('swarm-join-invite') as HTMLInputElement | null;
    if (invInput) invInput.value = '';
    await refreshSwarmDiagnostics();
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Join failed.', true);
  }
}

async function handleCreateScope(): Promise<void> {
  try {
    setActionStatus('Creating scope...');
    const unlockToken = await unlockLocal();
    const serverUrl = inputValue('swarm-create-server') || 'https://lnk.tlbx.ai';
    const scopeName = inputValue('swarm-create-scope-name') || 'Default';
    const boxName = inputValue('swarm-box-name') || undefined;
    const resp = await fetch('/api/connect/v3/create-scope', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ serverUrl, scopeName, boxName, unlockToken }),
    });
    if (!resp.ok) throw new Error(await resp.text());
    const res = (await resp.json()) as { scopeName: string; recoveryKey: string };
    setActionStatus(
      `Scope "${res.scopeName}" created. Save this one-time Recovery Key in your password manager:`,
    );
    const box = byId('swarm-recovery-key-box');
    if (box) {
      box.textContent = res.recoveryKey;
      box.classList.remove('hidden');
    }
    await refreshSwarmDiagnostics();
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Scope creation failed.', true);
  }
}

async function handleLeaveScope(): Promise<void> {
  try {
    setActionStatus('Leaving scope...');
    const unlockToken = await unlockLocal();
    const resp = await fetch('/api/connect/v3/disconnect', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify({ unlockToken }),
    });
    if (!resp.ok) throw new Error(await resp.text());
    setActionStatus('Box removed from scope.');
    byId('swarm-recovery-key-box')?.classList.add('hidden');
    await refreshSwarmDiagnostics();
  } catch (err) {
    setActionStatus(err instanceof Error ? err.message : 'Leave failed.', true);
  }
}

export function bindHubSettings(): void {
  if (bound) return;
  bound = true;

  byId('btn-swarm-refresh')?.addEventListener('click', () => {
    void refreshSwarmDiagnostics();
  });

  byId('swarm-peer-mcp-policy')?.addEventListener('change', (evt) => {
    const select = evt.currentTarget as HTMLSelectElement;
    void handlePolicyChange(select.value);
  });

  byId('btn-swarm-join')?.addEventListener('click', () => {
    void handleJoinScope();
  });

  byId('btn-swarm-create')?.addEventListener('click', () => {
    void handleCreateScope();
  });

  byId('btn-swarm-leave')?.addEventListener('click', () => {
    void handleLeaveScope();
  });
}

export function renderHubSettings(): void {
  void refreshSwarmDiagnostics();
}
