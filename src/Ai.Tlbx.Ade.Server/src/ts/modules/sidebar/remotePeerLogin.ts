import { openDesktop } from './desktop';
import { showAlert } from '../../utils/dialog';
import { t } from '../i18n';
import {
  getSidebarLocalServer,
  getSidebarRemotePeers,
  updateRemotePeerLogin,
  type SidebarRemotePeer,
} from './remotePeersState';

export function createPeerLogin(peer: SidebarRemotePeer): HTMLFormElement {
  const form = document.createElement('form');
  form.className = 'sidebar-peer-login';
  const password = document.createElement('input');
  password.type = 'password';
  password.autocomplete = 'off';
  password.required = true;
  password.placeholder = t('auth.password');
  password.setAttribute('aria-label', peer.name + ' · ' + password.placeholder);
  const submit = document.createElement('button');
  submit.type = 'submit';
  submit.textContent = t('auth.login');
  const error = document.createElement('span');
  error.setAttribute('role', 'alert');
  form.append(password, submit, error);
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    if (submit.disabled) return;
    submit.disabled = true;
    error.textContent = '';
    const attempt = updateRemotePeerLogin(peer.nodeId, password.value);
    password.value = '';
    void attempt
      .then((ok) => {
        if (!ok) error.textContent = t('auth.loginFailed');
      })
      .catch(() => {
        error.textContent = t('auth.connectionError');
      })
      .finally(() => {
        submit.disabled = false;
        if (error.textContent) password.focus();
      });
  });
  return form;
}

function canLogOut(peer: SidebarRemotePeer): boolean {
  return peer.online && peer.requiresLogin === false;
}

export function patchPeerMenu(header: HTMLButtonElement, peer: SidebarRemotePeer): void {
  if (canLogOut(peer)) {
    header.setAttribute('aria-haspopup', 'menu');
  } else {
    header.removeAttribute('aria-haspopup');
    header.parentElement
      ?.querySelector<HTMLElement>('.sidebar-peer-menu:popover-open')
      ?.hidePopover();
  }
}

export function bindPeerMenu(header: HTMLButtonElement, nodeId: string): void {
  let hold: number | undefined;
  let suppressClick = false;
  let originX = 0;
  let originY = 0;
  const cancelHold = (): void => {
    window.clearTimeout(hold);
    hold = undefined;
  };

  const currentPeer = (): SidebarRemotePeer | undefined =>
    !nodeId
      ? {
          ...getSidebarLocalServer(),
          nodeId,
          online: true,
          version: null,
          sessionCount: 0,
          needsAttention: false,
        }
      : getSidebarRemotePeers().find((p) => p.nodeId === nodeId && canLogOut(p));

  const open = (x: number, y: number): void => {
    cancelHold();
    const peer = currentPeer();
    if (
      !peer ||
      !header.isConnected ||
      header.parentElement?.querySelector('.sidebar-peer-menu:popover-open')
    )
      return;

    const menu = document.createElement('div');
    menu.className = 'sidebar-peer-menu';
    menu.popover = 'auto';
    menu.setAttribute('role', 'menu');
    menu.setAttribute('aria-label', peer.name);
    const action = (label: string, run: () => void): void => {
      const item = document.createElement('button');
      item.type = 'button';
      item.setAttribute('role', 'menuitem');
      item.textContent = label;
      item.addEventListener('click', () => {
        menu.hidePopover();
        if (currentPeer()) run();
      });
      menu.append(item);
    };
    action(t('sidebar.newTerminal'), () => {
      document.dispatchEvent(new CustomEvent('tlbx-new-session-on-device', { detail: nodeId }));
    });
    const os = peer.os ?? '';
    if (/^win(?:dows|\d|\s)/i.test(os))
      action('RDP', () => {
        openDesktop(peer, 'rdp');
      });
    if (/^(?:linux|macOS)\b/i.test(os))
      action('VNC', () => {
        openDesktop(peer, 'vnc');
      });
    const logout = document.createElement('button');
    logout.type = 'button';
    logout.setAttribute('role', 'menuitem');
    logout.textContent = t('settings.security.logout');
    logout.addEventListener('click', () => {
      menu.hidePopover();
      if (!currentPeer()) return;
      void updateRemotePeerLogin(nodeId, null)
        .catch(() => false)
        .then(async (ok) => {
          if (!ok) await showAlert(t('auth.connectionError'));
        });
    });
    menu.addEventListener('keydown', (event) => {
      event.stopPropagation();
      if (event.key === 'Escape') {
        event.preventDefault();
        menu.hidePopover();
        header.focus({ preventScroll: true });
      }
    });
    menu.addEventListener('focusout', (event) => {
      if (event.relatedTarget instanceof Node && menu.contains(event.relatedTarget)) return;
      if (menu.matches(':popover-open')) menu.hidePopover();
    });
    menu.addEventListener('toggle', () => {
      if (!menu.matches(':popover-open')) menu.remove();
    });
    if (nodeId) menu.append(logout);
    header.after(menu);
    menu.showPopover();
    const rect = menu.getBoundingClientRect();
    menu.style.left = `${Math.max(4, Math.min(x, innerWidth - rect.width - 4))}px`;
    menu.style.top = `${Math.max(4, Math.min(y, innerHeight - rect.height - 4))}px`;
    menu.querySelector('button')?.focus({ preventScroll: true });
  };

  header.addEventListener('contextmenu', (event) => {
    if (!currentPeer()) return;
    event.preventDefault();
    event.stopPropagation();
    if (hold !== undefined) suppressClick = true;
    open(event.clientX, event.clientY);
  });
  header.addEventListener('keydown', (event) => {
    if (!(event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) || !currentPeer())
      return;
    event.preventDefault();
    event.stopPropagation();
    const rect = header.getBoundingClientRect();
    open(rect.left + 8, rect.bottom);
  });
  header.addEventListener('pointerdown', (event) => {
    cancelHold();
    suppressClick = false;
    if (event.pointerType !== 'touch' || !event.isPrimary || !currentPeer()) return;
    originX = event.clientX;
    originY = event.clientY;
    hold = window.setTimeout(() => {
      suppressClick = true;
      open(originX, originY);
    }, 500);
  });
  header.addEventListener('pointermove', (event) => {
    if (Math.hypot(event.clientX - originX, event.clientY - originY) > 10) cancelHold();
  });
  header.addEventListener('pointerup', cancelHold);
  header.addEventListener('pointercancel', cancelHold);
  header.addEventListener(
    'click',
    (event) => {
      if (suppressClick && event.detail > 0) {
        event.preventDefault();
        event.stopImmediatePropagation();
      }
      suppressClick = false;
    },
    true,
  );
}
