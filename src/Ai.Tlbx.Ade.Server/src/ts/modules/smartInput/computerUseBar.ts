/**
 * Computer Use per-session approval banner & live kill switch above the prompt box.
 * Driven by `/ws/state` (`computer-use-snapshot`, `computer-use-state`).
 * Supports stacking multiple local and Link v3 swarm-wide peer bars simultaneously.
 */

export interface ComputerUseSessionState {
  approvalState: 'disabled' | 'unapproved' | 'pending' | 'approved';
  isExecuting: boolean;
  lastAction: string | null;
  preferredMonitorIndex: number | null;
  protectSensitiveWindows: boolean;
  originPeerName: string | null;
  originPeerNodeId: string | null;
  originPeerPlatform: string | null;
  remoteSessionId: string | null;
  sessionLabel: string | null;
}

interface ComputerMonitorOption {
  index: number;
  name?: string;
  isPrimary?: boolean;
  bounds?: { width?: number; height?: number };
}

const sessionStates = new Map<string, ComputerUseSessionState>();
let globalEnabled = false;
const CHANGED_EVENT = 'tlbx:computer-use-state-changed';

function dispatchChanged(): void {
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function') {
    window.dispatchEvent(new CustomEvent(CHANGED_EVENT));
  }
}

export interface ComputerUseWsMessage {
  type: 'computer-use-snapshot' | 'computer-use-state';
  globalEnabled?: boolean;
  sessionId?: string;
  approvalState?: string;
  isExecuting?: boolean;
  lastAction?: string | null;
  preferredMonitorIndex?: number | null;
  protectSensitiveWindows?: boolean;
  originPeerName?: string | null;
  originPeerNodeId?: string | null;
  originPeerPlatform?: string | null;
  remoteSessionId?: string | null;
  sessionLabel?: string | null;
  items?: unknown[];
}

function parseMonitorIndex(value: unknown): number | null {
  return typeof value === 'number' && Number.isInteger(value) && value >= 0 ? value : null;
}

function parseOptionalString(value: unknown): string | null {
  return typeof value === 'string' && value.trim().length > 0 ? value.trim() : null;
}

function pickOptionalString(value: unknown, fallback?: string | null): string | null {
  return parseOptionalString(value) ?? fallback ?? null;
}

function parseComputerUseStateRecord(
  item: Record<string, unknown>,
  prev?: ComputerUseSessionState,
): ComputerUseSessionState {
  return {
    approvalState: normalizeApprovalState(item.approvalState),
    isExecuting: Boolean(item.isExecuting),
    lastAction: typeof item.lastAction === 'string' ? item.lastAction : null,
    preferredMonitorIndex: parseMonitorIndex(item.preferredMonitorIndex),
    protectSensitiveWindows: item.protectSensitiveWindows !== false,
    originPeerName: pickOptionalString(item.originPeerName, prev?.originPeerName),
    originPeerNodeId: pickOptionalString(item.originPeerNodeId, prev?.originPeerNodeId),
    originPeerPlatform: pickOptionalString(item.originPeerPlatform, prev?.originPeerPlatform),
    remoteSessionId: pickOptionalString(item.remoteSessionId, prev?.remoteSessionId),
    sessionLabel: pickOptionalString(item.sessionLabel, prev?.sessionLabel),
  };
}

function disableLocalComputerUseSessions(): void {
  for (const [key, existing] of sessionStates.entries()) {
    // Never wipe remote peer Computer Use bars when local Computer Use is toggled off.
    if (existing.originPeerNodeId) continue;
    sessionStates.set(key, {
      ...existing,
      approvalState: 'disabled',
      isExecuting: false,
      lastAction: null,
      preferredMonitorIndex: null,
      protectSensitiveWindows: true,
    });
  }
}

export function handleComputerUseWsMessage(data: {
  type?: string;
  globalEnabled?: unknown;
  sessionId?: unknown;
  approvalState?: unknown;
  isExecuting?: unknown;
  lastAction?: unknown;
  preferredMonitorIndex?: unknown;
  protectSensitiveWindows?: unknown;
  originPeerName?: unknown;
  originPeerNodeId?: unknown;
  originPeerPlatform?: unknown;
  remoteSessionId?: unknown;
  sessionLabel?: unknown;
  items?: unknown;
}): void {
  if (data.type === 'computer-use-snapshot') {
    globalEnabled = Boolean(data.globalEnabled);
    sessionStates.clear();
    const list = Array.isArray(data.items) ? data.items : [];
    for (const raw of list) {
      if (!raw || typeof raw !== 'object') continue;
      const item = raw as Record<string, unknown>;
      const sid = typeof item.sessionId === 'string' ? item.sessionId : '';
      if (!sid) continue;
      sessionStates.set(sid, parseComputerUseStateRecord(item));
    }
    dispatchChanged();
    return;
  }

  if (data.type === 'computer-use-state') {
    const isRemote = parseOptionalString(data.originPeerNodeId) !== null;
    if (!isRemote) {
      globalEnabled = Boolean(data.globalEnabled);
    }
    const sid = typeof data.sessionId === 'string' ? data.sessionId : '';
    if (sid) {
      sessionStates.set(sid, parseComputerUseStateRecord(data, sessionStates.get(sid)));
    } else if (!isRemote && !globalEnabled) {
      disableLocalComputerUseSessions();
    }
    dispatchChanged();
  }
}

function normalizeApprovalState(value: unknown): ComputerUseSessionState['approvalState'] {
  if (
    value === 'approved' ||
    value === 'pending' ||
    value === 'unapproved' ||
    value === 'disabled'
  ) {
    return value;
  }
  return 'unapproved';
}

function emptyState(
  approvalState: ComputerUseSessionState['approvalState'],
): ComputerUseSessionState {
  return {
    approvalState,
    isExecuting: false,
    lastAction: null,
    preferredMonitorIndex: null,
    protectSensitiveWindows: true,
    originPeerName: null,
    originPeerNodeId: null,
    originPeerPlatform: null,
    remoteSessionId: null,
    sessionLabel: null,
  };
}

export function getComputerUseSessionState(sessionId: string | null): ComputerUseSessionState {
  if (!sessionId) {
    return emptyState('disabled');
  }
  const existing = sessionStates.get(sessionId);
  if (existing?.originPeerNodeId) {
    return existing;
  }
  if (!globalEnabled) {
    return emptyState('disabled');
  }
  return existing ?? emptyState('unapproved');
}

async function postComputerUseAction(url: string, body?: Record<string, unknown>): Promise<void> {
  const init: RequestInit = {
    method: 'POST',
    credentials: 'same-origin',
  };
  if (body) {
    init.headers = { 'Content-Type': 'application/json' };
    init.body = JSON.stringify(body);
  }
  const response = await fetch(url, init);
  if (response.ok) {
    const payload = (await response.json()) as Record<string, unknown>;
    handleComputerUseWsMessage(payload);
  }
}

async function fetchMonitors(sessionId: string): Promise<ComputerMonitorOption[]> {
  if (typeof fetch !== 'function') return [];
  try {
    const res = await fetch(`/api/computer/status?sessionId=${encodeURIComponent(sessionId)}`, {
      credentials: 'same-origin',
    });
    if (!res.ok) return [];
    const data = (await res.json()) as { monitors?: ComputerMonitorOption[] };
    return Array.isArray(data.monitors) ? data.monitors : [];
  } catch {
    return [];
  }
}

export function reconcileComputerUseSessions(
  validIds: ReadonlySet<string>,
  sessionsChanged: boolean,
): void {
  if (!sessionStates.size) return;
  const before = sessionStates.size;
  for (const [id, state] of sessionStates.entries()) {
    // Remote peer Computer Use entries may belong to collapsed peers not in the expanded session list;
    // their lifecycle is driven by server-side computer-use-snapshot broadcasts.
    if (state.originPeerNodeId) continue;
    if (!validIds.has(id)) sessionStates.delete(id);
  }
  if (sessionsChanged || sessionStates.size !== before) dispatchChanged();
}

export function initializeComputerUseBar(args: {
  host: HTMLElement;
  activeSession: () => string | null;
  sessionName?: (id: string) => string | undefined;
  onVisibilityChange?: (visible: boolean) => void;
}): () => void {
  let shown = false;
  const stack = document.createElement('div');
  stack.className = 'smart-input-computer-use-stack';
  stack.hidden = true;
  args.host.prepend(stack);

  const rows = new Map<string, ReturnType<typeof createComputerUseRow>>();
  const sync = (): void => {
    const active = args.activeSession();
    const visible = new Set<string>();
    if (active) visible.add(active);
    for (const [id, state] of sessionStates) {
      const isRemote = Boolean(state.originPeerNodeId);
      if (!isRemote && !globalEnabled) continue;
      if (state.approvalState === 'pending' || state.approvalState === 'approved') {
        visible.add(id);
      }
    }
    for (const [id, row] of rows) {
      if (!visible.has(id)) {
        row.bar.remove();
        rows.delete(id);
      }
    }

    // Order stacked bars deterministically: pending approvals first, then active/approved.
    const orderedIds = Array.from(visible).sort((a, b) => {
      const sa = getComputerUseSessionState(a);
      const sb = getComputerUseSessionState(b);
      const pa = sa.approvalState === 'pending' ? 0 : 1;
      const pb = sb.approvalState === 'pending' ? 0 : 1;
      if (pa !== pb) return pa - pb;
      return a.localeCompare(b);
    });

    let anyVisible = false;
    for (const id of orderedIds) {
      let row = rows.get(id);
      if (!row) {
        row = createComputerUseRow(id);
        rows.set(id, row);
      }
      stack.append(row.bar);
      row.sync(args.sessionName?.(id));
      anyVisible ||= !row.bar.hidden;
    }
    stack.hidden = !anyVisible;
    if (shown !== anyVisible) {
      shown = anyVisible;
      args.onVisibilityChange?.(shown);
    }
  };
  window.addEventListener(CHANGED_EVENT, sync);
  sync();
  return sync;
}

// Bind every action to the session that requested it, even when another tab or peer has focus.
function createComputerUseRow(sid: string): { bar: HTMLElement; sync: (name?: string) => void } {
  const bar = document.createElement('div');
  bar.className = 'smart-input-computer-use-bar';
  bar.hidden = true;
  bar.setAttribute('role', 'region');
  bar.setAttribute('aria-label', 'Computer Use control');

  const dot = document.createElement('span');
  dot.className = 'computer-use-status-dot';

  const peerBadge = document.createElement('span');
  peerBadge.className = 'computer-use-peer-badge';
  peerBadge.hidden = true;

  const label = document.createElement('span');
  label.className = 'computer-use-status-label';
  label.setAttribute('role', 'status');

  const actions = document.createElement('div');
  actions.className = 'computer-use-bar-actions';

  const monitorSelect = document.createElement('select');
  monitorSelect.className = 'computer-use-monitor-select';
  monitorSelect.setAttribute('aria-label', 'Preferred monitor for write actions');
  const anyOpt = document.createElement('option');
  anyOpt.value = '';
  anyOpt.textContent = 'Monitor: Any';
  monitorSelect.append(anyOpt);

  const protectLabel = document.createElement('label');
  protectLabel.className = 'computer-use-protect-toggle';
  protectLabel.title =
    'Block & redact password managers, banking and credential windows (default ON)';
  const protectCheckbox = document.createElement('input');
  protectCheckbox.type = 'checkbox';
  protectCheckbox.checked = true;
  const protectText = document.createElement('span');
  protectText.textContent = 'Protect sensitive';
  protectLabel.append(protectCheckbox, protectText);

  let monitorsLoaded = false;
  const ensureMonitorsLoaded = (): void => {
    if (monitorsLoaded) return;
    monitorsLoaded = true;
    void fetchMonitors(sid).then((monitors) => {
      if (monitors.length === 0) return;
      for (const mon of monitors) {
        const opt = document.createElement('option');
        opt.value = String(mon.index);
        const dims =
          mon.bounds?.width && mon.bounds.height
            ? ` (${mon.bounds.width}×${mon.bounds.height})`
            : '';
        const star = mon.isPrimary ? ' ★' : '';
        opt.textContent = `Monitor ${mon.index}${dims}${star}`;
        monitorSelect.append(opt);
      }
    });
  };

  const allowBtn = document.createElement('button');
  allowBtn.type = 'button';
  allowBtn.className = 'agent-view-btn agent-view-btn-primary computer-use-allow-btn';
  allowBtn.textContent = 'Allow for session';
  allowBtn.addEventListener('click', () => {
    const rawMon = monitorSelect.value;
    const preferredMonitorIndex = rawMon !== '' ? Number.parseInt(rawMon, 10) : null;
    allowBtn.disabled = true;
    void postComputerUseAction(`/api/computer/sessions/${encodeURIComponent(sid)}/approve`, {
      approved: true,
      preferredMonitorIndex: Number.isInteger(preferredMonitorIndex) ? preferredMonitorIndex : null,
      protectSensitiveWindows: protectCheckbox.checked,
    }).finally(() => {
      allowBtn.disabled = false;
    });
  });

  const denyBtn = document.createElement('button');
  denyBtn.type = 'button';
  denyBtn.className = 'agent-view-btn computer-use-deny-btn';
  denyBtn.textContent = 'Deny';
  denyBtn.addEventListener('click', () => {
    denyBtn.disabled = true;
    void postComputerUseAction(`/api/computer/sessions/${encodeURIComponent(sid)}/approve`, {
      approved: false,
    }).finally(() => {
      denyBtn.disabled = false;
    });
  });

  const killBtn = document.createElement('button');
  killBtn.type = 'button';
  killBtn.className = 'agent-view-btn computer-use-kill-btn';
  killBtn.textContent = 'STOP / Kill (Ctrl+Alt+Esc)';
  killBtn.addEventListener('click', () => {
    killBtn.disabled = true;
    void postComputerUseAction(`/api/computer/sessions/${encodeURIComponent(sid)}/kill`).finally(
      () => {
        killBtn.disabled = false;
      },
    );
  });

  actions.append(monitorSelect, protectLabel, allowBtn, denyBtn, killBtn);
  bar.append(dot, peerBadge, label, actions);
  bar.dataset.computerUseSession = sid;

  const sync = (name?: string): void => {
    const state = getComputerUseSessionState(sid);
    const isPending = state.approvalState === 'pending';
    const isApproved = state.approvalState === 'approved';
    bar.hidden = !isPending && !isApproved;
    if (bar.hidden) return;

    const resolvedName = name || state.sessionLabel || undefined;
    const displayId = state.remoteSessionId ?? sid;
    const owner = resolvedName ? `${resolvedName} (${displayId})` : displayId;
    if (state.originPeerName) {
      peerBadge.hidden = false;
      peerBadge.textContent = state.originPeerPlatform
        ? `${state.originPeerName} · ${state.originPeerPlatform}`
        : state.originPeerName;
      bar.dataset.originPeer = state.originPeerName;
    } else {
      peerBadge.hidden = true;
      peerBadge.textContent = '';
      delete bar.dataset.originPeer;
    }

    const ariaHost = state.originPeerName ? `${state.originPeerName} · ` : '';
    bar.setAttribute('aria-label', `Computer Use · ${ariaHost}${owner}`);
    bar.dataset.state = state.approvalState;
    bar.dataset.executing = String(state.isExecuting);

    monitorSelect.hidden = !isPending;
    protectLabel.hidden = !isPending;
    allowBtn.hidden = !isPending;
    denyBtn.hidden = !isPending;
    killBtn.hidden = !isApproved;

    if (isPending) {
      ensureMonitorsLoaded();
      label.textContent = `Computer Use approval required · ${owner}`;
    } else {
      const parts: string[] = [
        state.isExecuting ? 'Computer Use executing' : 'Computer Use active',
        owner,
      ];
      if (state.preferredMonitorIndex !== null) {
        parts.push(`Monitor ${state.preferredMonitorIndex}`);
      }
      if (!state.protectSensitiveWindows) {
        parts.push('Sensitive filter OFF');
      }
      if (state.lastAction) {
        parts.push(state.lastAction);
      }
      label.textContent = parts.join(' · ');
    }
    label.title = label.textContent;
  };

  return { bar, sync };
}
