import {
  VaultError,
  vaultFailure,
  vaultRequest,
  type VaultEntry,
  type VaultSummary,
} from '../../api/vault';
import { t } from '../i18n';
import type { DesktopLogin } from './desktop';
import type { SidebarRemotePeer } from './remotePeersState';

interface VncProfile {
  name: string;
  peerName: string;
  account: boolean;
  exists: boolean;
}

function matches(entry: VaultSummary, account: boolean): boolean {
  return (
    entry.tags.includes('vnc') &&
    entry.binaryFields.length === 0 &&
    entry.fields.includes('password') &&
    entry.fields.length === (account ? 2 : 1) &&
    (!account || entry.fields.includes('username'))
  );
}

export async function vncProfile(
  peer: SidebarRemotePeer,
  account: boolean,
  signal: AbortSignal,
): Promise<VncProfile | null> {
  // A display name can change or be shared by multiple machines. Never offer an
  // account password in response to a password-only VNC challenge.
  const name = `VNC/${peer.nodeId}/${account ? 'account' : 'password'}`;
  try {
    const entries = await vaultRequest<VaultSummary[]>(
      'list',
      AbortSignal.any([signal, AbortSignal.timeout(4000)]),
    );
    const existing = entries.find((entry) => entry.name === name);
    if (existing && !matches(existing, account)) return null;
    return { name, peerName: peer.name, account, exists: !!existing };
  } catch {
    // A caller without local vault access can still enter VNC credentials.
    return null;
  }
}

// Reuse the installation password check for every read and write. The password
// is never passed to the desktop client or retained for the next connection.
export function promptVncVault(
  stage: HTMLElement,
  profile: VncProfile,
  signal: AbortSignal,
  save?: DesktopLogin,
): Promise<DesktopLogin | null> {
  signal.throwIfAborted();
  return new Promise((resolve) => {
    const form = document.createElement('form');
    form.className = 'desktop-login desktop-vault';
    form.autocomplete = 'off';
    const title = document.createElement('div');
    title.className = 'desktop-login-title';
    title.textContent = `VNC · ${profile.peerName}`;
    const password = document.createElement('input');
    password.className = 'desktop-vault-password';
    password.type = 'password';
    password.required = true;
    password.autocomplete = 'off';
    password.placeholder = 'tlbx · ' + t('connect.setup.password');
    password.setAttribute('aria-label', password.placeholder);
    const error = document.createElement('div');
    error.role = 'alert';
    const submit = document.createElement('button');
    submit.type = 'submit';
    submit.className = 'desktop-login-submit';
    submit.textContent = save
      ? t(profile.exists ? 'desktop.updateLogin' : 'desktop.saveLogin')
      : t('desktop.useLogin');
    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.textContent = t(save ? 'dialog.cancel' : 'desktop.manualLogin');
    form.append(title);
    if (save) {
      const hint = document.createElement('small');
      hint.textContent = t('desktop.vaultHint');
      form.append(hint);
    }
    form.append(password, error, submit, cancel);

    const host = stage.querySelector<HTMLElement>('.desktop-host');
    if (host) host.inert = true;
    const pending = new AbortController();
    const timeout = window.setTimeout(close, 120_000);
    function close(login: DesktopLogin | null = null): void {
      if (pending.signal.aborted) return;
      window.clearTimeout(timeout);
      signal.removeEventListener('abort', abort);
      pending.abort();
      password.value = '';
      form.remove();
      if (host) host.inert = false;
      resolve(login);
    }
    const abort = (): void => {
      close();
    };
    signal.addEventListener('abort', abort, { once: true });
    cancel.onclick = abort;
    form.onkeydown = (event) => {
      event.stopPropagation();
      if (event.key === 'Escape') close();
    };
    form.onsubmit = async (event) => {
      event.preventDefault();
      if (submit.disabled) return;
      submit.disabled = true;
      error.textContent = '';
      const { name, account, exists, peerName } = profile;
      const auth = { password: password.value };
      password.value = '';
      try {
        if (save) {
          const fields: Record<string, string> = { password: save.password };
          if (account) fields.username = save.username;
          const entry: VaultEntry = {
            name,
            description: peerName,
            tags: ['vnc'],
            fields,
            binaryFields: [],
          };
          await vaultRequest('set', pending.signal, {
            ...auth,
            name: exists ? name : undefined,
            entry,
          });
          close();
        } else {
          const entry = await vaultRequest<VaultEntry>('get', pending.signal, { ...auth, name });
          const { username, password: secret } = entry.fields;
          if (
            !matches({ ...entry, fields: Object.keys(entry.fields) }, account) ||
            !secret ||
            (account && !username)
          ) {
            throw new VaultError(t('settings.vault.invalid'));
          }
          close({ username: username ?? '', password: secret });
        }
      } catch (reason) {
        if (pending.signal.aborted) return;
        error.textContent = vaultFailure(reason);
        submit.disabled = false;
        password.focus();
      }
    };
    stage.append(form);
    password.focus();
  });
}
