import { vaultRequest, type VaultEntry } from '../../api/vault';
import { authenticateVaultPasskey, getVaultPasskeyStatus } from '../../api/vaultPasskey';
import { ASSET_VERSION } from '../../constants';
import { createWsUrl } from '../../utils/websocket';
import { getCurrentLocale, t } from '../i18n';
import { wrapConnectWorkspaceUrl } from '../web/connectPreview';
import type {
  ComputerUseRdpBridgeHandle,
  ComputerUseRdpBridgeOptions,
} from './computerUseRdpBridge';

export interface ComputerUseRemoteTarget {
  protocol: 'vnc' | 'rdp';
  host: string | null;
  port: number;
  peer: string | null;
  peerName: string | null;
  peerNodeId: string | null;
  suggestedUsername: string | null;
  suggestedDomain: string | null;
  suggestedSecretName: string | null;
  availableSecrets: string[];
  width: number;
  height: number;
  displayTarget: string;
}

export interface ComputerUsePendingSecretRequest {
  secretName: string;
  field: string;
  reason: string | null;
}

/** Session-scoped approval and stop controls, including remote Link peers and VNC/RDP targets. */
export interface ComputerUseSessionState {
  approvalState: 'disabled' | 'unapproved' | 'pending' | 'approved';
  isExecuting: boolean;
  lastAction: string | null;
  actionCount: number;
  requestText: string | null;
  preferredMonitorIndex: number | null;
  protectSensitiveWindows: boolean;
  remoteTarget: ComputerUseRemoteTarget | null;
  remoteConnected: boolean;
  pendingSecretRequest: ComputerUsePendingSecretRequest | null;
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
const activeRdpBridges = new Map<string, ComputerUseRdpBridgeHandle>();
let globalEnabled = false;
const CHANGED_EVENT = 'tlbx:computer-use-state-changed';

function closeRdpBridge(sessionId: string): void {
  const handle = activeRdpBridges.get(sessionId);
  if (!handle) return;
  activeRdpBridges.delete(sessionId);
  try {
    handle.close();
  } catch {
    // Ignore bridge teardown errors.
  }
}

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
  remoteTarget?: unknown;
  remoteConnected?: boolean;
  pendingSecretRequest?: unknown;
  remoteBridgeToken?: string | null;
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

function parsePositiveInt(value: unknown, fallback: number): number {
  return typeof value === 'number' && Number.isInteger(value) && value > 0 ? value : fallback;
}

function parseStringArray(value: unknown): string[] {
  if (!Array.isArray(value)) return [];
  const out: string[] = [];
  for (const item of value) {
    if (typeof item === 'string' && item.trim().length > 0) out.push(item.trim());
  }
  return out;
}

function parsePendingSecretRequest(value: unknown): ComputerUsePendingSecretRequest | null {
  if (!value || typeof value !== 'object') return null;
  const obj = value as Record<string, unknown>;
  const secretName = parseOptionalString(obj.secretName);
  const field = parseOptionalString(obj.field);
  if (!secretName || !field) return null;
  return {
    secretName,
    field,
    reason: parseOptionalString(obj.reason),
  };
}

function parseRemoteTarget(value: unknown): ComputerUseRemoteTarget | null {
  if (!value || typeof value !== 'object') return null;
  const obj = value as Record<string, unknown>;
  const protocol = obj.protocol === 'vnc' || obj.protocol === 'rdp' ? obj.protocol : null;
  if (!protocol) return null;
  const defaultPort = protocol === 'rdp' ? 3389 : 5900;
  const port = parsePositiveInt(obj.port, defaultPort);
  const host = parseOptionalString(obj.host);
  const peer = parseOptionalString(obj.peer);
  const peerName = parseOptionalString(obj.peerName);
  const fallbackDisplay = peer ? `peer:${peerName ?? peer}` : `${host ?? 'remote'}:${port}`;
  return {
    protocol,
    host,
    port,
    peer,
    peerName,
    peerNodeId: parseOptionalString(obj.peerNodeId),
    suggestedUsername: parseOptionalString(obj.suggestedUsername),
    suggestedDomain: parseOptionalString(obj.suggestedDomain),
    suggestedSecretName: parseOptionalString(obj.suggestedSecretName),
    availableSecrets: parseStringArray(obj.availableSecrets),
    width: parsePositiveInt(obj.width, 1280),
    height: parsePositiveInt(obj.height, 800),
    displayTarget: parseOptionalString(obj.displayTarget) ?? fallbackDisplay,
  };
}

function resolveRemoteTarget(
  raw: unknown,
  approvalState: ComputerUseSessionState['approvalState'],
  prev?: ComputerUseSessionState,
): ComputerUseRemoteTarget | null {
  if (raw !== undefined) return parseRemoteTarget(raw);
  return approvalState === 'unapproved' || approvalState === 'disabled'
    ? null
    : (prev?.remoteTarget ?? null);
}

function resolvePendingSecret(
  raw: unknown,
  approvalState: ComputerUseSessionState['approvalState'],
  prev?: ComputerUseSessionState,
): ComputerUsePendingSecretRequest | null {
  if (raw !== undefined) return parsePendingSecretRequest(raw);
  return approvalState === 'approved' ? (prev?.pendingSecretRequest ?? null) : null;
}

function parseComputerUseStateRecord(
  item: Record<string, unknown>,
  prev?: ComputerUseSessionState,
): ComputerUseSessionState {
  const approvalState = normalizeApprovalState(item.approvalState);
  return {
    approvalState,
    isExecuting: Boolean(item.isExecuting),
    actionCount: typeof item.actionCount === 'number' ? item.actionCount : (prev?.actionCount ?? 0),
    requestText: parseOptionalString(item.requestText),
    lastAction: typeof item.lastAction === 'string' ? item.lastAction : null,
    preferredMonitorIndex: parseMonitorIndex(item.preferredMonitorIndex),
    protectSensitiveWindows: item.protectSensitiveWindows !== false,
    remoteTarget: resolveRemoteTarget(item.remoteTarget, approvalState, prev),
    remoteConnected: Boolean(item.remoteConnected),
    pendingSecretRequest: resolvePendingSecret(item.pendingSecretRequest, approvalState, prev),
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
    closeRdpBridge(key);
    sessionStates.set(key, {
      ...existing,
      approvalState: 'disabled',
      isExecuting: false,
      lastAction: null,
      preferredMonitorIndex: null,
      protectSensitiveWindows: true,
      remoteTarget: null,
      remoteConnected: false,
      pendingSecretRequest: null,
    });
  }
}

function applyComputerUseSnapshot(enabled: unknown, items: unknown): void {
  globalEnabled = Boolean(enabled);
  sessionStates.clear();
  const list = Array.isArray(items) ? items : [];
  for (const raw of list) {
    if (!raw || typeof raw !== 'object') continue;
    const item = raw as Record<string, unknown>;
    const sid = typeof item.sessionId === 'string' ? item.sessionId : '';
    if (!sid) continue;
    sessionStates.set(sid, parseComputerUseStateRecord(item));
  }
  dispatchChanged();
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
  remoteTarget?: unknown;
  remoteConnected?: unknown;
  pendingSecretRequest?: unknown;
  originPeerName?: unknown;
  originPeerNodeId?: unknown;
  originPeerPlatform?: unknown;
  remoteSessionId?: unknown;
  sessionLabel?: unknown;
  items?: unknown;
}): void {
  if (data.type === 'computer-use-snapshot') {
    applyComputerUseSnapshot(data.globalEnabled, data.items);
    return;
  }

  if (data.type !== 'computer-use-state') return;

  const isRemote = parseOptionalString(data.originPeerNodeId) !== null;
  if (!isRemote) {
    globalEnabled = Boolean(data.globalEnabled);
  }
  const sid = typeof data.sessionId === 'string' ? data.sessionId : '';
  if (sid) {
    const next = parseComputerUseStateRecord(data, sessionStates.get(sid));
    sessionStates.set(sid, next);
    if (next.approvalState !== 'pending' && next.approvalState !== 'approved') {
      closeRdpBridge(sid);
    }
  } else if (!isRemote && !globalEnabled) {
    disableLocalComputerUseSessions();
  }
  dispatchChanged();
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
    remoteTarget: null,
    remoteConnected: false,
    pendingSecretRequest: null,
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

async function postComputerUseAction(
  url: string,
  body?: Record<string, unknown>,
): Promise<Record<string, unknown>> {
  const init: RequestInit = {
    method: 'POST',
    signal: AbortSignal.timeout(30000),
    credentials: 'same-origin',
  };
  if (body) {
    init.headers = { 'Content-Type': 'application/json' };
    init.body = JSON.stringify(body);
  }
  const response = await fetch(url, init);
  if (!response.ok) {
    let message = 'Computer Use request failed';
    try {
      const errBody = (await response.json()) as { error?: unknown };
      if (typeof errBody.error === 'string' && errBody.error.trim()) {
        message = errBody.error.trim();
      }
    } catch {
      // Fall back to generic message.
    }
    throw new Error(message);
  }
  const payload = (await response.json()) as Record<string, unknown>;
  handleComputerUseWsMessage(payload);
  return payload;
}

async function startBrowserRdpBridge(
  sid: string,
  bridgeToken: string,
  target: ComputerUseRemoteTarget,
  credentials: { username: string; password: string; domain?: string },
): Promise<void> {
  closeRdpBridge(sid);
  const mod = (await import(
    /* @vite-ignore */
    wrapConnectWorkspaceUrl(`/js/desktop-rdp.js?v=${encodeURIComponent(ASSET_VERSION)}`)
  )) as {
    connectComputerUseRdp?: (
      options: ComputerUseRdpBridgeOptions,
    ) => Promise<ComputerUseRdpBridgeHandle>;
  };
  if (typeof mod.connectComputerUseRdp !== 'function') {
    throw new Error('RDP client module is unavailable.');
  }
  const qs = `sessionId=${encodeURIComponent(sid)}&token=${encodeURIComponent(bridgeToken)}`;
  const handle = await mod.connectComputerUseRdp({
    proxyUrl: createWsUrl(`/ws/computer/rdp-proxy?${qs}`),
    bridgeUrl: createWsUrl(`/ws/computer/rdp-bridge?${qs}`),
    target,
    credentials,
    onClosed: () => {
      if (activeRdpBridges.get(sid) === handle) {
        activeRdpBridges.delete(sid);
      }
    },
  });
  activeRdpBridges.set(sid, handle);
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
        closeRdpBridge(id);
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

  const remoteCreds = document.createElement('div');
  remoteCreds.className = 'computer-use-remote-creds';
  remoteCreds.hidden = true;

  const remoteSecretSelect = document.createElement('select');
  remoteSecretSelect.className = 'computer-use-secret-select';
  remoteSecretSelect.setAttribute('aria-label', 'Vault secret for remote desktop');
  remoteSecretSelect.hidden = true;

  const remoteUserInput = document.createElement('input');
  remoteUserInput.type = 'text';
  remoteUserInput.className = 'computer-use-cred-input';
  remoteUserInput.autocomplete = 'username';
  remoteUserInput.setAttribute('aria-label', 'Remote desktop username');

  const remotePassInput = document.createElement('input');
  remotePassInput.type = 'password';
  remotePassInput.className = 'computer-use-cred-input';
  remotePassInput.autocomplete = 'off';
  remotePassInput.placeholder = t('computerUse.remotePassword', 'Password');
  remotePassInput.setAttribute('aria-label', 'Remote desktop password');

  const saveVaultLabel = document.createElement('label');
  saveVaultLabel.className = 'computer-use-save-vault';
  saveVaultLabel.hidden = true;
  const saveVaultCheckbox = document.createElement('input');
  saveVaultCheckbox.type = 'checkbox';
  saveVaultCheckbox.checked = false;
  const saveVaultText = document.createElement('span');
  saveVaultText.textContent = t('computerUse.vaultSave', 'Save to Secret Vault');
  saveVaultLabel.append(saveVaultCheckbox, saveVaultText);

  const syncManualInputsVisibility = (protocol: 'vnc' | 'rdp'): void => {
    const usingVault = !remoteSecretSelect.hidden && remoteSecretSelect.value !== '';
    remoteUserInput.hidden = usingVault;
    remotePassInput.hidden = usingVault;
    saveVaultLabel.hidden = usingVault || protocol !== 'vnc';
  };

  remoteSecretSelect.addEventListener('change', () => {
    const remote = getComputerUseSessionState(sid).remoteTarget;
    if (remote) syncManualInputsVisibility(remote.protocol);
  });

  remoteCreds.append(remoteSecretSelect, remoteUserInput, remotePassInput, saveVaultLabel);

  let lastCredTargetKey = '';

  const error = document.createElement('span');
  error.className = 'computer-use-error';
  error.setAttribute('role', 'alert');
  error.hidden = true;

  const allowBtn = document.createElement('button');
  allowBtn.type = 'button';
  allowBtn.className = 'agent-view-btn agent-view-btn-primary computer-use-allow-btn';
  allowBtn.textContent = t('appServerControl.request.approveOnce', 'Allow');

  const handleAllow = (): void => {
    const state = getComputerUseSessionState(sid);
    const remote = state.remoteTarget;
    if (!remote) {
      void submit('approve', {
        approved: true,
        preferredMonitorIndex: monitorSelect.value === '' ? null : Number(monitorSelect.value),
        protectSensitiveWindows: protectCheckbox.checked,
      });
      return;
    }

    const selectedSecret = !remoteSecretSelect.hidden ? remoteSecretSelect.value.trim() : '';
    if (remote.protocol === 'vnc') {
      if (selectedSecret) {
        remotePassInput.value = '';
        void submit('approve', {
          approved: true,
          secretName: selectedSecret,
        });
        return;
      }

      const username = remoteUserInput.value.trim();
      const password = remotePassInput.value;
      const saveToVault = saveVaultCheckbox.checked;
      remotePassInput.value = '';
      void submit('approve', {
        approved: true,
        remoteCredentials: {
          username: username || null,
          password,
        },
        saveToVault,
      });
      return;
    }

    const username = remoteUserInput.value.trim();
    const password = remotePassInput.value;
    remotePassInput.value = '';
    void submitRdpApprove(remote, username, password, selectedSecret || null);
  };

  allowBtn.addEventListener('click', handleAllow);
  const submitOnEnter = (event: KeyboardEvent): void => {
    if (event.key === 'Enter' && !allowBtn.disabled) {
      event.preventDefault();
      handleAllow();
    }
  };
  remoteUserInput.addEventListener('keydown', submitOnEnter);
  remotePassInput.addEventListener('keydown', submitOnEnter);

  const allowSecretBtn = document.createElement('button');
  allowSecretBtn.type = 'button';
  allowSecretBtn.className = 'agent-view-btn agent-view-btn-primary computer-use-allow-secret-btn';
  allowSecretBtn.textContent = t('computerUse.secretAllow', 'Allow Secret');
  allowSecretBtn.hidden = true;
  allowSecretBtn.addEventListener('click', () => {
    const pendingSecret = getComputerUseSessionState(sid).pendingSecretRequest;
    if (!pendingSecret) return;
    void submit('approve', {
      approved: true,
      approveSecretName: pendingSecret.secretName,
    });
  });

  const denySecretBtn = document.createElement('button');
  denySecretBtn.type = 'button';
  denySecretBtn.className = 'agent-view-btn computer-use-deny-secret-btn';
  denySecretBtn.textContent = t('appServerControl.request.decline', 'Decline');
  denySecretBtn.hidden = true;
  denySecretBtn.addEventListener('click', () => {
    const pendingSecret = getComputerUseSessionState(sid).pendingSecretRequest;
    if (!pendingSecret) return;
    void submit('approve', {
      approved: false,
      approveSecretName: pendingSecret.secretName,
    });
  });

  const denyBtn = document.createElement('button');
  denyBtn.type = 'button';
  denyBtn.className = 'agent-view-btn computer-use-deny-btn';
  denyBtn.textContent = t('appServerControl.request.decline', 'Decline');
  denyBtn.addEventListener('click', () => {
    remotePassInput.value = '';
    closeRdpBridge(sid);
    void submit('approve', { approved: false });
  });
  const killBtn = document.createElement('button');
  killBtn.type = 'button';
  killBtn.className = 'agent-view-btn computer-use-kill-btn';
  killBtn.textContent = t('commands.stop', 'Stop');
  killBtn.addEventListener('click', () => {
    closeRdpBridge(sid);
    void submit('kill');
  });

  async function resolveRdpVaultCredentials(
    secretName: string,
  ): Promise<{ username: string; password: string; domain?: string }> {
    const status = await getVaultPasskeyStatus(AbortSignal.timeout(3000));
    if (!status.available) {
      throw new Error(
        t(
          'computerUse.rdpVaultPasskeyRequired',
          'RDP vault unlock requires a Passkey, or choose manual credentials.',
        ),
      );
    }
    const assertion = await authenticateVaultPasskey(AbortSignal.timeout(60000));
    const entry = await vaultRequest<VaultEntry>('get', AbortSignal.timeout(10000), {
      passkey: assertion,
      name: secretName,
    });
    const password = entry.fields.password ?? entry.fields.Password ?? '';
    const username = entry.fields.username ?? entry.fields.Username ?? entry.fields.user ?? '';
    const domain = entry.fields.domain ?? entry.fields.Domain ?? undefined;
    if (!password) {
      throw new Error(`Vault secret '${secretName}' has no password field.`);
    }
    return { username, password, ...(domain ? { domain } : {}) };
  }

  async function submitRdpApprove(
    remote: ComputerUseRemoteTarget,
    username: string,
    password: string,
    selectedSecret: string | null,
  ): Promise<void> {
    const controls = [
      allowBtn,
      denyBtn,
      remoteSecretSelect,
      remoteUserInput,
      remotePassInput,
      saveVaultCheckbox,
    ];
    for (const c of controls) c.disabled = true;
    error.hidden = true;
    try {
      let effectiveUser = username;
      let effectivePass = password;
      let effectiveDomain = remote.suggestedDomain ?? undefined;
      if (selectedSecret) {
        const resolved = await resolveRdpVaultCredentials(selectedSecret);
        effectiveUser = resolved.username;
        effectivePass = resolved.password;
        if (resolved.domain) effectiveDomain = resolved.domain;
      }

      const payload = await postComputerUseAction(
        `/api/computer/sessions/${encodeURIComponent(sid)}/approve`,
        {
          approved: true,
          rdpBridgePending: true,
          ...(selectedSecret ? { secretName: selectedSecret } : {}),
        },
      );
      const token = typeof payload.remoteBridgeToken === 'string' ? payload.remoteBridgeToken : '';
      if (!token) {
        throw new Error('Server did not issue an RDP bridge token.');
      }
      await startBrowserRdpBridge(sid, token, remote, {
        username: effectiveUser,
        password: effectivePass,
        ...(effectiveDomain ? { domain: effectiveDomain } : {}),
      });
    } catch (err) {
      error.textContent =
        err instanceof Error && err.message
          ? err.message
          : t('computerUse.failed', 'Request failed. Retry.');
      error.hidden = false;
    } finally {
      for (const c of controls) c.disabled = false;
    }
  }

  async function submit(action: 'approve' | 'kill', body?: Record<string, unknown>): Promise<void> {
    const buttons =
      action === 'kill' ? [killBtn] : [allowBtn, denyBtn, allowSecretBtn, denySecretBtn];
    for (const button of buttons) button.disabled = true;
    remoteSecretSelect.disabled = true;
    remoteUserInput.disabled = true;
    remotePassInput.disabled = true;
    saveVaultCheckbox.disabled = true;
    error.hidden = true;
    try {
      await postComputerUseAction(
        `/api/computer/sessions/${encodeURIComponent(sid)}/${action}`,
        body,
      );
    } catch (err) {
      error.textContent =
        err instanceof Error && err.message && err.message !== 'Computer Use request failed'
          ? err.message
          : action === 'kill'
            ? t('computerUse.stopFailed', 'Stop not confirmed. Retry.')
            : t('computerUse.failed', 'Request failed. Retry.');
      error.hidden = false;
    } finally {
      for (const button of buttons) button.disabled = false;
      remoteSecretSelect.disabled = false;
      remoteUserInput.disabled = false;
      remotePassInput.disabled = false;
      saveVaultCheckbox.disabled = false;
    }
  }

  actions.append(
    monitorSelect,
    protectLabel,
    remoteCreds,
    allowBtn,
    denyBtn,
    allowSecretBtn,
    denySecretBtn,
    killBtn,
  );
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

  function formatRemotePrefill(remote: ComputerUseRemoteTarget): string {
    if (remote.suggestedDomain && remote.suggestedUsername) {
      return `${remote.suggestedDomain}\\${remote.suggestedUsername}`;
    }
    return remote.suggestedUsername ?? '';
  }

  function populateSecretOptions(remote: ComputerUseRemoteTarget): void {
    remoteSecretSelect.replaceChildren();
    if (remote.availableSecrets.length === 0) {
      remoteSecretSelect.value = '';
      remoteSecretSelect.hidden = true;
      return;
    }
    const manualOpt = document.createElement('option');
    manualOpt.value = '';
    manualOpt.textContent = t('computerUse.vaultManual', 'Manual credentials…');
    remoteSecretSelect.append(manualOpt);
    for (const secretName of remote.availableSecrets) {
      const opt = document.createElement('option');
      opt.value = secretName;
      opt.textContent = `Vault: ${secretName}`;
      remoteSecretSelect.append(opt);
    }
    const suggested = remote.suggestedSecretName;
    remoteSecretSelect.value =
      suggested && remote.availableSecrets.includes(suggested) ? suggested : '';
    remoteSecretSelect.hidden = false;
  }

  function syncRemoteCredentialsUi(
    isPending: boolean,
    remote: ComputerUseRemoteTarget | null,
  ): void {
    if (remote) {
      bar.dataset.remoteProtocol = remote.protocol;
    } else {
      delete bar.dataset.remoteProtocol;
    }

    const showLocal = isPending && !remote;
    monitorSelect.hidden = !showLocal;
    protectLabel.hidden = !showLocal;
    remoteCreds.hidden = !(isPending && remote);
    allowBtn.textContent = remote
      ? t('computerUse.remoteConnect', 'Allow & Connect')
      : t('appServerControl.request.approveOnce', 'Allow');

    if (!remote) {
      lastCredTargetKey = '';
      remotePassInput.value = '';
      remoteSecretSelect.hidden = true;
      saveVaultLabel.hidden = true;
      return;
    }
    if (!isPending) return;

    const targetKey = `${remote.protocol}:${remote.displayTarget}:${remote.suggestedDomain ?? ''}:${remote.suggestedUsername ?? ''}:${remote.suggestedSecretName ?? ''}|${remote.availableSecrets.join(',')}`;
    if (targetKey !== lastCredTargetKey) {
      lastCredTargetKey = targetKey;
      remoteUserInput.value = formatRemotePrefill(remote);
      remotePassInput.value = '';
      saveVaultCheckbox.checked = false;
      populateSecretOptions(remote);
      syncManualInputsVisibility(remote.protocol);
    }
    remoteUserInput.placeholder =
      remote.protocol === 'rdp'
        ? t('computerUse.rdpUsername', 'DOMAIN\\user or username')
        : t('computerUse.vncUsername', 'Username (optional)');
  }

  function formatStatusTitle(
    owner: string,
    remoteTitle: string | null,
    isPending: boolean,
    detached: boolean,
  ): string {
    if (isPending) return remoteTitle ?? 'Computer Use';
    if (remoteTitle) return detached ? `${owner} · ${remoteTitle}` : remoteTitle;
    return detached ? owner : 'Computer Use';
  }

  function formatRequestSummary(
    owner: string,
    state: ComputerUseSessionState,
    detached: boolean,
  ): string {
    if (state.approvalState === 'approved' && state.pendingSecretRequest) {
      const pending = state.pendingSecretRequest;
      const prompt = `${t('computerUse.secretRequest', 'Allow typing secret')} ${pending.secretName}/${pending.field}?`;
      return [detached ? owner : '', prompt, pending.reason].filter(Boolean).join(' · ');
    }
    const prompt = state.remoteTarget
      ? t('computerUse.remoteRequest', 'Enter credentials to allow remote access:')
      : t('computerUse.request', 'Allow desktop access for this session?');
    return [detached ? owner : '', prompt, state.requestText].filter(Boolean).join(' · ');
  }

  function buildDetailsTooltip(
    owner: string,
    remoteTitle: string | null,
    state: ComputerUseSessionState,
  ): string {
    const details = [owner, remoteTitle, state.lastAction];
    if (!state.remoteTarget && state.preferredMonitorIndex !== null) {
      details.push(`Monitor ${state.preferredMonitorIndex}`);
    }
    if (!state.remoteTarget && !state.protectSensitiveWindows) {
      details.push(t('computerUse.unprotected', 'Protection off'));
    }
    return details.filter(Boolean).join(' · ');
  }

  const sync = (name?: string, detached = false): void => {
    const state = getComputerUseSessionState(sid);
    const isPending = state.approvalState === 'pending';
    const isApproved = state.approvalState === 'approved';
    const hasPendingSecret = isApproved && state.pendingSecretRequest !== null;
    bar.hidden = !isPending && !isApproved;
    if (bar.hidden) return;

    const owner = updateOwner(state, name);
    const remote = state.remoteTarget;
    bar.dataset.state = state.approvalState;
    bar.dataset.executing = String(state.isExecuting);
    if (hasPendingSecret) {
      bar.dataset.secretPending = 'true';
    } else {
      delete bar.dataset.secretPending;
    }

    syncRemoteCredentialsUi(isPending, remote);
    allowBtn.hidden = !isPending;
    denyBtn.hidden = !isPending;
    allowSecretBtn.hidden = !hasPendingSecret;
    denySecretBtn.hidden = !hasPendingSecret;
    killBtn.hidden = !isApproved;

    const remoteTitle = remote
      ? `${remote.protocol.toUpperCase()} · ${remote.displayTarget}`
      : null;
    if (isPending && !remote) ensureMonitorsLoaded();

    label.textContent = formatStatusTitle(owner, remoteTitle, isPending, detached);
    label.title = buildDetailsTooltip(owner, remoteTitle, state);
    request.hidden = !isPending && !hasPendingSecret;
    request.textContent =
      isPending || hasPendingSecret ? formatRequestSummary(owner, state, detached) : '';
    counter.hidden = !isApproved;
    counter.textContent = state.actionCount.toLocaleString(getCurrentLocale());
    counter.title =
      t('computerUse.count', 'Actions since session start') + ' · ' + counter.textContent;
    counter.setAttribute('aria-label', counter.title);
    killBtn.setAttribute('aria-label', `Stop Computer Use · ${owner}`);
  };

  return { bar, sync };
}
