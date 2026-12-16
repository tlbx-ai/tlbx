import { showAlert } from '../../utils/dialog';
import { t } from '../i18n';
import { updateRemotePeerLogin, type SidebarRemotePeer } from './remotePeersState';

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

export function patchPeerLogout(
  wrapper: HTMLElement,
  peer: SidebarRemotePeer,
  expanded: boolean,
): void {
  const logout = wrapper.querySelector('.sidebar-peer-logout');
  if (expanded && peer.online && peer.requiresLogin === false) {
    if (!logout) wrapper.appendChild(createPeerLogout(peer));
  } else {
    logout?.remove();
  }
}

function createPeerLogout(peer: SidebarRemotePeer): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'sidebar-peer-logout';
  button.textContent = t('settings.security.logout');
  button.setAttribute('aria-label', peer.name + ' · ' + button.textContent);
  button.addEventListener('click', () => {
    button.disabled = true;
    void updateRemotePeerLogin(peer.nodeId, null)
      .catch(() => false)
      .then(async (ok) => {
        button.disabled = false;
        if (!ok) await showAlert(t('auth.connectionError'));
      });
  });
  return button;
}
