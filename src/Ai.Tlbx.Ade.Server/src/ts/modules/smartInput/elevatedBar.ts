/**
 * Elevated / Sudo execution approval bar & read-only script snapshot viewer.
 * Driven by `/ws/state` (`elevated-snapshot`, `elevated-state`).
 * Supports stacking multiple local and Link v3 swarm-wide requests simultaneously.
 */

export interface ElevatedRequestItem {
  requestId: string;
  sessionId: string;
  sessionLabel: string | null;
  purpose: string;
  state: 'pending' | 'running';
  requiresPassword: boolean;
  hostPrivilegeLabel: string;
  platform: string;
  executable: string;
  args: string[];
  workingDirectory: string | null;
  hasScript: boolean;
  scriptFileName: string | null;
  scriptSha256: string | null;
  scriptLineCount: number;
  scriptByteLength: number;
  timeoutSeconds: number;
  createdAt: string | null;
  startedAt: string | null;
  originPeerName: string | null;
  originPeerNodeId: string | null;
  originPeerPlatform: string | null;
}

interface ApprovalControls {
  root: HTMLElement;
  input: HTMLInputElement;
  remember: HTMLInputElement;
  error: HTMLElement;
}

interface ElevatedScriptResponse {
  requestId: string;
  fileName: string;
  sha256: string;
  content: string;
  lineCount: number;
  byteLength: number;
  language: string;
}

const activeRequests = new Map<string, ElevatedRequestItem>();
const expandedRequestKeys = new Set<string>();
/** Kept across re-renders so a peer update never discards a half-typed password. */
const approvalControls = new Map<string, ApprovalControls>();
const CHANGED_EVENT = 'tlbx:elevated-state-changed';

function dispatchChanged(): void {
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function') {
    window.dispatchEvent(new CustomEvent(CHANGED_EVENT));
  }
}

function itemKey(item: Pick<ElevatedRequestItem, 'originPeerNodeId' | 'requestId'>): string {
  return `${item.originPeerNodeId ?? 'local'}:${item.requestId}`;
}

function parseOptionalString(value: unknown): string | null {
  return typeof value === 'string' && value.trim().length > 0 ? value.trim() : null;
}

function parseElevatedItem(raw: Record<string, unknown>): ElevatedRequestItem | null {
  const requestId = parseOptionalString(raw.requestId);
  if (!requestId) return null;
  const rawArgs = Array.isArray(raw.args)
    ? raw.args.filter((a): a is string => typeof a === 'string')
    : [];
  return {
    requestId,
    sessionId: parseOptionalString(raw.sessionId) ?? 'ad-hoc',
    sessionLabel: parseOptionalString(raw.sessionLabel),
    purpose: parseOptionalString(raw.purpose) ?? '',
    state: raw.state === 'running' ? 'running' : 'pending',
    requiresPassword: raw.requiresPassword === true,
    hostPrivilegeLabel: parseOptionalString(raw.hostPrivilegeLabel) ?? 'elevated',
    platform: parseOptionalString(raw.platform) ?? '',
    executable: parseOptionalString(raw.executable) ?? '',
    args: rawArgs,
    workingDirectory: parseOptionalString(raw.workingDirectory),
    hasScript: Boolean(raw.hasScript),
    scriptFileName: parseOptionalString(raw.scriptFileName),
    scriptSha256: parseOptionalString(raw.scriptSha256),
    scriptLineCount: typeof raw.scriptLineCount === 'number' ? raw.scriptLineCount : 0,
    scriptByteLength: typeof raw.scriptByteLength === 'number' ? raw.scriptByteLength : 0,
    timeoutSeconds: typeof raw.timeoutSeconds === 'number' ? raw.timeoutSeconds : 60,
    createdAt: parseOptionalString(raw.createdAt),
    startedAt: parseOptionalString(raw.startedAt),
    originPeerName: parseOptionalString(raw.originPeerName),
    originPeerNodeId: parseOptionalString(raw.originPeerNodeId),
    originPeerPlatform: parseOptionalString(raw.originPeerPlatform),
  };
}

export interface ElevatedWsMessage {
  type: 'elevated-snapshot' | 'elevated-state';
  requestId?: unknown;
  removed?: unknown;
  originPeerNodeId?: unknown;
  item?: unknown;
  items?: unknown;
}

function applyElevatedSnapshot(items: unknown): void {
  activeRequests.clear();
  if (Array.isArray(items)) {
    for (const raw of items) {
      if (!raw || typeof raw !== 'object') continue;
      const parsed = parseElevatedItem(raw as Record<string, unknown>);
      if (parsed) activeRequests.set(itemKey(parsed), parsed);
    }
  }
  for (const key of Array.from(expandedRequestKeys)) {
    if (!activeRequests.has(key)) expandedRequestKeys.delete(key);
  }
  for (const key of Array.from(approvalControls.keys())) {
    if (activeRequests.get(key)?.state !== 'pending') approvalControls.delete(key);
  }
  dispatchChanged();
}

function applyElevatedState(data: {
  requestId?: unknown;
  removed?: unknown;
  originPeerNodeId?: unknown;
  item?: unknown;
}): void {
  const peerId = parseOptionalString(data.originPeerNodeId);
  const reqId = parseOptionalString(data.requestId);
  if (data.removed && reqId) {
    const key = `${peerId ?? 'local'}:${reqId}`;
    activeRequests.delete(key);
    expandedRequestKeys.delete(key);
    approvalControls.delete(key);
    dispatchChanged();
    return;
  }
  if (data.item && typeof data.item === 'object') {
    const parsed = parseElevatedItem(data.item as Record<string, unknown>);
    if (parsed) {
      activeRequests.set(itemKey(parsed), parsed);
      dispatchChanged();
    }
  }
}

export function handleElevatedWsMessage(data: {
  type?: string | undefined;
  requestId?: unknown;
  removed?: unknown;
  originPeerNodeId?: unknown;
  item?: unknown;
  items?: unknown;
}): void {
  if (data.type === 'elevated-snapshot') {
    applyElevatedSnapshot(data.items);
  } else if (data.type === 'elevated-state') {
    applyElevatedState(data);
  }
}

export function tryHandleElevatedWsMessage(data: {
  type?: string | undefined;
  requestId?: unknown;
  removed?: unknown;
  originPeerNodeId?: unknown;
  item?: unknown;
  items?: unknown;
}): boolean {
  if (data.type !== 'elevated-snapshot' && data.type !== 'elevated-state') return false;
  handleElevatedWsMessage(data);
  return true;
}

export function getActiveElevatedRequests(): ElevatedRequestItem[] {
  return Array.from(activeRequests.values());
}

export function clearElevatedRequestsForTest(): void {
  activeRequests.clear();
  expandedRequestKeys.clear();
  approvalControls.clear();
}

function buildElevatedApiUrl(item: ElevatedRequestItem, suffix: string): string {
  const encodedId = encodeURIComponent(item.requestId);
  if (item.originPeerNodeId) {
    const encodedPeer = encodeURIComponent(item.originPeerNodeId);
    return `/api/connect/v3/peer-proxy/${encodedPeer}/api/elevated/${encodedId}${suffix}`;
  }
  return `/api/elevated/${encodedId}${suffix}`;
}

async function postElevatedAction(
  item: ElevatedRequestItem,
  action: 'deny' | 'kill',
  body?: Record<string, unknown>,
): Promise<boolean> {
  const init: RequestInit = {
    method: 'POST',
    credentials: 'same-origin',
  };
  if (body) {
    init.headers = { 'Content-Type': 'application/json' };
    init.body = JSON.stringify(body);
  }
  const response = await fetch(buildElevatedApiUrl(item, `/${action}`), init);
  return response.ok;
}

function createApprovalControls(item: ElevatedRequestItem): ApprovalControls {
  const root = document.createElement('div');
  root.className = 'elevated-bar-password';

  const input = document.createElement('input');
  input.type = 'password';
  input.className = 'elevated-bar-reason-input';
  input.autocomplete = 'off';
  input.placeholder = `sudo password on ${item.originPeerName ?? 'this machine'} (leave empty if none is needed)`;
  input.setAttribute('aria-label', input.placeholder);
  input.addEventListener('keydown', (event) => {
    event.stopPropagation();
  });

  const rememberLabel = document.createElement('label');
  rememberLabel.className = 'elevated-bar-remember';
  const remember = document.createElement('input');
  remember.type = 'checkbox';
  rememberLabel.append(remember, 'Store in secret store');

  const error = document.createElement('div');
  error.className = 'secret-prompt-error';
  error.setAttribute('role', 'alert');
  error.hidden = true;

  root.append(input, rememberLabel, error);
  return { root, input, remember, error };
}

function syncApprovalControls(controls: ApprovalControls, item: ElevatedRequestItem): void {
  controls.input.hidden = !item.requiresPassword;
  const rememberLabel = controls.remember.parentElement;
  if (rememberLabel) rememberLabel.hidden = !item.requiresPassword;
  controls.root.hidden = !item.requiresPassword && controls.error.hidden;
}

function bindApproval(
  item: ElevatedRequestItem,
  controls: ApprovalControls,
  button: HTMLButtonElement,
  onApproved?: () => void,
): void {
  const approve = async (): Promise<void> => {
    button.disabled = true;
    controls.error.hidden = true;
    try {
      const response = await fetch(buildElevatedApiUrl(item, '/approve'), {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          sudoPassword: controls.input.value || null,
          rememberSudoPassword: controls.remember.checked,
        }),
      });
      controls.input.value = '';
      if (response.ok) {
        onApproved?.();
        return;
      }
      const body = (await response.json().catch(() => null)) as { error?: string } | null;
      throw new Error(body?.error ?? `HTTP ${response.status}`);
    } catch (err) {
      controls.error.textContent = err instanceof Error ? err.message : String(err);
      controls.error.hidden = false;
      controls.root.hidden = false;
      button.disabled = false;
      dispatchChanged();
    }
  };

  button.addEventListener('click', () => {
    void approve();
  });
  controls.input.onkeydown = (event) => {
    if (event.key !== 'Enter' || event.isComposing || button.disabled) return;
    event.preventDefault();
    void approve();
  };
}

function formatCommandLine(executable: string, args: string[]): string {
  const quoteArg = (arg: string): string => {
    if (arg.length === 0) return '""';
    if (!/[\s"'`\\]/.test(arg)) return arg;
    return `"${arg.replace(/\\/g, '\\\\').replace(/"/g, '\\"')}"`;
  };
  return [executable, ...args.map(quoteArg)].filter(Boolean).join(' ');
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  return `${(bytes / 1024).toFixed(1)} KB`;
}

function openScriptSnapshotModal(item: ElevatedRequestItem, onDecisionDone: () => void): void {
  const existing = document.getElementById('tlbx-elevated-script-modal');
  if (existing) existing.remove();

  const overlay = document.createElement('div');
  overlay.id = 'tlbx-elevated-script-modal';
  overlay.className = 'elevated-script-modal-backdrop';

  const dialog = document.createElement('div');
  dialog.className = 'elevated-script-modal';
  dialog.setAttribute('role', 'dialog');
  dialog.setAttribute('aria-modal', 'true');

  const header = document.createElement('div');
  header.className = 'elevated-script-modal-header';

  const titleWrap = document.createElement('div');
  titleWrap.className = 'elevated-script-modal-title-wrap';
  const titleEl = document.createElement('div');
  titleEl.className = 'elevated-script-modal-title';
  titleEl.textContent = item.scriptFileName ?? 'Elevated script snapshot';
  const metaEl = document.createElement('div');
  metaEl.className = 'elevated-script-modal-meta';
  const hostLabel = item.originPeerName
    ? `${item.originPeerName} · ${item.hostPrivilegeLabel}`
    : `Local · ${item.hostPrivilegeLabel}`;
  metaEl.textContent = `${hostLabel} · SHA-256 ${item.scriptSha256?.slice(0, 16) ?? ''}… · Read-only immutable snapshot`;
  titleWrap.append(titleEl, metaEl);

  const closeBtn = document.createElement('button');
  closeBtn.type = 'button';
  closeBtn.className = 'elevated-bar-btn elevated-bar-btn-subtle';
  closeBtn.textContent = 'Close';
  closeBtn.addEventListener('click', () => {
    overlay.remove();
  });

  header.append(titleWrap, closeBtn);

  const purposeBanner = document.createElement('div');
  purposeBanner.className = 'elevated-script-modal-purpose';
  purposeBanner.textContent = `Purpose: ${item.purpose}`;

  const body = document.createElement('div');
  body.className = 'elevated-script-modal-body';
  body.textContent = 'Loading immutable script snapshot…';

  const footer = document.createElement('div');
  footer.className = 'elevated-script-modal-footer';

  const copyBtn = document.createElement('button');
  copyBtn.type = 'button';
  copyBtn.className = 'elevated-bar-btn elevated-bar-btn-subtle';
  copyBtn.textContent = 'Copy';
  copyBtn.disabled = true;

  const actionsRight = document.createElement('div');
  actionsRight.className = 'elevated-script-modal-actions';

  if (item.state === 'pending') {
    const denyBtn = document.createElement('button');
    denyBtn.type = 'button';
    denyBtn.className = 'elevated-bar-btn elevated-bar-btn-deny';
    denyBtn.textContent = 'Deny';
    denyBtn.addEventListener('click', () => {
      denyBtn.disabled = true;
      void postElevatedAction(item, 'deny').finally(() => {
        overlay.remove();
        onDecisionDone();
      });
    });

    const approveBtn = document.createElement('button');
    approveBtn.type = 'button';
    approveBtn.className = 'elevated-bar-btn elevated-bar-btn-approve';
    approveBtn.textContent = `Approve & Run (${item.hostPrivilegeLabel})`;
    const controls = createApprovalControls(item);
    syncApprovalControls(controls, item);
    bindApproval(item, controls, approveBtn, () => {
      overlay.remove();
      onDecisionDone();
    });

    actionsRight.append(controls.root, denyBtn, approveBtn);
  }

  footer.append(copyBtn, actionsRight);
  dialog.append(header, purposeBanner, body, footer);
  overlay.appendChild(dialog);
  overlay.addEventListener('click', (e) => {
    if (e.target === overlay) overlay.remove();
  });
  document.body.appendChild(overlay);

  void fetch(buildElevatedApiUrl(item, '/script'), { credentials: 'same-origin' })
    .then(async (res) => {
      if (!res.ok) {
        throw new Error(`HTTP ${res.status}`);
      }
      return (await res.json()) as ElevatedScriptResponse;
    })
    .then((script) => {
      body.replaceChildren();
      const pre = document.createElement('pre');
      pre.className = 'elevated-script-code';
      const lines = script.content.split(/\r?\n/);
      lines.forEach((line, idx) => {
        const row = document.createElement('div');
        row.className = 'elevated-script-line';
        const num = document.createElement('span');
        num.className = 'elevated-script-line-num';
        num.textContent = String(idx + 1);
        const text = document.createElement('span');
        text.className = 'elevated-script-line-text';
        text.textContent = line;
        row.append(num, text);
        pre.appendChild(row);
      });
      body.appendChild(pre);
      copyBtn.disabled = false;
      copyBtn.addEventListener('click', () => {
        void navigator.clipboard.writeText(script.content);
        copyBtn.textContent = 'Copied';
        window.setTimeout(() => {
          copyBtn.textContent = 'Copy';
        }, 1500);
      });
    })
    .catch((err: unknown) => {
      body.textContent = `Could not load script snapshot: ${err instanceof Error ? err.message : String(err)}`;
    });
}

function buildElevatedDetails(item: ElevatedRequestItem): {
  details: HTMLElement;
  reasonInput: HTMLInputElement | null;
} {
  const details = document.createElement('div');
  details.className = 'elevated-bar-details';

  const cmdLine = document.createElement('pre');
  cmdLine.className = 'elevated-bar-cmd';
  cmdLine.textContent = formatCommandLine(item.executable, item.args);
  details.appendChild(cmdLine);

  const metaParts: string[] = [`Timeout: ${item.timeoutSeconds}s`];
  if (item.workingDirectory) metaParts.push(`CWD: ${item.workingDirectory}`);
  if (item.scriptSha256) metaParts.push(`SHA-256: ${item.scriptSha256}`);

  const metaRow = document.createElement('div');
  metaRow.className = 'elevated-bar-meta';
  metaRow.textContent = metaParts.join(' · ');
  details.appendChild(metaRow);

  let reasonInput: HTMLInputElement | null = null;
  if (item.state === 'pending') {
    reasonInput = document.createElement('input');
    reasonInput.type = 'text';
    reasonInput.className = 'elevated-bar-reason-input';
    reasonInput.placeholder = 'Optional reason when denying…';
    details.appendChild(reasonInput);
  }

  return { details, reasonInput };
}

function renderElevatedCard(item: ElevatedRequestItem, rerender: () => void): HTMLElement {
  const key = itemKey(item);
  const isExpanded = expandedRequestKeys.has(key);

  const card = document.createElement('div');
  card.className = `elevated-bar-card is-${item.state}`;
  card.dataset.requestId = item.requestId;

  const mainRow = document.createElement('div');
  mainRow.className = 'elevated-bar-main';

  const info = document.createElement('div');
  info.className = 'elevated-bar-info';

  const badges = document.createElement('div');
  badges.className = 'elevated-bar-badges';

  const privBadge = document.createElement('span');
  privBadge.className = 'elevated-bar-badge elevated-bar-badge-priv';
  const targetName = item.originPeerName ?? 'Local';
  privBadge.textContent = `${targetName} · ${item.hostPrivilegeLabel}`;
  badges.appendChild(privBadge);

  if (item.sessionLabel) {
    const sessBadge = document.createElement('span');
    sessBadge.className = 'elevated-bar-badge elevated-bar-badge-session';
    sessBadge.textContent = item.sessionLabel;
    badges.appendChild(sessBadge);
  }

  if (item.hasScript && item.scriptFileName) {
    const scriptBadge = document.createElement('span');
    scriptBadge.className = 'elevated-bar-badge elevated-bar-badge-script';
    scriptBadge.textContent = `${item.scriptFileName} (${item.scriptLineCount} lines · ${formatBytes(item.scriptByteLength)})`;
    badges.appendChild(scriptBadge);
  }

  const purposeEl = document.createElement('div');
  purposeEl.className = 'elevated-bar-purpose';
  purposeEl.textContent =
    item.state === 'running' ? `Running elevated: ${item.purpose}` : item.purpose;

  info.append(badges, purposeEl);

  const actions = document.createElement('div');
  actions.className = 'elevated-bar-actions';

  const detailsBtn = document.createElement('button');
  detailsBtn.type = 'button';
  detailsBtn.className = 'elevated-bar-btn elevated-bar-btn-subtle';
  detailsBtn.textContent = isExpanded ? 'Details ▴' : 'Details ▾';
  detailsBtn.addEventListener('click', () => {
    if (expandedRequestKeys.has(key)) {
      expandedRequestKeys.delete(key);
    } else {
      expandedRequestKeys.add(key);
    }
    rerender();
  });
  actions.appendChild(detailsBtn);

  if (item.hasScript) {
    const viewBtn = document.createElement('button');
    viewBtn.type = 'button';
    viewBtn.className = 'elevated-bar-btn elevated-bar-btn-subtle';
    viewBtn.textContent = 'View script';
    viewBtn.addEventListener('click', () => {
      openScriptSnapshotModal(item, rerender);
    });
    actions.appendChild(viewBtn);
  }

  const expanded = isExpanded ? buildElevatedDetails(item) : null;
  let controls: ApprovalControls | null = null;

  if (item.state === 'pending') {
    const denyBtn = document.createElement('button');
    denyBtn.type = 'button';
    denyBtn.className = 'elevated-bar-btn elevated-bar-btn-deny';
    denyBtn.textContent = 'Deny';
    denyBtn.addEventListener('click', () => {
      denyBtn.disabled = true;
      const reason = expanded?.reasonInput?.value.trim() || undefined;
      void postElevatedAction(item, 'deny', reason ? { reason } : undefined);
    });

    const approveBtn = document.createElement('button');
    approveBtn.type = 'button';
    approveBtn.className = 'elevated-bar-btn elevated-bar-btn-approve';
    approveBtn.textContent = 'Approve';
    controls = approvalControls.get(key) ?? createApprovalControls(item);
    approvalControls.set(key, controls);
    syncApprovalControls(controls, item);
    bindApproval(item, controls, approveBtn);

    actions.append(denyBtn, approveBtn);
  } else {
    const killBtn = document.createElement('button');
    killBtn.type = 'button';
    killBtn.className = 'elevated-bar-btn elevated-bar-btn-kill';
    killBtn.textContent = 'Kill';
    killBtn.addEventListener('click', () => {
      killBtn.disabled = true;
      void postElevatedAction(item, 'kill');
    });
    actions.appendChild(killBtn);
  }

  mainRow.append(info, actions);
  card.appendChild(mainRow);
  if (controls) card.appendChild(controls.root);
  if (expanded) card.appendChild(expanded.details);
  return card;
}

export function initializeElevatedBar(args: {
  host: HTMLElement;
  onVisibilityChange?: (visible: boolean) => void;
}): () => void {
  const stack = document.createElement('div');
  stack.className = 'smart-input-elevated-stack';
  stack.hidden = true;
  args.host.prepend(stack);

  let lastVisible = false;

  const render = (): void => {
    const items = getActiveElevatedRequests();
    const visible = items.length > 0;
    stack.hidden = !visible;
    const focused = document.activeElement;
    stack.replaceChildren(...items.map((item) => renderElevatedCard(item, render)));
    if (focused instanceof HTMLInputElement && stack.contains(focused)) focused.focus();

    if (visible !== lastVisible) {
      lastVisible = visible;
      args.onVisibilityChange?.(visible);
    }
  };

  window.addEventListener(CHANGED_EVENT, render);
  render();
  return render;
}
