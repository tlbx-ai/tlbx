import { ASSET_VERSION } from '../../constants';
import { dom } from '../../state';
import { $activeSessionId, $sessionList, getSession } from '../../stores';
import { createWsUrl } from '../../utils/websocket';
import { t } from '../i18n';
import { getLayoutRoot, isLayoutActive } from '../layout';
import { wrapConnectWorkspaceUrl } from '../web/connectPreview';
import { closeSidebar } from './collapse';
import {
  createDesktopTab,
  createTabBarShell,
  setActiveTab,
  setTabLabel,
} from '../sessionTabs/tabBar';
import {
  getActiveTab,
  onTabActivated,
  onTabDeactivated,
  refreshDesktopTabs,
  returnFromDesktop,
} from '../sessionTabs/tabManager';
import {
  desktopProtocol,
  desktopTabTitle,
  getDesktopTarget,
  getSidebarServer,
  type DesktopProtocol,
  type SidebarRemotePeer,
} from './remotePeersState';
import {
  formatRdpSettingsSummary,
  loadRdpSettings,
  saveRdpSettings,
  type RdpColorDepth,
  type RdpSessionSettings,
} from './rdpSettings';
import {
  getPreferredDesktopUsername,
  getRememberedDesktopUsernames,
  rememberDesktopUsername,
  removeRememberedDesktopUsername,
} from './desktopUsernames';
import { desktopProfile, promptDesktopVault } from './vncVault';

export interface DesktopLogin {
  username: string;
  password: string;
}

export interface DesktopConnectedControls {
  ctrlAltDel?: () => void;
  resize?: () => void;
  updateVisibility?: () => void;
  isAudioMuted?: () => boolean;
  toggleAudioMute?: () => void;
}

export type DesktopClient = (options: {
  host: HTMLElement;
  url: string;
  signal: AbortSignal;
  credentials: (user: boolean) => Promise<DesktopLogin>;
  loginFailed: () => void;
  connected: (controls?: DesktopConnectedControls) => void;
}) => Promise<void>;

export interface ActiveDesktopInfo {
  protocol: DesktopProtocol;
  connected: boolean;
  visible: boolean;
}

interface DesktopEntry {
  nodeId: string;
  protocol: DesktopProtocol;
  sessionId: string | null;
  stage: HTMLElement;
  resolution: 'auto' | 'original' | null;
  connected: boolean;
  controls: DesktopConnectedControls | null;
  reconnect: () => void;
  close: () => void;
}

// A desktop belongs to the computer. Its live client follows the tab that owns it.
const sessions = new Map<string, DesktopEntry>();
const listeners = new Set<() => void>();
let standalone: DesktopEntry | null = null;
let selectDesktopTab: (id: string) => void;

function updateDesktopVisibility(): void {
  for (const entry of sessions.values()) entry.controls?.updateVisibility?.();
}

function notifyListeners(): void {
  updateDesktopVisibility();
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
  const id = $activeSessionId.get();
  return !!standalone || (!!id && getActiveTab(id) === 'desktop');
}

function isVisible(entry: DesktopEntry): boolean {
  if (standalone) return entry === standalone;
  return (
    !!entry.sessionId &&
    entry.sessionId === $activeSessionId.get() &&
    getActiveTab(entry.sessionId) === 'desktop'
  );
}

export function getActiveDesktopForPeer(nodeId: string): ActiveDesktopInfo | null {
  const entry = sessions.get(nodeId);
  return entry
    ? { protocol: entry.protocol, connected: entry.connected, visible: isVisible(entry) }
    : null;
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
  const entry = sessions.get(nodeId);
  const peer = getSidebarServer(nodeId);
  if (!entry || !peer || isVisible(entry)) return false;
  openDesktop(peer, entry.protocol);
  return true;
}

export function hideStandaloneDesktop(): void {
  if (!standalone) return;
  standalone.stage.parentElement?.classList.add('hidden');
  standalone = null;
  restoreUnderlyingWorkspace();
  notifyListeners();
}

export function getStandaloneDesktop(): Pick<DesktopEntry, 'nodeId' | 'protocol'> | null {
  return standalone;
}

export function refreshDesktopPeers(): void {
  for (const entry of sessions.values()) {
    const peer = getSidebarServer(entry.nodeId);
    if (!peer || desktopProtocol(peer) !== entry.protocol) entry.close();
  }
  refreshDesktopTabs();
}

function makeButton(label: string, action: () => void): HTMLButtonElement {
  const el = document.createElement('button');
  el.type = 'button';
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

export function addDesktopActions(
  nodeId: string,
  action: (label: string, run: () => void) => void,
): void {
  const entry = sessions.get(nodeId);
  if (!entry) return;
  if (!isVisible(entry)) {
    action(entry.protocol.toUpperCase() + ' · ' + t('dialog.close'), entry.close);
    return;
  }
  if (entry.controls?.ctrlAltDel) action('Ctrl+Alt+Del', entry.controls.ctrlAltDel);
  if (entry.controls?.toggleAudioMute) {
    const muted = entry.controls.isAudioMuted?.() ?? false;
    action(muted ? 'Unmute Audio' : 'Mute Audio', () => {
      entry.controls?.toggleAudioMute?.();
    });
  }
  if (entry.protocol === 'rdp') {
    action('RDP Settings…', () => {
      openRdpSettingsOverlay(entry);
    });
  }
  action(t(entry.connected ? 'desktop.reconnect' : 'actionGraphs.connect'), entry.reconnect);
  if (entry.resolution) {
    action(
      t(entry.resolution === 'original' ? 'desktop.connectFit' : 'desktop.connectOriginal'),
      () => {
        entry.resolution = entry.resolution === 'auto' ? 'original' : 'auto';
        entry.reconnect();
      },
    );
  }
  if (document.fullscreenEnabled) {
    action(t('topbar.fullscreen'), () => {
      void entry.stage.requestFullscreen().catch(() => {});
    });
  }
  action(t('dialog.close'), entry.close);
}

export function initDesktopTabs(select: (id: string) => void): void {
  selectDesktopTab = select;
  onTabActivated('desktop', (id, panel) => {
    const target = getDesktopTarget(getSession(id));
    if (!target) {
      returnFromDesktop(id);
      return;
    }
    showDesktop(target.peer, target.protocol, id, panel);
  });
  // Deactivation callbacks run before the next tab is marked active.
  onTabDeactivated('desktop', () => {
    queueMicrotask(notifyListeners);
  });
  $sessionList.subscribe(() => {
    for (const entry of sessions.values()) {
      if (entry.sessionId && !getSession(entry.sessionId)) entry.close();
    }
  });
  $activeSessionId.subscribe((id) => {
    // Let the session wrappers finish moving before checking their visibility.
    if (sessions.size) queueMicrotask(updateDesktopVisibility);
    if (!id || getActiveTab(id) !== 'desktop') return;
    const target = getDesktopTarget(getSession(id));
    const entry = target && sessions.get(target.peer.nodeId);
    if (entry) focusDesktop(entry);
  });
}

function focusDesktop(entry: DesktopEntry): void {
  requestAnimationFrame(() => {
    if (!isVisible(entry)) return;
    entry.controls?.resize?.();
    const target = entry.stage.querySelector('input') ?? entry.stage.querySelector('canvas');
    target?.focus({ preventScroll: true });
  });
}

function buildRdpOptionsEditor(
  initial: RdpSessionSettings,
  onChange: (next: RdpSessionSettings) => void,
): { container: HTMLElement; read: () => RdpSessionSettings } {
  const container = document.createElement('div');
  container.className = 'desktop-rdp-fields';

  const colorRow = document.createElement('label');
  colorRow.className = 'desktop-rdp-field';
  const colorLabel = document.createElement('span');
  colorLabel.textContent = 'Color depth';
  const colorSelect = document.createElement('select');
  colorSelect.setAttribute('aria-label', 'Color depth');
  for (const bpp of [16, 24, 32] as const) {
    const opt = document.createElement('option');
    opt.value = String(bpp);
    opt.textContent =
      bpp === 16 ? '16-bit (lowest bandwidth)' : bpp === 24 ? '24-bit (balanced)' : '32-bit (full)';
    opt.selected = initial.colorDepth === bpp;
    colorSelect.append(opt);
  }
  colorRow.append(colorLabel, colorSelect);
  container.append(colorRow);

  const checksWrap = document.createElement('div');
  checksWrap.className = 'desktop-rdp-checks';

  const makeCheck = (labelText: string, checked: boolean): HTMLInputElement => {
    const row = document.createElement('label');
    row.className = 'desktop-remember';
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.checked = checked;
    row.append(input, labelText);
    checksWrap.append(row);
    return input;
  };

  const animationsInput = makeCheck('UI animations & window drag', initial.animations);
  const wallpaperInput = makeCheck('Desktop wallpaper', initial.wallpaper);
  const fontSmoothingInput = makeCheck('Font smoothing (ClearType)', initial.fontSmoothing);
  const h264Input = makeCheck('H.264 video acceleration', initial.h264);
  const audioInput = makeCheck('Audio playback (remote → browser)', initial.audioPlayback);
  container.append(checksWrap);

  const micHint = document.createElement('div');
  micHint.className = 'desktop-rdp-hint';
  micHint.textContent = 'Microphone input is not yet supported by IronRDP web.';
  container.append(micHint);

  const read = (): RdpSessionSettings => {
    const parsedDepth = Number(colorSelect.value);
    const colorDepth: RdpColorDepth =
      parsedDepth === 16 || parsedDepth === 24 || parsedDepth === 32 ? parsedDepth : 24;
    return {
      colorDepth,
      animations: animationsInput.checked,
      wallpaper: wallpaperInput.checked,
      fontSmoothing: fontSmoothingInput.checked,
      h264: h264Input.checked,
      audioPlayback: audioInput.checked,
    };
  };

  const emit = (): void => {
    onChange(read());
  };
  colorSelect.onchange = emit;
  animationsInput.onchange = emit;
  wallpaperInput.onchange = emit;
  fontSmoothingInput.onchange = emit;
  h264Input.onchange = emit;
  audioInput.onchange = emit;

  return { container, read };
}

function openRdpSettingsOverlay(entry: DesktopEntry): void {
  entry.stage.querySelector('.desktop-rdp-settings-form')?.remove();

  const form = document.createElement('form');
  form.className = 'desktop-login desktop-rdp-settings-form';
  form.onkeydown = (event) => {
    event.stopPropagation();
    if (event.key === 'Escape') {
      event.preventDefault();
      form.remove();
      focusDesktop(entry);
    }
  };

  const heading = document.createElement('div');
  heading.className = 'desktop-login-title';
  heading.textContent = 'RDP Session Settings';
  form.append(heading);

  const editor = buildRdpOptionsEditor(loadRdpSettings(), () => {});
  form.append(editor.container);

  const actions = document.createElement('div');
  actions.className = 'desktop-rdp-settings-actions';
  const cancelBtn = makeButton(t('dialog.cancel'), () => {
    form.remove();
    focusDesktop(entry);
  });
  const applyBtn = document.createElement('button');
  applyBtn.type = 'submit';
  applyBtn.className = 'desktop-login-submit';
  applyBtn.textContent = entry.connected ? 'Save & Reconnect' : 'Save';
  actions.append(cancelBtn, applyBtn);
  form.append(actions);

  form.onsubmit = (event) => {
    event.preventDefault();
    saveRdpSettings(editor.read());
    form.remove();
    if (entry.connected) {
      entry.reconnect();
    } else {
      focusDesktop(entry);
    }
  };

  entry.stage.append(form);
  applyBtn.focus();
}

function requestLogin(
  stage: HTMLElement,
  peerNodeId: string,
  protocol: DesktopProtocol,
  title: string,
  usernameLabel: string | null,
  signal: AbortSignal,
  cancel: () => void,
  saveLabel?: string,
  includeRdpOptions = false,
): Promise<{ login: DesktopLogin; remember: boolean }> {
  signal.throwIfAborted();
  return new Promise((resolve, reject) => {
    const form = document.createElement('form');
    form.className = 'desktop-login';
    form.autocomplete = 'off';
    form.onkeydown = (event) => {
      event.stopPropagation();
      if (event.key === 'Escape') {
        event.preventDefault();
        cancel();
      }
    };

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

    const password = document.createElement('input');
    password.type = 'password';
    password.required = true;
    password.autocomplete = 'off';
    password.placeholder = t('auth.password');
    password.setAttribute('aria-label', password.placeholder);

    const submit = document.createElement('button');
    submit.textContent = t('auth.login');
    submit.type = 'submit';
    submit.className = 'desktop-login-submit';

    let prefilledUsername = false;
    if (usernameLabel) {
      const preferred = getPreferredDesktopUsername(protocol, peerNodeId);
      if (preferred) {
        name.value = preferred;
        prefilledUsername = true;
      }

      const listId = `desktop-usernames-${protocol}-${Math.random().toString(36).slice(2, 8)}`;
      const datalist = document.createElement('datalist');
      datalist.id = listId;
      name.setAttribute('list', listId);

      const suggestionsRow = document.createElement('div');
      suggestionsRow.className = 'desktop-username-suggestions';
      suggestionsRow.setAttribute('aria-label', t('desktop.savedUsernames'));

      const renderSuggestions = (): void => {
        const candidates = getRememberedDesktopUsernames(protocol, peerNodeId);
        datalist.replaceChildren();
        suggestionsRow.replaceChildren();
        for (const candidate of candidates) {
          const opt = document.createElement('option');
          opt.value = candidate;
          datalist.append(opt);
        }
        if (candidates.length === 0) {
          suggestionsRow.hidden = true;
          return;
        }
        suggestionsRow.hidden = false;
        for (const candidate of candidates.slice(0, 6)) {
          const chip = document.createElement('span');
          chip.className = 'desktop-username-chip';
          const pick = document.createElement('button');
          pick.type = 'button';
          pick.className = 'desktop-username-chip-pick';
          pick.textContent = candidate;
          pick.onclick = () => {
            name.value = candidate;
            password.focus();
          };
          const remove = document.createElement('button');
          remove.type = 'button';
          remove.className = 'desktop-username-chip-remove';
          remove.textContent = '×';
          remove.setAttribute('aria-label', t('desktop.removeUsername'));
          remove.onclick = () => {
            removeRememberedDesktopUsername(protocol, peerNodeId, candidate);
            if (name.value.trim().toLowerCase() === candidate.toLowerCase()) {
              name.value = getPreferredDesktopUsername(protocol, peerNodeId);
            }
            renderSuggestions();
          };
          chip.append(pick, remove);
          suggestionsRow.append(chip);
        }
      };
      renderSuggestions();
      form.append(name, datalist, suggestionsRow);
    }

    form.append(password);
    const remember = document.createElement('input');
    remember.type = 'checkbox';
    if (saveLabel) {
      const label = document.createElement('label');
      label.className = 'desktop-remember';
      label.append(remember, saveLabel);
      form.append(label);
    }
    if (includeRdpOptions) {
      const currentSettings = loadRdpSettings();
      const details = document.createElement('details');
      details.className = 'desktop-rdp-options';
      const summary = document.createElement('summary');
      summary.textContent = `Display & Audio · ${formatRdpSettingsSummary(currentSettings)}`;
      const editor = buildRdpOptionsEditor(currentSettings, (next) => {
        const saved = saveRdpSettings(next);
        summary.textContent = `Display & Audio · ${formatRdpSettingsSummary(saved)}`;
      });
      details.append(summary, editor.container);
      form.append(details);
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
      const trimmedUser = name.value.trim();
      if (usernameLabel && trimmedUser) {
        rememberDesktopUsername(protocol, peerNodeId, trimmedUser);
      }
      resolve({
        login: { username: trimmedUser, password: password.value },
        remember: remember.checked,
      });
      password.value = '';
      form.remove();
    };
    signal.addEventListener('abort', abort, { once: true });
    stage.append(form);
    (usernameLabel && !prefilledUsername ? name : password).focus();
  });
}

function desktopLoginMeta(
  peer: SidebarRemotePeer,
  protocol: DesktopProtocol,
  account: boolean,
): { title: string; usernameLabel: string | null } {
  if (protocol === 'rdp') {
    return {
      title: 'Remote Desktop Sign-In',
      usernameLabel: account ? 'User or DOMAIN\\User' : null,
    };
  }
  const mac = account && /^macOS\b/i.test(peer.os ?? '');
  return {
    title: mac ? 'macOS' : 'VNC',
    usernameLabel: account ? t(mac ? 'desktop.macUser' : 'auth.username') : null,
  };
}

async function requestDesktopLogin(
  stage: HTMLElement,
  peer: SidebarRemotePeer,
  protocol: DesktopProtocol,
  account: boolean,
  signal: AbortSignal,
  cancel: () => void,
): Promise<{ login: DesktopLogin; save?: () => void }> {
  const profile = await desktopProfile(peer, protocol, account, signal);
  if (profile?.exists) {
    const login = await promptDesktopVault(stage, profile, signal);
    if (login) {
      if (account && login.username.trim()) {
        rememberDesktopUsername(protocol, peer.nodeId, login.username.trim());
      }
      return { login };
    }
  }
  const { title, usernameLabel } = desktopLoginMeta(peer, protocol, account);
  const saveLabel = profile
    ? t(profile.exists ? 'desktop.updateLogin' : 'desktop.saveLogin')
    : undefined;
  const { login, remember } = await requestLogin(
    stage,
    peer.nodeId,
    protocol,
    title,
    usernameLabel,
    signal,
    cancel,
    saveLabel,
    protocol === 'rdp',
  );
  if (!remember || !profile) return { login };
  return {
    login,
    save: () => {
      void promptDesktopVault(stage, profile, signal, login);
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
  const entry = sessions.get(peer.nodeId);
  const candidates = $sessionList
    .get()
    .filter((s) => s.id && (s.originPeerNodeId ?? '') === peer.nodeId);
  const session =
    candidates.find((s) => s.id === $activeSessionId.get()) ??
    candidates.find((s) => s.id === entry?.sessionId) ??
    candidates[0];
  if (session?.id) {
    selectDesktopTab(session.id);
    return;
  }

  // A computer header is also a launch point when there is no shell or agent session.
  hideStandaloneDesktop();
  hideOtherWorkspaceViews();
  const workspace = document.createElement('section');
  workspace.className = 'desktop-workspace';
  const bar = createTabBarShell();
  bar.append(
    createDesktopTab(
      () => peer.nodeId,
      () => {
        if (standalone) focusDesktop(standalone);
      },
    ),
  );
  setTabLabel(bar, 'desktop', protocol.toUpperCase(), desktopTabTitle(peer, protocol));
  setActiveTab(bar, 'desktop');
  workspace.append(bar);
  dom.terminalsArea?.append(workspace);
  showDesktop(peer, protocol, null, workspace);
}

function showDesktop(
  peer: SidebarRemotePeer,
  protocol: DesktopProtocol,
  sessionId: string | null,
  panel: HTMLElement,
): void {
  const existing = sessions.get(peer.nodeId);
  const entry = existing ?? createDesktop(peer, protocol);
  if (entry.sessionId && entry.sessionId !== sessionId) returnFromDesktop(entry.sessionId);
  const previous = entry.stage.parentElement;
  if (previous !== panel) {
    panel.append(entry.stage);
    if (previous?.classList.contains('desktop-workspace')) previous.remove();
  }
  entry.sessionId = sessionId;
  if (!sessionId) standalone = entry;
  else if (standalone === entry) standalone = null;
  notifyListeners();
  if (!existing) entry.reconnect();
  focusDesktop(entry);
}

function createDesktop(peer: SidebarRemotePeer, protocol: DesktopProtocol): DesktopEntry {
  const stage = document.createElement('div');
  stage.className = 'desktop-stage';

  const host = document.createElement('div');
  host.className = 'desktop-host';

  const message = document.createElement('div');
  message.className = 'desktop-message';
  message.setAttribute('role', 'status');

  stage.append(host, message);

  let controller = new AbortController();

  const entry: DesktopEntry = {
    nodeId: peer.nodeId,
    protocol,
    sessionId: null,
    stage,
    resolution: protocol === 'vnc' && /^macOS\b/i.test(peer.os ?? '') ? 'auto' : null,
    connected: false,
    controls: null,
    reconnect: () => {
      controller.abort();
      host.replaceChildren();
      void start();
    },
    close,
  };

  function close(): void {
    controller.abort();
    sessions.delete(peer.nodeId);
    if (standalone === entry) hideStandaloneDesktop();
    if (entry.sessionId) returnFromDesktop(entry.sessionId);
    else stage.parentElement?.remove();
    stage.remove();
    notifyListeners();
  }

  async function start(): Promise<void> {
    controller = new AbortController();
    const { signal } = controller;
    entry.connected = false;
    entry.controls = null;
    message.textContent = t('appServerControl.status.connecting');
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
          const result = await requestDesktopLogin(stage, peer, protocol, user, signal, close);
          signal.throwIfAborted();
          saveLogin = result.save;
          message.textContent = t('appServerControl.status.connecting');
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
          message.textContent = '';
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
        notifyListeners();
      }
    }
  }

  sessions.set(peer.nodeId, entry);
  return entry;
}
