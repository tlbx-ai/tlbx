import { ASSET_VERSION } from '../../constants';
import { createWsUrl } from '../../utils/websocket';
import { t } from '../i18n';
import { wrapConnectWorkspaceUrl } from '../web/connectPreview';
import type { SidebarRemotePeer } from './remotePeersState';

interface Login {
  username: string;
  password: string;
}
export type DesktopClient = (options: {
  host: HTMLElement;
  url: string;
  signal: AbortSignal;
  credentials: (user: boolean) => Promise<Login>;
  connected: () => void;
}) => Promise<void>;

type Protocol = 'rdp' | 'vnc';
const tabs = new Map<string, { show: () => void; close: () => void }>();
const panel = document.createElement('dialog');
panel.className = 'desktop-panel';
const bar = document.createElement('div');
bar.className = 'desktop-bar';
const strip = document.createElement('div');
strip.className = 'desktop-tabs';

function button(label: string, action: () => void): HTMLButtonElement {
  const el = document.createElement('button');
  el.type = 'button';
  el.textContent = label;
  el.onclick = action;
  return el;
}

function requestLogin(stage: HTMLElement, user: boolean, signal: AbortSignal): Promise<Login> {
  return new Promise((resolve, reject) => {
    const form = document.createElement('form');
    form.className = 'desktop-login';
    const name = document.createElement('input');
    name.placeholder = 'User / DOMAIN\\User';
    name.autocomplete = 'off';
    name.required = user;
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
    if (user) form.append(name);
    form.append(password, submit);
    form.onsubmit = (event) => {
      event.preventDefault();
      resolve({ username: name.value, password: password.value });
      password.value = '';
      form.remove();
    };
    signal.addEventListener(
      'abort',
      () => {
        password.value = '';
        form.remove();
        reject(new Error('Closed'));
      },
      { once: true },
    );
    stage.append(form);
    (user ? name : password).focus();
  });
}

let active = '';
const restore = button('', () => {
  tabs.get(active)?.show();
});
restore.className = 'desktop-restore';
restore.hidden = true;
function initPanel(): void {
  if (panel.isConnected) return;
  const full = button(t('topbar.fullscreen'), () => {
    void (
      document.fullscreenElement
        ? document.exitFullscreen()
        : document.documentElement.requestFullscreen()
    ).catch(() => {});
  });
  full.hidden = !document.fullscreenEnabled;
  const minimize = button('−', () => {
    restore.textContent = panel.getAttribute('aria-label') ?? 'Desktop';
    restore.hidden = false;
    panel.close();
  });
  minimize.title = 'tlbx';
  bar.append(
    strip,
    full,
    minimize,
    button(t('dialog.close'), () => tabs.get(active)?.close()),
  );
  panel.append(bar);
  panel.oncancel = (event) => {
    event.preventDefault();
  };
  document.body.append(panel, restore);
}

export function openDesktop(peer: SidebarRemotePeer, protocol: Protocol): void {
  const id = protocol + ':' + peer.nodeId;
  const existing = tabs.get(id);
  if (existing) {
    existing.show();
    return;
  }
  initPanel();
  const title =
    protocol.toUpperCase() + ' · ' + (peer.name || t('sessionLauncher.localTargetTitle'));
  const stage = document.createElement('section');
  stage.className = 'desktop-stage';
  const host = document.createElement('div');
  host.className = 'desktop-host';
  const message = document.createElement('div');
  message.className = 'desktop-message';
  message.setAttribute('role', 'status');
  stage.append(host, message);
  panel.append(stage);
  let controller: AbortController;
  const tab = button(title, show);
  strip.append(tab);
  function show(): void {
    active = id;
    restore.hidden = true;
    for (const item of strip.children) item.setAttribute('aria-pressed', String(item === tab));
    for (const el of panel.querySelectorAll<HTMLElement>('.desktop-stage'))
      el.hidden = el !== stage;
    panel.setAttribute('aria-label', title);
    if (!panel.open) panel.showModal();
    stage.querySelector('input')?.focus();
  }
  function close(): void {
    controller.abort();
    stage.remove();
    tab.remove();
    tabs.delete(id);
    const next = tabs.values().next().value;
    if (next) next.show();
    else panel.close();
  }
  async function start(): Promise<void> {
    controller = new AbortController();
    const { signal } = controller;
    message.textContent = t('appServerControl.status.connecting');
    const query = new URLSearchParams({ protocol, peer: peer.nodeId });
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
          const data = await requestLogin(stage, user, signal);
          message.textContent = t('appServerControl.status.connecting');
          return data;
        },
        connected: () => {
          message.textContent = '';
        },
      });
    } catch {
      // Avoid displaying raw protocol exceptions or credential-bearing request data.
    } finally {
      if (!signal.aborted) {
        controller.abort();
        host.replaceChildren();
        message.replaceChildren(
          t('auth.connectionError') +
            ' · ' +
            protocol.toUpperCase() +
            ' ' +
            (protocol === 'rdp' ? '3389' : '5900'),
          button(t('actionGraphs.connect'), () => {
            void start();
          }),
        );
      }
    }
  }
  tabs.set(id, { show, close });
  show();
  void start();
}
