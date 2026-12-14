import { t } from '../i18n';

interface Summary {
  name: string;
  description: string;
  tags: string[];
  fields: string[];
  binaryFields: string[];
}
interface Entry extends Omit<Summary, 'fields'> {
  fields: Record<string, string>;
}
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

class VaultError extends Error {}
function failure(reason: unknown): string {
  if (reason instanceof VaultError) return reason.message;
  return reason instanceof SyntaxError ? label('invalid') : t('connect.setup.requestFailed');
}

async function request<T>(
  action: string,
  signal: AbortSignal,
  data: object | string = {},
): Promise<T> {
  const response = await fetch('/api/vault/' + action, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    cache: 'no-store',
    body: typeof data === 'string' ? data : JSON.stringify(data),
    signal,
  });
  if (!response.ok) {
    const errors: Record<number, string> = {
      400: label('invalid'),
      401: label('passwordError'),
      403: label('passwordError'),
      409: t('fileBrowser.nameConflict'),
      429: label('retry'),
    };
    throw new VaultError(errors[response.status] ?? t('connect.setup.requestFailed'));
  }
  if (action === 'set' || action === 'delete') return undefined as T;
  return (await response.json()) as T;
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

function showList(root: HTMLElement, message = ''): void {
  current?.abort();
  current = new AbortController();
  const { signal } = current;
  const search = input(t('appServerControl.activity.search'), '', 'search');
  const list = element('div', 'api-key-list');
  const status = element('div', 'api-key-empty', t('settings.general.loading'));
  status.role = 'status';
  const open = (action: Action, name?: string): void => {
    showForm(root, action, name);
  };
  root.replaceChildren(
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

  void request<Summary[]>('list', signal)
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

type Action = 'get' | 'set' | 'delete' | 'import' | 'export';

function showForm(root: HTMLElement, action: Action, name?: string, entry?: Entry): void {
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
  form.append(
    labeled(t('connect.setup.password'), password),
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

  const run = async (): Promise<void> => {
    if (submit.disabled) return;
    submit.disabled = true;
    error.textContent = '';
    const auth = { password: password.value, name };
    password.value = '';
    try {
      if (action === 'get') {
        const value = await request<Entry>('get', signal, auth);
        if (!signal.aborted) showForm(root, 'set', name, value);
        return;
      }
      if (action === 'export') {
        const value = await request<unknown>('export', signal, auth);
        if (!signal.aborted) download(value);
      } else if (action === 'import') {
        const file = archive.files?.[0];
        if (!file) return;
        // Validate that the file is exactly one JSON value before embedding it.
        // Preserve duplicate properties for the server to reject, including field names.
        const raw = await file.text();
        JSON.parse(raw);
        const body =
          '{"password":' +
          JSON.stringify(auth.password) +
          ',"conflict":' +
          JSON.stringify(conflict.value) +
          ',"archive":' +
          raw +
          '}';
        const result = await request<ImportResult>('import', signal, body);
        if (!signal.aborted)
          showList(
            root,
            label('result')
              .replace('{imported}', String(result.imported))
              .replace('{skipped}', String(result.skipped))
              .replace('{renamed}', String(result.renamed)),
          );
        return;
      } else {
        await request<unknown>(action, signal, { ...auth, entry: readEntry?.() });
      }
      if (!signal.aborted) close();
    } catch (reason) {
      if (signal.aborted) return;
      error.textContent = failure(reason);
      password.focus();
    } finally {
      submit.disabled = false;
    }
  };
  form.onsubmit = (event) => {
    event.preventDefault();
    void run();
  };
}

function editor(form: HTMLFormElement, error: HTMLElement, entry?: Entry): () => Entry {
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
