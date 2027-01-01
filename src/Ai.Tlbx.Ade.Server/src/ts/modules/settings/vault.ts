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

interface AuthPayload {
  password?: string;
  passkey?: VaultPasskeyAssertion;
}

interface FieldReader {
  key: string;
  value: string;
  binary: boolean;
}

const label = (key: string): string => t('settings.vault.' + key);
let viewController: AbortController | undefined;

function el<K extends keyof HTMLElementTagNameMap>(
  tag: K,
  className = '',
  text = '',
): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text) node.textContent = text;
  return node;
}

function btn(text: string, onClick: () => void, style = 'btn-secondary'): HTMLButtonElement {
  const node = el('button', style, text);
  node.type = 'button';
  node.onclick = onClick;
  return node;
}

function textInput(caption: string, value = '', type = 'text'): HTMLInputElement {
  const node = el('input');
  node.type = type;
  node.autocomplete = 'off';
  node.spellcheck = false;
  node.setAttribute('aria-label', caption);
  node.placeholder = caption;
  node.value = value;
  return node;
}

function downloadArchive(archive: unknown): void {
  const blob = new Blob([JSON.stringify(archive, null, 2)], { type: 'application/json' });
  const a = el('a');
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
  viewController?.abort();
  viewController = undefined;
  const root = document.getElementById('vault-content');
  if (!root) return;
  root.replaceChildren();
  if (visible) renderVaultView(root);
}

interface AuthBarOptions {
  actionText: string;
  danger?: boolean;
  canUsePasskey: boolean;
  signal: AbortSignal;
  onCancel?: () => void;
  onExecute: (auth: AuthPayload) => Promise<void>;
  extraButtons?: HTMLElement[];
}

function createAuthBar(opts: AuthBarOptions): {
  bar: HTMLFormElement;
  error: HTMLDivElement;
  focusPrimary: () => void;
} {
  const bar = el('form', 'vault-auth-bar');
  bar.autocomplete = 'off';

  const error = el('div', 'vault-error');
  error.role = 'alert';

  const password = textInput(t('connect.setup.password'), '', 'password');
  password.className = 'vault-auth-password';
  password.required = !opts.canUsePasskey;

  const submitStyle = opts.danger ? 'btn-danger btn-sm' : 'btn-primary btn-sm';
  const submit = el('button', submitStyle, opts.actionText);
  submit.type = 'submit';

  let passkeyBtn: HTMLButtonElement | null = null;
  let busy = false;
  const setBusy = (next: boolean): void => {
    busy = next;
    submit.disabled = next;
    password.disabled = next;
    if (passkeyBtn) passkeyBtn.disabled = next;
  };

  const run = async (auth: AuthPayload): Promise<void> => {
    if (busy) return;
    setBusy(true);
    error.textContent = '';
    try {
      await opts.onExecute(auth);
    } catch (reason) {
      if (opts.signal.aborted) return;
      error.textContent = vaultFailure(reason);
      if (!auth.passkey) password.focus();
    } finally {
      if (!opts.signal.aborted) setBusy(false);
    }
  };

  const row = el('div', 'vault-auth-row');
  if (opts.canUsePasskey) {
    passkeyBtn = el('button', submitStyle, `${opts.actionText} · Passkey`);
    passkeyBtn.type = 'button';
    passkeyBtn.onclick = async () => {
      if (busy) return;
      setBusy(true);
      error.textContent = '';
      try {
        const assertion = await authenticateVaultPasskey(opts.signal);
        setBusy(false);
        await run({ passkey: assertion });
      } catch (reason) {
        if (opts.signal.aborted) return;
        error.textContent = vaultFailure(reason);
        setBusy(false);
      }
    };
    row.append(passkeyBtn, el('span', 'vault-auth-or', t('common.or', 'or')));
  }

  row.append(password, submit);
  if (opts.extraButtons) row.append(...opts.extraButtons);
  if (opts.onCancel) {
    row.append(btn(t('dialog.cancel'), opts.onCancel, 'btn-secondary btn-sm'));
  }

  bar.append(row, error);
  bar.onsubmit = (event) => {
    event.preventDefault();
    const pwd = password.value;
    if (!pwd) {
      password.focus();
      return;
    }
    password.value = '';
    void run({ password: pwd });
  };

  return {
    bar,
    error,
    focusPrimary: () => {
      if (passkeyBtn) passkeyBtn.focus();
      else password.focus();
    },
  };
}

function attachIdleAutoClose(
  container: HTMLElement,
  signal: AbortSignal,
  onExpire: () => void,
): void {
  let timer = 0;
  const reset = (): void => {
    window.clearTimeout(timer);
    timer = window.setTimeout(onExpire, 120_000);
  };
  reset();
  signal.addEventListener(
    'abort',
    () => {
      window.clearTimeout(timer);
    },
    { once: true },
  );
  container.addEventListener('input', reset, { signal });
  container.addEventListener('click', reset, { signal });
  container.addEventListener('keydown', reset, { signal });
}

function createFieldRow(
  key: string,
  initial: string,
  binary: boolean,
  onRemove: (row: HTMLElement) => void,
  onError: (msg: string) => void,
): { row: HTMLElement; read: () => FieldReader } {
  const row = el('div', 'vault-field-row');
  const keyInput = textInput(label('field'), key);
  keyInput.className = 'vault-field-key';
  keyInput.required = true;

  const isMultiline = !binary && initial.includes('\n');
  let revealed = initial === '';

  const valueWrap = el('div', 'vault-field-val-wrap');
  const singleInput = textInput(
    binary ? 'Base64' : label('value'),
    initial,
    revealed ? 'text' : 'password',
  );
  singleInput.className = 'vault-field-val';

  const multiInput = el('textarea', 'vault-field-val vault-field-textarea');
  multiInput.setAttribute('aria-label', label('value'));
  multiInput.placeholder = label('value');
  multiInput.rows = Math.min(6, Math.max(2, initial.split('\n').length));
  multiInput.spellcheck = false;
  multiInput.autocomplete = 'off';
  multiInput.value = initial;

  const normalizedMulti = multiInput.value;
  let useMulti = isMultiline;

  const readValue = (): string => {
    if (useMulti) return multiInput.value === normalizedMulti ? initial : multiInput.value;
    return singleInput.value;
  };

  const syncValueControl = (): void => {
    if (useMulti) {
      singleInput.hidden = true;
      multiInput.hidden = !revealed;
      maskHint.hidden = revealed;
    } else {
      multiInput.hidden = true;
      maskHint.hidden = true;
      singleInput.hidden = false;
      singleInput.type = revealed ? 'text' : 'password';
    }
    revealBtn.textContent = revealed ? label('hide') : label('show');
  };

  const maskHint = el('span', 'vault-field-masked', '•••••••• (multiline)');
  maskHint.hidden = true;

  const kindSelect = el('select', 'vault-field-kind');
  kindSelect.setAttribute('aria-label', label('value'));
  kindSelect.add(new Option(label('text'), 'text'));
  kindSelect.add(new Option('Base64', 'binary'));
  kindSelect.value = binary ? 'binary' : 'text';

  const fileInput = textInput(t('fileBrowser.file'), '', 'file');
  fileInput.hidden = true;
  const uploadBtn = btn(
    t('fileBrowser.file'),
    () => {
      fileInput.click();
    },
    'btn-secondary btn-xs',
  );
  uploadBtn.hidden = !binary;

  kindSelect.onchange = () => {
    const isBin = kindSelect.value === 'binary';
    uploadBtn.hidden = !isBin;
    singleInput.placeholder = isBin ? 'Base64' : label('value');
    if (isBin && useMulti) {
      singleInput.value = readValue();
      useMulti = false;
      syncValueControl();
    }
  };

  fileInput.onchange = () => {
    const selected = fileInput.files?.[0];
    if (!selected) return;
    const reader = new FileReader();
    fileInput.disabled = true;
    uploadBtn.disabled = true;
    reader.onload = () => {
      const encoded = typeof reader.result === 'string' ? (reader.result.split(',')[1] ?? '') : '';
      useMulti = false;
      singleInput.value = encoded;
      kindSelect.value = 'binary';
      uploadBtn.hidden = false;
      if (!keyInput.value.trim()) keyInput.value = selected.name;
      revealed = false;
      syncValueControl();
    };
    reader.onerror = () => {
      onError(t('fileBrowser.operationFailed'));
    };
    reader.onloadend = () => {
      fileInput.disabled = false;
      uploadBtn.disabled = false;
    };
    reader.readAsDataURL(selected);
  };

  const revealBtn = btn(
    revealed ? label('hide') : label('show'),
    () => {
      revealed = !revealed;
      syncValueControl();
      if (revealed) (useMulti ? multiInput : singleInput).focus();
    },
    'btn-secondary btn-xs',
  );

  const copyBtn = btn(
    t('fileBrowser.copy'),
    () => {
      void navigator.clipboard
        .writeText(readValue())
        .then(() => {
          copyBtn.textContent = t('git.copied');
          window.setTimeout(() => {
            copyBtn.textContent = t('fileBrowser.copy');
          }, 1500);
        })
        .catch(() => {
          onError(t('connect.setup.requestFailed'));
        });
    },
    'btn-secondary btn-xs',
  );

  const removeBtn = btn(
    '×',
    () => {
      onRemove(row);
    },
    'btn-secondary btn-xs vault-field-remove',
  );
  removeBtn.title = t('history.remove');
  removeBtn.setAttribute('aria-label', t('history.remove'));

  valueWrap.append(singleInput, multiInput, maskHint);
  const controls = el('div', 'vault-field-controls');
  controls.append(kindSelect, uploadBtn, fileInput, revealBtn, copyBtn, removeBtn);

  row.append(keyInput, valueWrap, controls);
  syncValueControl();

  return {
    row,
    read: () => ({
      key: keyInput.value.trim(),
      value: readValue(),
      binary: kindSelect.value === 'binary',
    }),
  };
}

function createCompactEditor(
  onError: (msg: string) => void,
  entry?: VaultEntry,
): { container: HTMLElement; readEntry: () => VaultEntry; focusFirst: () => void } {
  const container = el('div', 'vault-editor');

  const nameInput = textInput(t('settings.security.apiKeyName'), entry?.name ?? '');
  nameInput.required = true;
  const tagsInput = textInput(label('tags'), entry?.tags.join(', ') ?? '');
  const descInput = textInput(label('description'), entry?.description ?? '');
  const originalTags = tagsInput.value;
  const originalDesc = descInput.value;

  const metaGrid = el('div', 'vault-meta-grid');
  metaGrid.append(nameInput, tagsInput, descInput);
  descInput.className = 'vault-meta-desc';

  const fieldsList = el('div', 'vault-fields');
  const readers = new Map<HTMLElement, () => FieldReader>();

  const addField = (key = '', val = '', bin = false): void => {
    const created = createFieldRow(
      key,
      val,
      bin,
      (rowEl) => {
        readers.delete(rowEl);
        rowEl.remove();
      },
      onError,
    );
    readers.set(created.row, created.read);
    fieldsList.append(created.row);
  };

  if (entry) {
    for (const [k, v] of Object.entries(entry.fields)) {
      addField(k, v, entry.binaryFields.includes(k));
    }
  } else {
    addField('username', '', false);
    addField('password', '', false);
  }

  const addRow = el('div', 'vault-fields-footer');
  addRow.append(
    btn(
      `+ ${label('add')}`,
      () => {
        addField();
      },
      'btn-secondary btn-xs',
    ),
  );

  container.append(metaGrid, fieldsList, addRow);

  return {
    container,
    focusFirst: () => {
      nameInput.focus();
    },
    readEntry: () => {
      if (fieldsList.querySelector('input[type="file"]:disabled')) {
        throw new VaultError(t('settings.general.loading'));
      }
      const values = Array.from(readers.values(), (fn) => fn());
      if (
        !values.length ||
        values.some((v) => !v.key) ||
        new Set(values.map((v) => v.key)).size !== values.length
      ) {
        throw new VaultError(label('invalid'));
      }
      return {
        name: nameInput.value.trim(),
        description:
          entry && descInput.value === originalDesc ? entry.description : descInput.value,
        tags:
          entry && tagsInput.value === originalTags
            ? entry.tags
            : tagsInput.value
                .split(',')
                .map((s) => s.trim())
                .filter(Boolean),
        fields: Object.fromEntries(values.map((v) => [v.key, v.value])),
        binaryFields: values.filter((v) => v.binary).map((v) => v.key),
      };
    },
  };
}

function renderPasskeyStrip(
  strip: HTMLElement,
  status: VaultPasskeyStatus,
  onAdd: () => void,
  onDelete: (cred: VaultPasskeyInfo) => void,
): void {
  strip.replaceChildren();
  const title = el('span', 'vault-passkey-label', label('passkeyTitle'));
  strip.append(title);

  if (!status.supported) {
    strip.append(el('span', 'vault-passkey-hint', label('passkeyUnsupported')));
    return;
  }

  const chips = el('div', 'vault-passkey-chips');
  for (const cred of status.allCredentials) {
    const chip = el('span', 'vault-passkey-chip');
    chip.append(el('span', '', cred.label));
    const del = btn(
      '×',
      () => {
        onDelete(cred);
      },
      'vault-chip-remove',
    );
    del.title = `${t('commands.delete')} · ${cred.label}`;
    del.setAttribute('aria-label', del.title);
    chip.append(del);
    chips.append(chip);
  }
  if (chips.childElementCount > 0) strip.append(chips);
  strip.append(btn(`+ ${label('passkeyAdd')}`, onAdd, 'btn-secondary btn-xs'));
}

async function runImportAction(
  archive: HTMLInputElement,
  conflict: HTMLSelectElement,
  auth: AuthPayload,
  signal: AbortSignal,
): Promise<string> {
  const file = archive.files?.[0];
  if (!file) throw new VaultError(label('invalid'));
  const raw = await file.text();
  JSON.parse(raw);
  const authField = auth.passkey
    ? '"passkey":' + JSON.stringify(auth.passkey)
    : '"password":' + JSON.stringify(auth.password ?? '');
  const body =
    '{' + authField + ',"conflict":' + JSON.stringify(conflict.value) + ',"archive":' + raw + '}';
  const result = await vaultRequest<ImportResult>('import', signal, body);
  return label('result')
    .replace('{imported}', String(result.imported))
    .replace('{skipped}', String(result.skipped))
    .replace('{renamed}', String(result.renamed));
}

function renderVaultView(root: HTMLElement, bannerMessage = ''): void {
  viewController?.abort();
  viewController = new AbortController();
  const { signal } = viewController;

  window.addEventListener(
    'pagehide',
    () => {
      setVaultVisible(false);
    },
    { signal },
  );

  let passkeyAvailable = false;
  let activeInlineAbort: AbortController | null = null;
  let activeExpandedRow: HTMLElement | null = null;

  const closeInline = (): void => {
    activeInlineAbort?.abort();
    activeInlineAbort = null;
    if (activeExpandedRow) {
      delete activeExpandedRow.dataset.expanded;
      const body = activeExpandedRow.querySelector<HTMLElement>('.vault-item-body');
      if (body) {
        body.hidden = true;
        body.replaceChildren();
      }
      activeExpandedRow = null;
    }
    drawer.hidden = true;
    drawer.replaceChildren();
  };

  const passkeyStrip = el('div', 'vault-passkey-strip');
  const search = textInput(t('appServerControl.activity.search'), '', 'search');
  search.className = 'vault-search';

  const drawer = el('div', 'vault-drawer');
  drawer.hidden = true;

  const list = el('div', 'vault-list');
  const loading = el('div', 'api-key-empty', t('settings.general.loading'));
  loading.role = 'status';
  list.append(loading);

  const openDrawer = (renderFn: (host: HTMLElement, drawerSignal: AbortSignal) => void): void => {
    closeInline();
    activeInlineAbort = new AbortController();
    const drawerSignal = AbortSignal.any([signal, activeInlineAbort.signal]);
    drawer.hidden = false;
    attachIdleAutoClose(drawer, drawerSignal, closeInline);
    renderFn(drawer, drawerSignal);
  };

  const openCreateDrawer = (): void => {
    openDrawer((host, drawerSignal) => {
      let setErr: (msg: string) => void = () => {};
      const editor = createCompactEditor((msg) => {
        setErr(msg);
      });
      const auth = createAuthBar({
        actionText: t('modal.save'),
        canUsePasskey: passkeyAvailable,
        signal: drawerSignal,
        onCancel: closeInline,
        onExecute: async (payload) => {
          await vaultRequest('set', drawerSignal, { ...payload, entry: editor.readEntry() });
          if (!drawerSignal.aborted) renderVaultView(root);
        },
      });
      setErr = (msg) => {
        auth.error.textContent = msg;
      };
      host.append(
        el('div', 'vault-drawer-title', t('commands.create')),
        editor.container,
        auth.bar,
      );
      editor.focusFirst();
    });
  };

  const openImportDrawer = (): void => {
    openDrawer((host, drawerSignal) => {
      const archive = textInput(label('import'), '', 'file');
      archive.accept = '.json,application/json';
      archive.required = true;
      const conflict = el('select', 'vault-inline-select');
      for (const key of ['skip', 'overwrite', 'rename']) {
        conflict.add(new Option(label(key), key));
      }
      const controls = el('div', 'vault-drawer-controls');
      controls.append(archive, conflict);
      const auth = createAuthBar({
        actionText: label('import'),
        canUsePasskey: passkeyAvailable,
        signal: drawerSignal,
        onCancel: closeInline,
        onExecute: async (payload) => {
          const summary = await runImportAction(archive, conflict, payload, drawerSignal);
          if (!drawerSignal.aborted) renderVaultView(root, summary);
        },
      });
      host.append(el('div', 'vault-drawer-title', label('import')), controls, auth.bar);
    });
  };

  const openExportDrawer = (): void => {
    openDrawer((host, drawerSignal) => {
      const auth = createAuthBar({
        actionText: label('export'),
        canUsePasskey: passkeyAvailable,
        signal: drawerSignal,
        onCancel: closeInline,
        onExecute: async (payload) => {
          const value = await vaultRequest<unknown>('export', drawerSignal, payload);
          if (!drawerSignal.aborted) {
            downloadArchive(value);
            closeInline();
          }
        },
      });
      host.append(
        el('div', 'vault-drawer-title', label('export')),
        el('div', 'vault-drawer-hint', label('warning')),
        auth.bar,
      );
      auth.focusPrimary();
    });
  };

  const openPasskeyRegisterDrawer = (): void => {
    openDrawer((host, drawerSignal) => {
      const nameInput = textInput(label('passkeyLabelPlaceholder'), defaultPasskeyLabel());
      const auth = createAuthBar({
        actionText: label('passkeyAdd'),
        canUsePasskey: false,
        signal: drawerSignal,
        onCancel: closeInline,
        onExecute: async (payload) => {
          await registerVaultPasskey(payload.password ?? '', nameInput.value, drawerSignal);
          if (!drawerSignal.aborted) renderVaultView(root, label('passkeyAdded'));
        },
      });
      host.append(
        el('div', 'vault-drawer-title', label('passkeyTitle')),
        el('div', 'vault-drawer-hint', label('passkeyRegisterHint')),
        nameInput,
        auth.bar,
      );
      auth.focusPrimary();
    });
  };

  const openPasskeyDeleteDrawer = (cred: VaultPasskeyInfo): void => {
    openDrawer((host, drawerSignal) => {
      const auth = createAuthBar({
        actionText: t('commands.delete'),
        danger: true,
        canUsePasskey: passkeyAvailable,
        signal: drawerSignal,
        onCancel: closeInline,
        onExecute: async (payload) => {
          await deleteVaultPasskey(cred.id, payload, drawerSignal);
          if (!drawerSignal.aborted) renderVaultView(root, label('passkeyRemoved'));
        },
      });
      host.append(
        el('div', 'vault-drawer-title', `${t('commands.delete')} · ${cred.label}`),
        auth.bar,
      );
      auth.focusPrimary();
    });
  };

  const toolbar = el('div', 'vault-toolbar');
  toolbar.append(
    search,
    btn(`+ ${t('commands.create')}`, openCreateDrawer, 'btn-primary btn-sm'),
    btn(label('import'), openImportDrawer, 'btn-secondary btn-sm'),
    btn(label('export'), openExportDrawer, 'btn-secondary btn-sm'),
    btn(
      t('fileBrowser.refresh'),
      () => {
        renderVaultView(root);
      },
      'btn-secondary btn-sm',
    ),
  );

  root.replaceChildren(passkeyStrip, toolbar, drawer, list);
  if (bannerMessage) {
    const info = el('div', 'setting-info', bannerMessage);
    info.role = 'status';
    root.prepend(info);
  }

  void getVaultPasskeyStatus(signal)
    .then((pkStatus) => {
      if (signal.aborted) return;
      passkeyAvailable = pkStatus.available;
      renderPasskeyStrip(
        passkeyStrip,
        pkStatus,
        openPasskeyRegisterDrawer,
        openPasskeyDeleteDrawer,
      );
    })
    .catch(() => {
      // Ignore passkey probe errors; installation password fallback remains active.
    });

  const expandEntry = (itemEl: HTMLElement, entryName: string, mode: 'unlock' | 'delete'): void => {
    const isSame = activeExpandedRow === itemEl;
    if (isSame && mode === 'unlock') {
      closeInline();
      return;
    }
    closeInline();

    activeExpandedRow = itemEl;
    itemEl.dataset.expanded = 'true';
    const body = itemEl.querySelector<HTMLElement>('.vault-item-body');
    if (!body) return;
    body.hidden = false;

    activeInlineAbort = new AbortController();
    const rowSignal = AbortSignal.any([signal, activeInlineAbort.signal]);
    attachIdleAutoClose(body, rowSignal, closeInline);

    if (mode === 'delete') {
      const auth = createAuthBar({
        actionText: t('commands.delete'),
        danger: true,
        canUsePasskey: passkeyAvailable,
        signal: rowSignal,
        onCancel: closeInline,
        onExecute: async (payload) => {
          await vaultRequest('delete', rowSignal, { ...payload, name: entryName });
          if (!rowSignal.aborted) renderVaultView(root);
        },
      });
      body.replaceChildren(auth.bar);
      auth.focusPrimary();
      return;
    }

    const renderUnlockedEditor = (entry: VaultEntry): void => {
      let setErr: (msg: string) => void = () => {};
      const editor = createCompactEditor((msg) => {
        setErr(msg);
      }, entry);
      const deleteBtn = btn(
        t('commands.delete'),
        () => {
          expandEntry(itemEl, entryName, 'delete');
        },
        'btn-danger btn-sm',
      );
      const auth = createAuthBar({
        actionText: t('modal.save'),
        canUsePasskey: passkeyAvailable,
        signal: rowSignal,
        onCancel: closeInline,
        extraButtons: [deleteBtn],
        onExecute: async (payload) => {
          await vaultRequest('set', rowSignal, {
            ...payload,
            name: entryName,
            entry: editor.readEntry(),
          });
          if (!rowSignal.aborted) renderVaultView(root);
        },
      });
      setErr = (msg) => {
        auth.error.textContent = msg;
      };
      const hint = el('div', 'vault-timeout-hint', label('timeout'));
      body.replaceChildren(editor.container, auth.bar, hint);
    };

    const unlockAuth = createAuthBar({
      actionText: t('fileBrowser.open'),
      canUsePasskey: passkeyAvailable,
      signal: rowSignal,
      onCancel: closeInline,
      onExecute: async (payload) => {
        const entry = await vaultRequest<VaultEntry>('get', rowSignal, {
          ...payload,
          name: entryName,
        });
        if (!rowSignal.aborted) renderUnlockedEditor(entry);
      },
    });
    body.replaceChildren(unlockAuth.bar);
    unlockAuth.focusPrimary();
  };

  void vaultRequest<VaultSummary[]>('list', signal)
    .then((entries) => {
      if (signal.aborted) return;
      const renderRows = (): void => {
        closeInline();
        const term = search.value.toLowerCase().trim();
        list.replaceChildren();
        for (const summary of entries) {
          const { name, description, tags, fields } = summary;
          if (
            term &&
            ![name, description, ...tags, ...fields].some((s) => s.toLowerCase().includes(term))
          ) {
            continue;
          }
          const item = el('div', 'vault-item');
          const header = el('div', 'vault-item-header');
          header.tabIndex = 0;
          header.setAttribute('role', 'button');
          header.setAttribute('aria-label', name);

          const chevron = el('span', 'vault-chevron', '▸');
          const main = el('div', 'vault-item-main');
          const titleLine = el('div', 'vault-item-title-line');
          titleLine.append(el('span', 'vault-item-name', name));
          if (description) titleLine.append(el('span', 'vault-item-desc', description));
          main.append(titleLine);

          const metaLine = el('div', 'vault-item-meta');
          for (const tag of tags) metaLine.append(el('span', 'vault-tag', '#' + tag));
          metaLine.append(el('span', 'vault-field-summary', fields.join(' · ')));
          main.append(metaLine);

          const delBtn = btn(
            '×',
            () => {
              expandEntry(item, name, 'delete');
            },
            'vault-row-delete',
          );
          delBtn.title = t('commands.delete');
          delBtn.setAttribute('aria-label', `${t('commands.delete')} ${name}`);
          delBtn.onclick = (event) => {
            event.stopPropagation();
            expandEntry(item, name, 'delete');
          };

          header.onclick = () => {
            expandEntry(item, name, 'unlock');
          };
          header.onkeydown = (event) => {
            if (event.key === 'Enter' || event.key === ' ') {
              event.preventDefault();
              expandEntry(item, name, 'unlock');
            }
          };

          const body = el('div', 'vault-item-body');
          body.hidden = true;

          header.append(chevron, main, delBtn);
          item.append(header, body);
          list.append(item);
        }
        if (!list.childElementCount) list.append(el('div', 'api-key-empty', label('empty')));
      };
      search.oninput = renderRows;
      renderRows();
    })
    .catch((err: unknown) => {
      if (!signal.aborted) {
        loading.textContent =
          err instanceof VaultError ? err.message : t('connect.setup.requestFailed');
      }
    });
}
