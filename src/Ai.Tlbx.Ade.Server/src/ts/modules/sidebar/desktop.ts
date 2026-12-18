import { ASSET_VERSION } from '../../constants';
import { dom } from '../../state';
import { $activeSessionId } from '../../stores';
import { createWsUrl } from '../../utils/websocket';
import { t } from '../i18n';
import { getLayoutRoot, isLayoutActive } from '../layout';
import { wrapConnectWorkspaceUrl } from '../web/connectPreview';
import { closeSidebar } from './collapse';
import type { SidebarRemotePeer } from './remotePeersState';
import { promptVncVault, vncProfile } from './vncVault';

export interface DesktopLogin {
  username: string;
  password: string;
}

export interface DesktopConnectedControls {
  ctrlAltDel?: () => void;
  resize?: () => void;
}

export type DesktopClient = (options: {
  host: HTMLElement;
  url: string;
  signal: AbortSignal;
  credentials: (user: boolean) => Promise<DesktopLogin>;
  loginFailed: () => void;
  connected: (controls?: DesktopConnectedControls) => void;
}) => Promise<void>;

export type DesktopProtocol = 'rdp' | 'vnc';

export interface ActiveDesktopInfo {
  protocol: DesktopProtocol;
  connected: boolean;
  visible: boolean;
}

interface DesktopEntry {
  id: string;
  nodeId: string;
  protocol: DesktopProtocol;
  title: string;
  stage: HTMLElement;
  host: HTMLElement;
  resolution: 'auto' | 'original' | null;
  connected: boolean;
  statusText: string;
  controls: DesktopConnectedControls | null;
  show: () => void;
  reconnect: () => void;
  close: () => void;
}

const sessions = new Map<string, DesktopEntry>();
const listeners = new Set<() => void>();
let activeId = '';
let workspaceVisible = false;
let workspaceEl: HTMLElement | null = null;
let stagesEl: HTMLElement | null = null;
let titleEl: HTMLElement | null = null;
let statusEl: HTMLElement | null = null;
let ctrlAltDelBtn: HTMLButtonElement | null = null;
let resolutionBtn: HTMLButtonElement | null = null;

function notifyListeners(): void {
  for (const listener of listeners) {
    try {
      listener();
    } catch {
      // Ignore listener errors.
    }
  }
}

export function onDesktopStateChange(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function isDesktopWorkspaceVisible(): boolean {
  return workspaceVisible;
}

export function getActiveDesktopForPeer(nodeId: string): ActiveDesktopInfo | null {
  for (const entry of sessions.values()) {
    if (entry.nodeId === nodeId) {
      return {
        protocol: entry.protocol,
        connected: entry.connected,
        visible: workspaceVisible && activeId === entry.id,
      };
    }
  }
  return null;
}

export function activateDesktopForPeer(nodeId: string): boolean {
  for (const entry of sessions.values()) {
    if (entry.nodeId === nodeId) {
      entry.show();
      return true;
    }
  }
  return false;
}

export function patchPeerHeaderDesktopBadge(header: HTMLButtonElement, nodeId: string): void {
  const badge = header.querySelector<HTMLElement>('.sidebar-peer-desktop-badge');
  const active = getActiveDesktopForPeer(nodeId);
  header.classList.toggle('has-active-desktop', active !== null);
  header.classList.toggle('desktop-visible', active?.visible === true);
  if (!badge) return;
  if (!active) {
    badge.hidden = true;
    badge.textContent = '';
    badge.classList.remove('is-connected', 'is-visible');
    return;
  }
  badge.hidden = false;
  badge.textContent = active.protocol.toUpperCase();
  badge.classList.toggle('is-connected', active.connected);
  badge.classList.toggle('is-visible', active.visible);
}

export function tryActivatePeerDesktop(nodeId: string): boolean {
  const desktop = getActiveDesktopForPeer(nodeId);
  return desktop !== null && !desktop.visible && activateDesktopForPeer(nodeId);
}

export function hideDesktopWorkspace(): void {
  if (!workspaceVisible) return;
  workspaceVisible = false;
  workspaceEl?.classList.add('hidden');
  notifyListeners();
}

function makeButton(label: string, action: () => void, className?: string): HTMLButtonElement {
  const el = document.createElement('button');
  el.type = 'button';
  if (className) el.className = className;
  el.textContent = label;
  el.onclick = action;
  return el;
}

function hideOtherWorkspaceViews(): void {
  const area = dom.terminalsArea;
  if (!area) return;
  area.querySelectorAll(':scope > .session-wrapper').forEach((el) => {
    el.classList.add('hidden');
  });
  if (isLayoutActive()) {
    getLayoutRoot()?.classList.add('hidden');
  }
  for (const id of ['empty-state', 'settings-view', 'operator-view', 'action-graphs-view']) {
    document.getElementById(id)?.classList.add('hidden');
  }
}

function restoreUnderlyingWorkspace(): void {
  const area = dom.terminalsArea;
  if (!area) return;
  if (isLayoutActive()) {
    getLayoutRoot()?.classList.remove('hidden');
    return;
  }
  const activeSessionId = $activeSessionId.get();
  if (activeSessionId) {
    const wrappers = area.querySelectorAll<HTMLElement>(':scope > .session-wrapper');
    for (const wrapper of wrappers) {
      if (wrapper.getAttribute('data-session-id') === activeSessionId) {
        wrapper.classList.remove('hidden');
        return;
      }
    }
  }
  const anyWrapper = area.querySelector<HTMLElement>(':scope > .session-wrapper');
  if (anyWrapper) {
    anyWrapper.classList.remove('hidden');
    return;
  }
  document.getElementById('empty-state')?.classList.remove('hidden');
}

function syncToolbar(): void {
  const current = sessions.get(activeId);
  if (!current) return;
  if (titleEl) titleEl.textContent = current.title;
  if (statusEl) {
    statusEl.textContent = current.statusText;
    statusEl.dataset.state = current.connected ? 'connected' : 'connecting';
  }
  if (ctrlAltDelBtn) {
    ctrlAltDelBtn.hidden = !(current.connected && current.controls?.ctrlAltDel);
  }
  if (resolutionBtn) {
    resolutionBtn.hidden = current.resolution === null;
    resolutionBtn.textContent = t(
      current.resolution === 'original' ? 'desktop.connectFit' : 'desktop.connectOriginal',
    );
  }
}

function ensureWorkspace(): HTMLElement {
  if (workspaceEl && workspaceEl.isConnected) return workspaceEl;

  const container = document.createElement('section');
  container.id = 'desktop-workspace';
  container.className = 'desktop-workspace hidden';
  container.setAttribute('aria-label', 'Remote Desktop');

  const bar = document.createElement('header');
  bar.className = 'desktop-workspace-bar';

  const expandBtn = document.createElement('button');
  expandBtn.type = 'button';
  expandBtn.className = 'session-tab-sidebar-expand desktop-sidebar-expand';
  expandBtn.title = t('sidebar.show');
  expandBtn.setAttribute('aria-label', t('sidebar.show'));
  expandBtn.innerHTML =
    '<svg viewBox="0 0 24 24" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' +
    '<rect x="3" y="4" width="18" height="16" rx="2" /><line x1="9" y1="4" x2="9" y2="20" /><polyline points="13 9 16 12 13 15" /></svg>';
  expandBtn.addEventListener('click', () => {
    document.getElementById('btn-expand-sidebar')?.click();
  });

  const meta = document.createElement('div');
  meta.className = 'desktop-workspace-meta';

  titleEl = document.createElement('span');
  titleEl.className = 'desktop-workspace-title';

  statusEl = document.createElement('span');
  statusEl.className = 'desktop-workspace-status';

  meta.append(titleEl, statusEl);

  const actions = document.createElement('div');
  actions.className = 'desktop-workspace-actions';

  ctrlAltDelBtn = makeButton('Ctrl+Alt+Del', () => {
    sessions.get(activeId)?.controls?.ctrlAltDel?.();
  });
  ctrlAltDelBtn.hidden = true;

  const reconnectBtn = makeButton(t('actionGraphs.connect'), () => {
    sessions.get(activeId)?.reconnect();
  });

  const fullscreenBtn = makeButton(t('topbar.fullscreen'), () => {
    void (
      document.fullscreenElement ? document.exitFullscreen() : container.requestFullscreen()
    ).catch(() => {});
  });
  fullscreenBtn.hidden = !document.fullscreenEnabled;

  const closeBtn = makeButton(
    t('dialog.close'),
    () => {
      sessions.get(activeId)?.close();
    },
    'desktop-btn-close',
  );

  resolutionBtn = makeButton(
    '',
    () => {
      const current = sessions.get(activeId);
      if (!current?.resolution) return;
      current.resolution = current.resolution === 'auto' ? 'original' : 'auto';
      current.reconnect();
    },
    'desktop-resolution',
  );
  actions.append(ctrlAltDelBtn, reconnectBtn, resolutionBtn, fullscreenBtn, closeBtn);
  bar.append(expandBtn, meta, actions);

  stagesEl = document.createElement('div');
  stagesEl.className = 'desktop-stages';

  container.append(bar, stagesEl);
  const hostParent = dom.terminalsArea ?? document.body;
  hostParent.appendChild(container);
  workspaceEl = container;
  return container;
}

function requestLogin(
  stage: HTMLElement,
  title: string,
  usernameLabel: string | null,
  signal: AbortSignal,
  saveLabel?: string,
): Promise<{ login: DesktopLogin; remember: boolean }> {
  signal.throwIfAborted();
  return new Promise((resolve, reject) => {
    const form = document.createElement('form');
    form.className = 'desktop-login';
    form.autocomplete = 'off';

    const heading = document.createElement('div');
    heading.className = 'desktop-login-title';
    heading.textContent = title;
    form.append(heading);

    const name = document.createElement('input');
    name.placeholder = usernameLabel ?? '';
    name.autocomplete = 'off';
    name.spellcheck = false;
    name.required = usernameLabel !== null;
    name.setAttribute('aria-label', name.placeholder);
    name.addEventListener('keydown', (event) => {
      event.stopPropagation();
    });

    const password = document.createElement('input');
    password.type = 'password';
    password.required = true;
    password.autocomplete = 'off';
    password.placeholder = t('auth.password');
    password.setAttribute('aria-label', password.placeholder);
    password.addEventListener('keydown', (event) => {
      event.stopPropagation();
    });

    const submit = document.createElement('button');
    submit.textContent = t('auth.login');
    submit.type = 'submit';
    submit.className = 'desktop-login-submit';

    if (usernameLabel) form.append(name);
    form.append(password);
    const remember = document.createElement('input');
    remember.type = 'checkbox';
    if (saveLabel) {
      const label = document.createElement('label');
      label.className = 'desktop-remember';
      label.append(remember, saveLabel);
      form.append(label);
    }
    form.append(submit);

    const abort = (): void => {
      password.value = '';
      form.remove();
      reject(new Error('Closed'));
    };
    form.onsubmit = (event) => {
      event.preventDefault();
      signal.removeEventListener('abort', abort);
      resolve({
        login: { username: name.value.trim(), password: password.value },
        remember: remember.checked,
      });
      password.value = '';
      form.remove();
    };
    signal.addEventListener('abort', abort, { once: true });
    stage.append(form);
    (usernameLabel ? name : password).focus();
  });
}

async function requestVncLogin(
  stage: HTMLElement,
  peer: SidebarRemotePeer,
  account: boolean,
  signal: AbortSignal,
): Promise<{ login: DesktopLogin; save?: () => void }> {
  const profile = await vncProfile(peer, account, signal);
  if (profile?.exists) {
    const login = await promptVncVault(stage, profile, signal);
    if (login) return { login };
  }
  const mac = account && /^macOS\b/i.test(peer.os ?? '');
  const { login, remember } = await requestLogin(
    stage,
    mac ? 'macOS' : 'VNC',
    account ? t(mac ? 'desktop.macUser' : 'auth.username') : null,
    signal,
    profile ? t(profile.exists ? 'desktop.updateLogin' : 'desktop.saveLogin') : undefined,
  );
  if (!remember || !profile) return { login };
  return {
    login,
    save: () => {
      void promptVncVault(stage, profile, signal, login);
    },
  };
}

function extractSafeErrorMessage(err: unknown, protocol: DesktopProtocol): string {
  const fallback = `${t('auth.connectionError')} · ${protocol.toUpperCase()} ${protocol === 'rdp' ? '3389' : '5900'}`;
  if (!(err instanceof Error)) return fallback;
  const msg = err.message.trim();
  if (!msg || msg === 'Closed' || msg.length > 180) return fallback;
  return msg;
}

export function openDesktop(peer: SidebarRemotePeer, protocol: DesktopProtocol): void {
  closeSidebar();
  const id = `${protocol}:${peer.nodeId}`;
  const existing = sessions.get(id);
  if (existing) {
    existing.show();
    return;
  }

  ensureWorkspace();
  const title = `${protocol.toUpperCase()} · ${peer.name || t('sessionLauncher.localTargetTitle')}`;
  const stage = document.createElement('div');
  stage.className = 'desktop-stage';

  const host = document.createElement('div');
  host.className = 'desktop-host';

  const message = document.createElement('div');
  message.className = 'desktop-message';
  message.setAttribute('role', 'status');

  stage.append(host, message);
  stagesEl?.appendChild(stage);

  let controller = new AbortController();

  const entry: DesktopEntry = {
    id,
    nodeId: peer.nodeId,
    protocol,
    title,
    stage,
    host,
    resolution: protocol === 'vnc' && /^macOS\b/i.test(peer.os ?? '') ? 'auto' : null,
    connected: false,
    statusText: t('appServerControl.status.connecting'),
    controls: null,
    show,
    reconnect: () => {
      controller.abort();
      host.replaceChildren();
      void start();
    },
    close,
  };

  function show(): void {
    activeId = id;
    workspaceVisible = true;
    hideOtherWorkspaceViews();
    if (workspaceEl) workspaceEl.classList.remove('hidden');
    if (stagesEl) {
      for (const el of stagesEl.querySelectorAll<HTMLElement>('.desktop-stage')) {
        el.hidden = el !== stage;
      }
    }
    syncToolbar();
    notifyListeners();
    window.requestAnimationFrame(() => {
      entry.controls?.resize?.();
      stage.querySelector<HTMLInputElement>('input')?.focus();
    });
  }

  function close(): void {
    controller.abort();
    stage.remove();
    sessions.delete(id);
    const next = sessions.values().next().value;
    if (next) {
      next.show();
    } else {
      activeId = '';
      workspaceVisible = false;
      workspaceEl?.classList.add('hidden');
      restoreUnderlyingWorkspace();
      notifyListeners();
    }
  }

  async function start(): Promise<void> {
    controller = new AbortController();
    const { signal } = controller;
    entry.connected = false;
    entry.controls = null;
    entry.statusText = t('appServerControl.status.connecting');
    message.textContent = entry.statusText;
    syncToolbar();
    notifyListeners();

    const query = new URLSearchParams({ protocol, peer: peer.nodeId });
    if (entry.resolution === 'auto' && host.clientWidth && host.clientHeight) {
      const density = window.devicePixelRatio || 1;
      query.set('viewWidth', String(Math.ceil(host.clientWidth * density)));
      query.set('viewHeight', String(Math.ceil(host.clientHeight * density)));
    }
    let failureReason: string | null = null;
    let saveLogin: (() => void) | undefined;
    try {
      const client = (await import(
        wrapConnectWorkspaceUrl(
          '/js/desktop-' + protocol + '.js?v=' + encodeURIComponent(ASSET_VERSION),
        )
      )) as { connect: DesktopClient };
      if (signal.aborted) return;
      await client.connect({
        host,
        signal,
        url: createWsUrl('/ws/desktop?' + query.toString()),
        credentials: async (user) => {
          message.textContent = '';
          entry.statusText = t('auth.login');
          syncToolbar();
          const result =
            protocol === 'rdp'
              ? await requestLogin(
                  stage,
                  'Remote Desktop Sign-In',
                  user ? 'User or DOMAIN\\User' : null,
                  signal,
                )
              : await requestVncLogin(stage, peer, user, signal);
          signal.throwIfAborted();
          saveLogin = 'save' in result ? result.save : undefined;
          entry.statusText = t('appServerControl.status.connecting');
          message.textContent = entry.statusText;
          syncToolbar();
          return result.login;
        },
        loginFailed: () => {
          failureReason = t('auth.loginFailed');
        },
        connected: (controls) => {
          if (signal.aborted) return;
          entry.connected = true;
          if (protocol === 'vnc') failureReason = t('desktop.vncDisconnected');
          entry.controls = controls ?? null;
          entry.statusText = t('agentSession.connected');
          message.textContent = '';
          syncToolbar();
          notifyListeners();
          saveLogin?.();
          saveLogin = undefined;
        },
      });
    } catch (err) {
      if (!signal.aborted) {
        failureReason = extractSafeErrorMessage(err, protocol);
      }
    } finally {
      if (!signal.aborted) {
        controller.abort();
        entry.connected = false;
        entry.controls = null;
        entry.statusText = t('connect.sidebar.closed');
        host.replaceChildren();
        const text = document.createElement('span');
        text.textContent =
          failureReason ??
          `${t('auth.connectionError')} · ${protocol.toUpperCase()} ${protocol === 'rdp' ? '3389' : '5900'}`;
        message.replaceChildren(
          text,
          makeButton(t('actionGraphs.connect'), () => {
            void start();
          }),
        );
        syncToolbar();
        notifyListeners();
      }
    }
  }

  sessions.set(id, entry);
  show();
  void start();
}
