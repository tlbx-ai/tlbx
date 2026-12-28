import {
  VaultError,
  vaultFailure,
  vaultRequest,
  type VaultEntry,
  type VaultSummary,
} from '../../api/vault';
import {
  authenticateVaultPasskey,
  defaultPasskeyLabel,
  getVaultPasskeyStatus,
  registerVaultPasskey,
  type VaultPasskeyAssertion,
  type VaultPasskeyStatus,
} from '../../api/vaultPasskey';
import { t } from '../i18n';
import type { DesktopLogin } from './desktop';
import type { DesktopProtocol, SidebarRemotePeer } from './remotePeersState';

export interface DesktopVaultProfile {
  name: string;
  protocol: DesktopProtocol;
  peerName: string;
  account: boolean;
  exists: boolean;
}

function matches(entry: VaultSummary, protocol: DesktopProtocol, account: boolean): boolean {
  return (
    entry.tags.includes(protocol) &&
    entry.binaryFields.length === 0 &&
    entry.fields.includes('password') &&
    entry.fields.length === (account ? 2 : 1) &&
    (!account || entry.fields.includes('username'))
  );
}

export async function desktopProfile(
  peer: SidebarRemotePeer,
  protocol: DesktopProtocol,
  account: boolean,
  signal: AbortSignal,
): Promise<DesktopVaultProfile | null> {
  // A display name can change or be shared by multiple machines. Never offer an
  // account password in response to a password-only challenge.
  const prefix = protocol === 'rdp' ? 'RDP' : 'VNC';
  const name = `${prefix}/${peer.nodeId}/${account ? 'account' : 'password'}`;
  try {
    const entries = await vaultRequest<VaultSummary[]>(
      'list',
      AbortSignal.any([signal, AbortSignal.timeout(4000)]),
    );
    const existing = entries.find((entry) => entry.name === name);
    if (existing && !matches(existing, protocol, account)) return null;
    return { name, protocol, peerName: peer.name, account, exists: !!existing };
  } catch {
    // A caller without local vault access can still enter credentials manually.
    return null;
  }
}

export function vncProfile(
  peer: SidebarRemotePeer,
  account: boolean,
  signal: AbortSignal,
): Promise<DesktopVaultProfile | null> {
  return desktopProfile(peer, 'vnc', account, signal);
}

// Re-authenticate every vault read/write using either a registered WebAuthn
// Passkey (biometrics / Windows Hello / Touch ID / Face ID) or the installation
// password fallback. Credentials are never retained beyond the single operation.
export async function promptDesktopVault(
  stage: HTMLElement,
  profile: DesktopVaultProfile,
  signal: AbortSignal,
  save?: DesktopLogin,
): Promise<DesktopLogin | null> {
  signal.throwIfAborted();
  let passkeyStatus: VaultPasskeyStatus = {
    supported: false,
    available: false,
    rpId: null,
    credentials: [],
    allCredentials: [],
  };
  try {
    passkeyStatus = await getVaultPasskeyStatus(
      AbortSignal.any([signal, AbortSignal.timeout(3000)]),
    );
  } catch {
    // Fall back to installation password if status probe fails.
  }
  signal.throwIfAborted();

  return new Promise((resolve) => {
    const form = document.createElement('form');
    form.className = 'desktop-login desktop-vault';
    form.autocomplete = 'off';
    const title = document.createElement('div');
    title.className = 'desktop-login-title';
    title.textContent = `${profile.protocol.toUpperCase()} · ${profile.peerName}`;

    const error = document.createElement('div');
    error.role = 'alert';

    const password = document.createElement('input');
    password.className = 'desktop-vault-password';
    password.type = 'password';
    password.required = !passkeyStatus.available;
    password.autocomplete = 'off';
    password.placeholder = 'tlbx · ' + t('connect.setup.password');
    password.setAttribute('aria-label', password.placeholder);

    const submit = document.createElement('button');
    submit.type = 'submit';
    submit.className = passkeyStatus.available ? '' : 'desktop-login-submit';
    submit.textContent = save
      ? t(profile.exists ? 'desktop.updateLogin' : 'desktop.saveLogin')
      : t('desktop.useLogin');

    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.textContent = t(save ? 'dialog.cancel' : 'desktop.manualLogin');

    let passkeyBtn: HTMLButtonElement | null = null;
    let enablePasskeyCheckbox: HTMLInputElement | null = null;

    form.append(title);
    if (save) {
      const hint = document.createElement('small');
      hint.textContent = t('desktop.vaultHint');
      form.append(hint);
    }

    const host = stage.querySelector<HTMLElement>('.desktop-host');
    if (host) host.inert = true;
    const pending = new AbortController();
    const timeout = window.setTimeout(close, 120_000);
    let busy = false;

    function setBusy(next: boolean): void {
      busy = next;
      submit.disabled = next;
      if (passkeyBtn) passkeyBtn.disabled = next;
    }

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

    async function executeVault(
      auth: { password?: string; passkey?: VaultPasskeyAssertion },
      enrollPassword?: string,
    ): Promise<void> {
      const { name, protocol, account, exists, peerName } = profile;
      if (save) {
        const fields: Record<string, string> = { password: save.password };
        if (account) fields.username = save.username;
        const entry: VaultEntry = {
          name,
          description: peerName,
          tags: [protocol],
          fields,
          binaryFields: [],
        };
        await vaultRequest('set', pending.signal, {
          ...auth,
          name: exists ? name : undefined,
          entry,
        });
        if (enrollPassword && enablePasskeyCheckbox?.checked && !pending.signal.aborted) {
          try {
            await registerVaultPasskey(enrollPassword, defaultPasskeyLabel(), pending.signal);
          } catch {
            // Credential was already saved successfully; ignore optional enrollment failure/cancel.
          }
        }
        close();
      } else {
        const entry = await vaultRequest<VaultEntry>('get', pending.signal, { ...auth, name });
        const { username, password: secret } = entry.fields;
        if (
          !matches({ ...entry, fields: Object.keys(entry.fields) }, protocol, account) ||
          !secret ||
          (account && !username)
        ) {
          throw new VaultError(t('settings.vault.invalid'));
        }
        close({ username: username ?? '', password: secret });
      }
    }

    if (passkeyStatus.available) {
      passkeyBtn = document.createElement('button');
      passkeyBtn.type = 'button';
      passkeyBtn.className = 'desktop-login-submit desktop-vault-passkey-btn';
      passkeyBtn.textContent = save
        ? t(profile.exists ? 'desktop.updateWithPasskey' : 'desktop.saveWithPasskey')
        : t('desktop.unlockWithPasskey');
      passkeyBtn.onclick = async () => {
        if (busy) return;
        setBusy(true);
        error.textContent = '';
        try {
          const assertion = await authenticateVaultPasskey(pending.signal);
          await executeVault({ passkey: assertion });
        } catch (reason) {
          if (pending.signal.aborted) return;
          error.textContent = vaultFailure(reason);
          setBusy(false);
          passkeyBtn?.focus();
        }
      };

      const fallback = document.createElement('details');
      fallback.className = 'desktop-vault-fallback';
      const fallbackSummary = document.createElement('summary');
      fallbackSummary.textContent = t('desktop.usePasswordFallback');
      const fallbackBody = document.createElement('div');
      fallbackBody.className = 'desktop-vault-fallback-body';
      fallbackBody.append(password, submit);
      fallback.append(fallbackSummary, fallbackBody);
      fallback.ontoggle = () => {
        if (fallback.open) password.focus();
      };

      form.append(passkeyBtn, error, fallback, cancel);
    } else {
      form.append(password);
      if (passkeyStatus.supported) {
        enablePasskeyCheckbox = document.createElement('input');
        enablePasskeyCheckbox.type = 'checkbox';
        enablePasskeyCheckbox.checked = Boolean(save);
        const enrollLabel = document.createElement('label');
        enrollLabel.className = 'desktop-remember';
        enrollLabel.append(enablePasskeyCheckbox, t('desktop.enablePasskeyOnSave'));
        form.append(enrollLabel);
      }
      form.append(error, submit, cancel);
    }

    form.onsubmit = async (event) => {
      event.preventDefault();
      if (busy) return;
      const pwd = password.value;
      if (!pwd) {
        password.focus();
        return;
      }
      setBusy(true);
      error.textContent = '';
      password.value = '';
      try {
        await executeVault({ password: pwd }, pwd);
      } catch (reason) {
        if (pending.signal.aborted) return;
        error.textContent = vaultFailure(reason);
        setBusy(false);
        password.focus();
      }
    };

    stage.append(form);
    if (passkeyBtn) passkeyBtn.focus();
    else password.focus();
  });
}

export const promptVncVault = promptDesktopVault;
