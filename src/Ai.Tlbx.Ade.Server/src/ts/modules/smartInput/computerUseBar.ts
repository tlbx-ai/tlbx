/**
 * Computer Use per-session approval banner & live kill switch above the prompt box.
 * Driven by `/ws/state` (`computer-use-snapshot`, `computer-use-state`) with REST fallback.
 */

export interface ComputerUseSessionState {
  approvalState: 'disabled' | 'unapproved' | 'pending' | 'approved';
  isExecuting: boolean;
  lastAction: string | null;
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
  items?: unknown[];
}

export function handleComputerUseWsMessage(data: {
  type?: string;
  globalEnabled?: unknown;
  sessionId?: unknown;
  approvalState?: unknown;
  isExecuting?: unknown;
  lastAction?: unknown;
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
      sessionStates.set(sid, {
        approvalState: normalizeApprovalState(item.approvalState),
        isExecuting: Boolean(item.isExecuting),
        lastAction: typeof item.lastAction === 'string' ? item.lastAction : null,
      });
    }
    dispatchChanged();
    return;
  }

  if (data.type === 'computer-use-state') {
    globalEnabled = Boolean(data.globalEnabled);
    const sid = typeof data.sessionId === 'string' ? data.sessionId : '';
    if (sid) {
      sessionStates.set(sid, {
        approvalState: normalizeApprovalState(data.approvalState),
        isExecuting: Boolean(data.isExecuting),
        lastAction: typeof data.lastAction === 'string' ? data.lastAction : null,
      });
    } else if (!globalEnabled) {
      for (const key of sessionStates.keys()) {
        sessionStates.set(key, {
          approvalState: 'disabled',
          isExecuting: false,
          lastAction: null,
        });
      }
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

export function getComputerUseSessionState(sessionId: string | null): ComputerUseSessionState {
  if (!globalEnabled || !sessionId) {
    return { approvalState: 'disabled', isExecuting: false, lastAction: null };
  }
  return (
    sessionStates.get(sessionId) ?? {
      approvalState: 'unapproved',
      isExecuting: false,
      lastAction: null,
    }
  );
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

export function initializeComputerUseBar(args: {
  host: HTMLElement;
  activeSession: () => string | null;
}): () => void {
  const bar = document.createElement('div');
  bar.className = 'smart-input-computer-use-bar';
  bar.hidden = true;
  bar.setAttribute('role', 'region');
  bar.setAttribute('aria-label', 'Computer Use control');

  const dot = document.createElement('span');
  dot.className = 'computer-use-status-dot';

  const label = document.createElement('span');
  label.className = 'computer-use-status-label';
  label.setAttribute('role', 'status');

  const actions = document.createElement('div');
  actions.className = 'computer-use-bar-actions';

  const allowBtn = document.createElement('button');
  allowBtn.type = 'button';
  allowBtn.className = 'agent-view-btn agent-view-btn-primary computer-use-allow-btn';
  allowBtn.textContent = 'Allow for session';
  allowBtn.addEventListener('click', () => {
    const sid = args.activeSession();
    if (!sid) return;
    allowBtn.disabled = true;
    void postComputerUseAction(`/api/computer/sessions/${encodeURIComponent(sid)}/approve`, {
      approved: true,
    }).finally(() => {
      allowBtn.disabled = false;
    });
  });

  const denyBtn = document.createElement('button');
  denyBtn.type = 'button';
  denyBtn.className = 'agent-view-btn computer-use-deny-btn';
  denyBtn.textContent = 'Deny';
  denyBtn.addEventListener('click', () => {
    const sid = args.activeSession();
    if (!sid) return;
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
  killBtn.textContent = 'STOP / Kill';
  killBtn.addEventListener('click', () => {
    const sid = args.activeSession();
    if (!sid) return;
    killBtn.disabled = true;
    void postComputerUseAction(`/api/computer/sessions/${encodeURIComponent(sid)}/kill`).finally(
      () => {
        killBtn.disabled = false;
      },
    );
  });

  actions.append(allowBtn, denyBtn, killBtn);
  bar.append(dot, label, actions);
  args.host.prepend(bar);

  const sync = (): void => {
    const sid = args.activeSession();
    const state = getComputerUseSessionState(sid);
    const isPending = state.approvalState === 'pending';
    const isApproved = state.approvalState === 'approved';
    bar.hidden = !isPending && !isApproved;
    if (bar.hidden) return;

    bar.dataset.state = state.approvalState;
    bar.dataset.executing = String(state.isExecuting);

    allowBtn.hidden = !isPending;
    denyBtn.hidden = !isPending;
    killBtn.hidden = !isApproved;

    if (isPending) {
      label.textContent =
        'Computer Use approval required: this agent wants desktop screen & input access for this session.';
    } else {
      const suffix = state.lastAction ? ` · ${state.lastAction}` : '';
      label.textContent = state.isExecuting
        ? `Computer Use executing${suffix}`
        : `Computer Use active for this session${suffix}`;
    }
  };

  window.addEventListener(CHANGED_EVENT, sync);
  sync();
  return sync;
}
