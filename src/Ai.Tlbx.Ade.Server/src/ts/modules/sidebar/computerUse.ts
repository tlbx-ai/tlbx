import { t } from '../i18n';

/** Session-scoped approval and stop controls, including remote Link peers. */
export interface ComputerUseSessionState {
  approvalState: 'disabled' | 'unapproved' | 'pending' | 'approved';
  isExecuting: boolean;
  lastAction: string | null;
  actionCount: number;
  requestText: string | null;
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
  actionCount?: number;
  requestText?: string | null;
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
    actionCount: typeof item.actionCount === 'number' ? item.actionCount : (prev?.actionCount ?? 0),
    requestText: parseOptionalString(item.requestText),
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
  actionCount?: unknown;
  requestText?: unknown;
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
    actionCount: 0,
    requestText: null,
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
    signal: AbortSignal.timeout(15000),
    credentials: 'same-origin',
  };
  if (body) {
    init.headers = { 'Content-Type': 'application/json' };
    init.body = JSON.stringify(body);
  }
  const response = await fetch(url, init);
  if (!response.ok) throw new Error('Computer Use request failed');
  const payload = (await response.json()) as Record<string, unknown>;
  handleComputerUseWsMessage(payload);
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

const sidebarSync = new WeakMap<HTMLElement, () => void>();

export function syncSidebarComputerUse(
  list: HTMLElement,
  sessions: () => { id: string; session: { name?: string | null } }[],
): void {
  const sync = sidebarSync.get(list);
  if (sync) {
    sync();
    return;
  }
  const fallback = document.createElement('div');
  fallback.className = 'sidebar-computer-use-fallback';
  list.before(fallback);
  sidebarSync.set(
    list,
    initializeComputerUseSidebar({
      fallback,
      sessionHost: (id) =>
        list.querySelector<HTMLElement>(`.session-item[data-session-id="${CSS.escape(id)}"]`),
      sessionName: (id) => sessions().find((entry) => entry.id === id)?.session.name ?? undefined,
    }),
  );
}

export function initializeComputerUseSidebar(args: {
  fallback: HTMLElement;
  sessionHost: (id: string) => HTMLElement | null;
  sessionName?: (id: string) => string | undefined;
}): () => void {
  const rows = new Map<string, ReturnType<typeof createComputerUseRow>>();
  const sync = (): void => {
    for (const [id, row] of rows) {
      const state = getComputerUseSessionState(id);
      if (state.approvalState !== 'pending' && state.approvalState !== 'approved') {
        row.bar.remove();
        rows.delete(id);
      }
    }
    for (const [id, state] of sessionStates) {
      if (!state.originPeerNodeId && !globalEnabled) continue;
      if (state.approvalState !== 'pending' && state.approvalState !== 'approved') continue;
      let row = rows.get(id);
      if (!row) {
        row = createComputerUseRow(id);
        rows.set(id, row);
      }
      const host = args.sessionHost(id) ?? args.fallback;
      if (row.bar.parentElement !== host) host.append(row.bar);
      row.sync(args.sessionName?.(id), host === args.fallback);
    }
    args.fallback.hidden = args.fallback.children.length === 0;
  };
  window.addEventListener(CHANGED_EVENT, sync);
  sync();
  return sync;
}

// Bind every action to the session that requested it, even when another tab or peer has focus.
function createComputerUseRow(sid: string): {
  bar: HTMLElement;
  sync: (name?: string, detached?: boolean) => void;
} {
  const bar = document.createElement('div');
  bar.className = 'session-computer-use';
  for (const type of ['click', 'dblclick', 'pointerdown', 'mousedown', 'touchstart', 'keydown']) {
    bar.addEventListener(type, (event) => {
      event.stopPropagation();
    });
  }
  bar.addEventListener('dragstart', (event) => {
    event.preventDefault();
  });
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
  anyOpt.textContent = t('computerUse.monitor', 'Any monitor');
  monitorSelect.append(anyOpt);

  const protectLabel = document.createElement('label');
  protectLabel.className = 'computer-use-protect-toggle';
  protectLabel.title =
    'Block & redact password managers, banking and credential windows (default ON)';
  const protectCheckbox = document.createElement('input');
  protectCheckbox.type = 'checkbox';
  protectCheckbox.checked = true;
  const protectText = document.createElement('span');
  protectText.textContent = t('computerUse.protect', 'Protect sensitive windows');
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

  const error = document.createElement('span');
  error.className = 'computer-use-error';
  error.setAttribute('role', 'alert');
  error.hidden = true;

  const allowBtn = document.createElement('button');
  allowBtn.type = 'button';
  allowBtn.className = 'agent-view-btn agent-view-btn-primary computer-use-allow-btn';
  allowBtn.textContent = t('appServerControl.request.approveOnce', 'Allow');
  allowBtn.addEventListener('click', () => {
    void submit('approve', {
      approved: true,
      preferredMonitorIndex: monitorSelect.value === '' ? null : Number(monitorSelect.value),
      protectSensitiveWindows: protectCheckbox.checked,
    });
  });
  const denyBtn = document.createElement('button');
  denyBtn.type = 'button';
  denyBtn.className = 'agent-view-btn computer-use-deny-btn';
  denyBtn.textContent = t('appServerControl.request.decline', 'Decline');
  denyBtn.addEventListener('click', () => {
    void submit('approve', { approved: false });
  });
  const killBtn = document.createElement('button');
  killBtn.type = 'button';
  killBtn.className = 'agent-view-btn computer-use-kill-btn';
  killBtn.textContent = t('commands.stop', 'Stop');
  killBtn.addEventListener('click', () => {
    void submit('kill');
  });

  async function submit(action: 'approve' | 'kill', body?: Record<string, unknown>): Promise<void> {
    const buttons = action === 'kill' ? [killBtn] : [allowBtn, denyBtn];
    for (const button of buttons) button.disabled = true;
    error.hidden = true;
    try {
      await postComputerUseAction(
        `/api/computer/sessions/${encodeURIComponent(sid)}/${action}`,
        body,
      );
    } catch {
      error.textContent =
        action === 'kill'
          ? t('computerUse.stopFailed', 'Stop not confirmed. Retry.')
          : t('computerUse.failed', 'Request failed. Retry.');
      error.hidden = false;
    } finally {
      for (const button of buttons) button.disabled = false;
    }
  }

  actions.append(monitorSelect, protectLabel, allowBtn, denyBtn, killBtn);
  const request = document.createElement('div');
  request.className = 'computer-use-request';
  const counter = document.createElement('span');
  counter.className = 'computer-use-count';
  bar.append(dot, peerBadge, label, request, counter, actions, error);
  bar.dataset.computerUseSession = sid;

  function updateOwner(state: ComputerUseSessionState, name?: string): string {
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
    return owner;
  }

  const sync = (name?: string, detached = false): void => {
    const state = getComputerUseSessionState(sid);
    const isPending = state.approvalState === 'pending';
    const isApproved = state.approvalState === 'approved';
    bar.hidden = !isPending && !isApproved;
    if (bar.hidden) return;

    const owner = updateOwner(state, name);
    bar.dataset.state = state.approvalState;
    bar.dataset.executing = String(state.isExecuting);

    monitorSelect.hidden = !isPending;
    protectLabel.hidden = !isPending;
    allowBtn.hidden = !isPending;
    denyBtn.hidden = !isPending;
    killBtn.hidden = !isApproved;

    const details = [owner, state.lastAction];
    if (state.preferredMonitorIndex !== null)
      details.push(`Monitor ${state.preferredMonitorIndex}`);
    if (!state.protectSensitiveWindows)
      details.push(t('computerUse.unprotected', 'Protection off'));
    if (isPending) ensureMonitorsLoaded();
    const title = detached ? owner : 'Computer Use';
    label.textContent = isPending ? 'Computer Use' : title;
    label.title = details.filter(Boolean).join(' · ');
    request.hidden = !isPending;
    request.textContent = isPending
      ? [
          detached ? owner : '',
          t('computerUse.request', 'Allow desktop access for this session?'),
          state.requestText,
        ]
          .filter(Boolean)
          .join(' · ')
      : '';
    counter.hidden = !isApproved;
    counter.textContent = state.actionCount.toLocaleString(document.documentElement?.lang || undefined);
    counter.title =
      t('computerUse.count', 'Actions since session start') + ' · ' + counter.textContent;
    counter.setAttribute('aria-label', counter.title);
    killBtn.setAttribute('aria-label', `Stop Computer Use · ${owner}`);
  };

  return { bar, sync };
}
