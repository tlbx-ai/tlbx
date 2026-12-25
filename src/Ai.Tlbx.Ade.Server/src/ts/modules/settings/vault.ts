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
  deleteVaultPasskey,
  getVaultPasskeyStatus,
  registerVaultPasskey,
  type VaultPasskeyAssertion,
  type VaultPasskeyInfo,
  type VaultPasskeyStatus,
} from '../../api/vaultPasskey';
import { t } from '../i18n';

interface ImportResult {
  imported: number;
  skipped: number;
  renamed: number;
}

const label = (key: string): string => t('settings.vault.' + key);
let current: AbortController | undefined;

function element<K extends keyof HTMLElementTagNameMap>(
  tag: K,
  className = '',
  text = '',
): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  node.className = className;
  node.textContent = text;
  return node;
}

function button(text: string, handler: () => void, style = 'btn-secondary'): HTMLButtonElement {
  const node = element('button', style, text);
  node.type = 'button';
  node.onclick = handler;
  return node;
}

function actions(...nodes: HTMLElement[]): HTMLDivElement {
  const row = element('div', 'vault-actions');
  row.append(...nodes);
  return row;
}

function input(caption: string, value = '', type = 'text'): HTMLInputElement {
  const node = element('input');
  node.type = type;
  node.autocomplete = 'off';
  node.spellcheck = false;
  node.setAttribute('aria-label', caption);
  node.placeholder = caption;
  node.value = value;
  return node;
}

function labeled(caption: string, control: HTMLElement): HTMLLabelElement {
  const node = element('label', '', caption);
  node.append(control);
  return node;
}

function download(archive: unknown): void {
  const blob = new Blob([JSON.stringify(archive, null, 2)], { type: 'application/json' });
  const a = element('a');
  a.href = URL.createObjectURL(blob);
  a.download = 'tlbx-secrets-' + new Date().toISOString().slice(0, 10) + '.json';
  a.click();
  const url = a.href;
  window.setTimeout(() => {
    URL.revokeObjectURL(url);
  }, 30000);
}

// Remove controls and cancel in-flight reads on every navigation. Never keep
// credentials in settings state, history, logs or a reusable unlock token.
export function setVaultVisible(visible: boolean): void {
  current?.abort();
  current = undefined;
  const root = document.getElementById('vault-content');
  if (!root) return;
  root.replaceChildren();
  if (visible) showList(root);
}

function renderPasskeyCard(
  root: HTMLElement,
  container: HTMLElement,
  status: VaultPasskeyStatus,
): void {
  container.replaceChildren();
  const header = element('div', 'vault-passkey-header');
  const titleWrap = element('div', 'vault-passkey-title-wrap');
  titleWrap.append(
    element('strong', '', label('passkeyTitle')),
    element('div', 'setting-hint', label('passkeyDesc')),
  );
  header.append(titleWrap);
  if (status.supported) {
    header.append(
      button(
        label('passkeyAdd'),
        () => {
          showPasskeyRegisterForm(root);
        },
        'btn-secondary',
      ),
    );
  }
  container.append(header);

  if (!status.supported) {
    container.append(element('div', 'setting-hint', label('passkeyUnsupported')));
  }

  if (status.allCredentials.length > 0) {
    const credList = element('div', 'api-key-list');
    for (const cred of status.allCredentials) {
      const row = element('div', 'api-key-item');
      const info = element('div', 'api-key-item-main');
      info.append(element('strong', 'api-key-item-name', cred.label));
      const metaParts = [cred.rpId];
      if (cred.lastUsedAt) {
        metaParts.push(new Date(cred.lastUsedAt).toLocaleDateString());
      } else {
        metaParts.push(new Date(cred.createdAt).toLocaleDateString());
      }
      info.append(element('span', 'api-key-item-meta', metaParts.join(' · ')));
      row.append(
        info,
        actions(
          button(
            t('commands.delete'),
            () => {
              showPasskeyDeleteForm(root, cred, status.available);
            },
            'btn-danger',
          ),
        ),
      );
      credList.append(row);
    }
    container.append(credList);
  }
}

function showPasskeyRegisterForm(root: HTMLElement): void {
  current?.abort();
  current = new AbortController();
  const { signal } = current;
  const close = (message = ''): void => {
    showList(root, message);
  };

  const error = element('div');
  error.role = 'alert';
  const form = element('form', 'api-key-list');
  form.autocomplete = 'off';
  const nameInput = input(label('passkeyLabelPlaceholder'), defaultPasskeyLabel());
  const password = input(t('connect.setup.password'), '', 'password');
  password.required = true;
  const submit = element('button', 'btn-primary', label('passkeyAdd'));
  submit.type = 'submit';

  form.append(
    labeled(label('passkeyLabel'), nameInput),
    labeled(t('connect.setup.password'), password),
    error,
    actions(
      submit,
      button(t('dialog.cancel'), () => {
        close();
      }),
    ),
  );

  root.replaceChildren(
    element('strong', '', label('passkeyTitle')),
    element('div', 'setting-hint', label('passkeyRegisterHint')),
    form,
  );
  password.focus();

  form.onsubmit = async (event) => {
    event.preventDefault();
    if (submit.disabled) return;
    submit.disabled = true;
    error.textContent = '';
    const pwd = password.value;
    password.value = '';
    try {
      await registerVaultPasskey(pwd, nameInput.value, signal);
      if (!signal.aborted) close(label('passkeyAdded'));
    } catch (reason) {
      if (signal.aborted) return;
      error.textContent = vaultFailure(reason);
      password.focus();
    } finally {
      submit.disabled = false;
    }
  };
}

function showPasskeyDeleteForm(
  root: HTMLElement,
  cred: VaultPasskeyInfo,
  canUsePasskey: boolean,
): void {
  current?.abort();
  current = new AbortController();
  const { signal } = current;
  const close = (message = ''): void => {
    showList(root, message);
  };

  const error = element('div');
  error.role = 'alert';
  const form = element('form', 'api-key-list');
  form.autocomplete = 'off';
  const password = input(t('connect.setup.password'), '', 'password');
  password.required = !canUsePasskey;
  const submit = element('button', 'btn-danger', t('commands.delete'));
  submit.type = 'submit';

  let passkeyBtn: HTMLButtonElement | null = null;
  let busy = false;
  const setBusy = (next: boolean): void => {
    busy = next;
    submit.disabled = next;
    if (passkeyBtn) passkeyBtn.disabled = next;
  };

  if (canUsePasskey) {
    passkeyBtn = element('button', 'btn-danger', label('passkeyUnlock'));
    passkeyBtn.type = 'button';
    passkeyBtn.onclick = async () => {
      if (busy) return;
      setBusy(true);
      error.textContent = '';
      try {
        const assertion = await authenticateVaultPasskey(signal);
        await deleteVaultPasskey(cred.id, { passkey: assertion }, signal);
        if (!signal.aborted) close(label('passkeyRemoved'));
      } catch (reason) {
        if (signal.aborted) return;
        error.textContent = vaultFailure(reason);
        setBusy(false);
      }
    };
    form.append(actions(passkeyBtn), element('div', 'vault-auth-divider', label('orPassword')));
  }

  form.append(
    labeled(t('connect.setup.password'), password),
    error,
    actions(
      submit,
      button(t('dialog.cancel'), () => {
        close();
      }),
    ),
  );

  root.replaceChildren(
    element('strong', '', `${t('commands.delete')} · ${cred.label}`),
    element('div', 'setting-hint', cred.rpId),
    form,
  );
  if (passkeyBtn) passkeyBtn.focus();
  else password.focus();

  form.onsubmit = async (event) => {
    event.preventDefault();
    if (busy || !password.value) return;
    setBusy(true);
    error.textContent = '';
    const pwd = password.value;
    password.value = '';
    try {
      await deleteVaultPasskey(cred.id, { password: pwd }, signal);
      if (!signal.aborted) close(label('passkeyRemoved'));
    } catch (reason) {
      if (signal.aborted) return;
      error.textContent = vaultFailure(reason);
      setBusy(false);
      password.focus();
    }
  };
}

function showList(root: HTMLElement, message = ''): void {
  current?.abort();
  current = new AbortController();
  const { signal } = current;
  const search = input(t('appServerControl.activity.search'), '', 'search');
  const passkeyCard = element('div', 'vault-passkey-card');
  const list = element('div', 'api-key-list');
  const status = element('div', 'api-key-empty', t('settings.general.loading'));
  status.role = 'status';
  const open = (action: Action, name?: string): void => {
    showForm(root, action, name);
  };
  root.replaceChildren(
    passkeyCard,
    actions(
      search,
      button(
        t('commands.create'),
        () => {
          open('set');
        },
        'btn-primary',
      ),
    ),
    actions(
      button(label('import'), () => {
        open('import');
      }),
      button(label('export'), () => {
        open('export');
      }),
      button(t('fileBrowser.refresh'), () => {
        showList(root);
      }),
    ),
    list,
  );
  if (message) {
    const result = element('div', 'setting-info', message);
    result.role = 'status';
    root.prepend(result);
  }
  list.append(status);

  void getVaultPasskeyStatus(signal).then((pkStatus) => {
    if (!signal.aborted) renderPasskeyCard(root, passkeyCard, pkStatus);
  });

  void vaultRequest<VaultSummary[]>('list', signal)
    .then((entries) => {
      if (signal.aborted) return;
      const render = (): void => {
        const term = search.value.toLowerCase().trim();
        list.replaceChildren();
        for (const entry of entries) {
          const { name, description, tags, fields } = entry;
          if (![name, description, ...tags, ...fields].some((s) => s.toLowerCase().includes(term)))
            continue;
          const row = element('div', 'api-key-item');
          const info = element('div', 'api-key-item-main');
          info.append(element('strong', 'api-key-item-name', name));
          if (description) info.append(element('span', '', description));
          if (tags.length)
            info.append(
              element('span', 'api-key-item-meta', tags.map((tag) => '#' + tag).join(' ')),
            );
          info.append(
            element(
              'span',
              'api-key-item-meta',
              fields.map((field) => field + ' ••••').join('   '),
            ),
          );
          row.append(
            info,
            actions(
              button(t('fileBrowser.open'), () => {
                open('get', name);
              }),
              button(
                t('commands.delete'),
                () => {
                  open('delete', name);
                },
                'btn-danger',
              ),
            ),
          );
          list.append(row);
        }
        if (!list.childElementCount) list.append(element('div', 'api-key-empty', label('empty')));
      };
      search.oninput = render;
      render();
    })
    .catch((error: unknown) => {
      if (!signal.aborted)
        status.textContent =
          error instanceof VaultError ? error.message : t('connect.setup.requestFailed');
    });
}

async function runImportAction(
  root: HTMLElement,
  archive: HTMLInputElement,
  conflict: HTMLSelectElement,
  auth: { password?: string; passkey?: VaultPasskeyAssertion },
  signal: AbortSignal,
): Promise<void> {
  const file = archive.files?.[0];
  if (!file) return;
  // Validate that the file is exactly one JSON value before embedding it.
  // Preserve duplicate properties for the server to reject, including field names.
  const raw = await file.text();
  JSON.parse(raw);
  const authField = auth.passkey
    ? '"passkey":' + JSON.stringify(auth.passkey)
    : '"password":' + JSON.stringify(auth.password ?? '');
  const body =
    '{' + authField + ',"conflict":' + JSON.stringify(conflict.value) + ',"archive":' + raw + '}';
  const result = await vaultRequest<ImportResult>('import', signal, body);
  if (!signal.aborted) {
    showList(
      root,
      label('result')
        .replace('{imported}', String(result.imported))
        .replace('{skipped}', String(result.skipped))
        .replace('{renamed}', String(result.renamed)),
    );
  }
}

type Action = 'get' | 'set' | 'delete' | 'import' | 'export';

function showForm(root: HTMLElement, action: Action, name?: string, entry?: VaultEntry): void {
  current?.abort();
  current = new AbortController();
  const { signal } = current;
  const close = (): void => {
    showList(root);
  };
  let timer: number;
  const reset = (): void => {
    window.clearTimeout(timer);
    timer = window.setTimeout(close, 120000);
  };
  reset();
  signal.addEventListener(
    'abort',
    () => {
      window.clearTimeout(timer);
    },
    { once: true },
  );
  root.addEventListener('input', reset, { signal });
  root.addEventListener('click', reset, { signal });
  root.addEventListener('keydown', reset, { signal });
  window.addEventListener(
    'pagehide',
    () => {
      setVaultVisible(false);
    },
    { signal },
  );

  const titles = {
    get: t('fileBrowser.open'),
    set: t('modal.save'),
    delete: t('commands.delete'),
    import: label('import'),
    export: label('export'),
  };
  const error = element('div');
  error.role = 'alert';
  const form = element('form', 'api-key-list');
  form.autocomplete = 'off';
  const password = input(t('connect.setup.password'), '', 'password');
  password.required = true;
  const submit = element(
    'button',
    action === 'delete' ? 'btn-danger' : 'btn-primary',
    titles[action],
  );
  submit.type = 'submit';
  const archive = input(label('import'), '', 'file');
  const conflict = element('select');
  const readEntry = action === 'set' ? editor(form, error, entry) : undefined;
  if (action === 'import') {
    archive.accept = '.json,application/json';
    archive.required = true;
    for (const key of ['skip', 'overwrite', 'rename']) conflict.add(new Option(label(key), key));
    form.append(archive, labeled(label('conflict'), conflict));
  }
  if (action === 'export') form.append(element('strong', 'setting-info', label('warning')));

  const passkeyHost = element('div', 'vault-passkey-inline');
  const passwordLabel = labeled(t('connect.setup.password'), password);

  form.append(
    passkeyHost,
    passwordLabel,
    error,
    actions(submit, button(t('dialog.cancel'), close)),
  );
  root.replaceChildren(
    element('strong', '', name ?? (action === 'set' ? t('commands.create') : titles[action])),
    element('div', 'setting-hint', label('timeout')),
    form,
  );
  root.scrollIntoView({ block: 'nearest' });
  form.querySelector('input')?.focus();

  let passkeyBtn: HTMLButtonElement | null = null;
  let busy = false;
  const setBusy = (next: boolean): void => {
    busy = next;
    submit.disabled = next;
    if (passkeyBtn) passkeyBtn.disabled = next;
  };

  const runWithAuth = async (auth: {
    password?: string;
    passkey?: VaultPasskeyAssertion;
  }): Promise<void> => {
    if (busy) return;
    setBusy(true);
    error.textContent = '';
    try {
      if (action === 'get') {
        const value = await vaultRequest<VaultEntry>('get', signal, { ...auth, name });
        if (!signal.aborted) showForm(root, 'set', name, value);
        return;
      }
      if (action === 'import') {
        await runImportAction(root, archive, conflict, auth, signal);
        return;
      }
      if (action === 'export') {
        const value = await vaultRequest<unknown>('export', signal, { ...auth, name });
        if (!signal.aborted) download(value);
      } else {
        await vaultRequest<unknown>(action, signal, { ...auth, name, entry: readEntry?.() });
      }
      if (!signal.aborted) close();
    } catch (reason) {
      if (signal.aborted) return;
      error.textContent = vaultFailure(reason);
      if (!auth.passkey) password.focus();
    } finally {
      setBusy(false);
    }
  };

  void getVaultPasskeyStatus(signal).then((pkStatus) => {
    if (signal.aborted || !pkStatus.available) return;
    password.required = false;
    passkeyBtn = element(
      'button',
      action === 'delete' ? 'btn-danger' : 'btn-primary',
      `${titles[action]} · ${label('passkeyUnlock')}`,
    );
    passkeyBtn.type = 'button';
    passkeyBtn.onclick = async () => {
      if (busy) return;
      if (action === 'import' && !archive.files?.[0]) {
        archive.reportValidity();
        return;
      }
      setBusy(true);
      error.textContent = '';
      try {
        const assertion = await authenticateVaultPasskey(signal);
        setBusy(false);
        await runWithAuth({ passkey: assertion });
      } catch (reason) {
        if (signal.aborted) return;
        error.textContent = vaultFailure(reason);
        setBusy(false);
      }
    };
    passkeyHost.replaceChildren(
      actions(passkeyBtn),
      element('div', 'vault-auth-divider', label('orPassword')),
    );
    if (action !== 'set' && action !== 'import') passkeyBtn.focus();
  });

  form.onsubmit = (event) => {
    event.preventDefault();
    const pwd = password.value;
    if (!pwd) {
      password.focus();
      return;
    }
    password.value = '';
    void runWithAuth({ password: pwd });
  };
}

function editor(form: HTMLFormElement, error: HTMLElement, entry?: VaultEntry): () => VaultEntry {
  const name = input(t('settings.security.apiKeyName'), entry?.name);
  name.required = true;
  const description = input(label('description'), entry?.description);
  const tags = input(label('tags'), entry?.tags.join(', '));
  const originalTags = tags.value;
  const originalDescription = description.value;
  const fields = element('div', 'api-key-list');
  const rows = new Map<HTMLElement, () => { key: string; value: string; binary: boolean }>();
  const add = (key = '', initial = '', binary = false): void => {
    const row = element('div', 'vault-field');
    const field = input(label('field'), key);
    field.required = true;
    const value = element('textarea');
    value.setAttribute('aria-label', label('value'));
    value.placeholder = binary ? 'Base64' : label('value');
    value.rows = 3;
    value.spellcheck = false;
    value.autocomplete = 'off';
    value.value = initial;
    value.hidden = initial !== '';
    const reveal = button(label('show'), () => {
      value.hidden = !value.hidden;
      reveal.textContent = value.hidden ? label('show') : label('hide');
      if (!value.hidden) value.focus();
    });
    if (!value.hidden) reveal.textContent = label('hide');
    const copy = button(t('fileBrowser.copy'), () => {
      void navigator.clipboard
        .writeText(read())
        .then(() => {
          copy.textContent = t('git.copied');
        })
        .catch(() => {
          error.textContent = t('connect.setup.requestFailed');
        });
    });
    const kind = element('select');
    kind.setAttribute('aria-label', label('value'));
    kind.add(new Option(label('text'), 'text'));
    kind.add(new Option('Base64', 'binary'));
    kind.value = binary ? 'binary' : 'text';
    const file = input(t('fileBrowser.file'), '', 'file');
    file.onchange = () => {
      file.setCustomValidity('');
      const selected = file.files?.[0];
      if (!selected) return;
      const reader = new FileReader();
      file.disabled = true;
      file.setCustomValidity(label('invalid'));
      reader.onload = () => {
        file.setCustomValidity('');
        value.value = typeof reader.result === 'string' ? (reader.result.split(',')[1] ?? '') : '';
        kind.value = 'binary';
        if (!field.value) field.value = selected.name;
        value.hidden = true;
        reveal.textContent = label('show');
      };
      reader.onerror = () => {
        error.textContent = t('fileBrowser.operationFailed');
      };
      reader.onloadend = () => {
        file.disabled = false;
      };
      reader.readAsDataURL(selected);
    };
    // A textarea normalizes CRLF. Preserve untouched strings byte-for-byte.
    const normalized = value.value;
    const read = (): string => (value.value === normalized ? initial : value.value);
    rows.set(row, () => ({
      key: field.value.trim(),
      value: read(),
      binary: kind.value === 'binary',
    }));
    row.append(
      actions(
        field,
        button(t('history.remove'), () => {
          rows.delete(row);
          row.remove();
        }),
      ),
      kind,
      value,
      actions(reveal, copy),
      file,
    );
    fields.append(row);
  };
  if (entry) {
    for (const [key, value] of Object.entries(entry.fields))
      add(key, value, entry.binaryFields.includes(key));
  } else add('value');
  form.append(
    labeled(t('settings.security.apiKeyName'), name),
    labeled(label('description'), description),
    labeled(label('tags'), tags),
    fields,
    actions(
      button(label('add'), () => {
        add();
      }),
    ),
  );
  return () => {
    if (fields.querySelector('input[type="file"]:disabled'))
      throw new VaultError(t('settings.general.loading'));
    const values = Array.from(rows.values(), (read) => read());
    if (
      !values.length ||
      values.some((v) => !v.key) ||
      new Set(values.map((v) => v.key)).size !== values.length
    )
      throw new VaultError(label('invalid'));
    return {
      name: name.value.trim(),
      description:
        entry && description.value === originalDescription ? entry.description : description.value,
      tags:
        entry && tags.value === originalTags
          ? entry.tags
          : tags.value
              .split(',')
              .map((s) => s.trim())
              .filter(Boolean),
      fields: Object.fromEntries(values.map((v) => [v.key, v.value])),
      binaryFields: values.filter((v) => v.binary).map((v) => v.key),
    };
  };
}
