/**
 * Secure human-in-the-loop credential prompt bar.
 * Driven by `/ws/state` (`secret-prompt-snapshot`, `secret-prompt-state`).
 * Submissions go directly to the UI-cookie-only `/api/secrets/prompts/{id}/submit`
 * endpoint and are saved encrypted into tlbx Secret Vault without returning values to the agent.
 */

export interface SecretPromptFieldSpec {
  key: string;
  label: string;
  secret: boolean;
  placeholder: string | null;
  required: boolean;
}

export interface SecretPromptItem {
  requestId: string;
  sessionId: string;
  sessionLabel: string | null;
  name: string;
  purpose: string;
  description: string;
  overwrite: boolean;
  fields: SecretPromptFieldSpec[];
  timeoutSeconds: number;
  createdAt: string | null;
  originPeerName: string | null;
  originPeerNodeId: string | null;
}

export interface SecretPromptWsMessage {
  type?: string;
  action?: string;
  requestId?: string;
  item?: Record<string, unknown> | null;
  items?: Array<Record<string, unknown>>;
}

const activePrompts = new Map<string, SecretPromptItem>();
const CHANGED_EVENT = 'tlbx:secret-prompt-state-changed';

function dispatchChanged(): void {
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function') {
    window.dispatchEvent(new CustomEvent(CHANGED_EVENT));
  }
}

function parseOptionalString(value: unknown): string | null {
  return typeof value === 'string' && value.trim().length > 0 ? value.trim() : null;
}

function parseFieldSpec(raw: unknown): SecretPromptFieldSpec | null {
  if (!raw || typeof raw !== 'object') return null;
  const obj = raw as Record<string, unknown>;
  const key = parseOptionalString(obj.key);
  if (!key) return null;
  return {
    key,
    label: parseOptionalString(obj.label) ?? key,
    secret: obj.secret !== false,
    placeholder: parseOptionalString(obj.placeholder),
    required: obj.required !== false,
  };
}

function parsePromptItem(raw: Record<string, unknown>): SecretPromptItem | null {
  const requestId = parseOptionalString(raw.requestId);
  const name = parseOptionalString(raw.name);
  if (!requestId || !name) return null;
  const rawFields = Array.isArray(raw.fields)
    ? raw.fields.map(parseFieldSpec).filter((f): f is SecretPromptFieldSpec => f !== null)
    : [];
  return {
    requestId,
    sessionId: parseOptionalString(raw.sessionId) ?? 'ad-hoc',
    sessionLabel: parseOptionalString(raw.sessionLabel),
    name,
    purpose: parseOptionalString(raw.purpose) ?? '',
    description: parseOptionalString(raw.description) ?? '',
    overwrite: raw.overwrite !== false,
    fields: rawFields,
    timeoutSeconds: typeof raw.timeoutSeconds === 'number' ? raw.timeoutSeconds : 300,
    createdAt: parseOptionalString(raw.createdAt),
    originPeerName: parseOptionalString(raw.originPeerName),
    originPeerNodeId: parseOptionalString(raw.originPeerNodeId),
  };
}

function itemKey(item: Pick<SecretPromptItem, 'originPeerNodeId' | 'requestId'>): string {
  return `${item.originPeerNodeId ?? 'local'}:${item.requestId}`;
}

export function getActiveSecretPrompts(): SecretPromptItem[] {
  return Array.from(activePrompts.values());
}

export function resetSecretPromptStateForTests(): void {
  activePrompts.clear();
}

export function tryHandleSecretPromptWsMessage(rawMessage: unknown): boolean {
  if (!rawMessage || typeof rawMessage !== 'object') return false;
  const data = rawMessage as SecretPromptWsMessage;
  if (data.type === 'secret-prompt-snapshot') {
    activePrompts.clear();
    if (Array.isArray(data.items)) {
      for (const raw of data.items) {
        const parsed = parsePromptItem(raw);
        if (parsed) activePrompts.set(itemKey(parsed), parsed);
      }
    }
    dispatchChanged();
    return true;
  }

  if (data.type === 'secret-prompt-state') {
    const requestId = parseOptionalString(data.requestId);
    if (data.action === 'pending' && data.item) {
      const parsed = parsePromptItem(data.item);
      if (parsed) activePrompts.set(itemKey(parsed), parsed);
    } else if (requestId) {
      for (const [key, existing] of activePrompts.entries()) {
        if (existing.requestId === requestId) {
          activePrompts.delete(key);
        }
      }
    }
    dispatchChanged();
    return true;
  }

  return false;
}

async function submitSecretPrompt(
  requestId: string,
  values: Record<string, string>,
): Promise<{ ok: boolean; error?: string }> {
  const response = await fetch(`/api/secrets/prompts/${encodeURIComponent(requestId)}/submit`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    credentials: 'same-origin',
    body: JSON.stringify({ values }),
  });
  if (response.ok) return { ok: true };
  try {
    const body = (await response.json()) as { error?: string };
    return { ok: false, error: body.error ?? `Save failed (${response.status}).` };
  } catch {
    return { ok: false, error: `Save failed (${response.status}).` };
  }
}

async function cancelSecretPrompt(requestId: string): Promise<void> {
  await fetch(`/api/secrets/prompts/${encodeURIComponent(requestId)}/cancel`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    credentials: 'same-origin',
    body: JSON.stringify({ reason: 'Cancelled by user.' }),
  }).catch(() => {});
}

function buildSecretPromptCard(item: SecretPromptItem): HTMLElement {
  const card = document.createElement('form');
  card.className = 'elevated-bar-card secret-prompt-card';
  card.dataset.secretPromptId = item.requestId;
  card.autocomplete = 'off';

  const header = document.createElement('div');
  header.className = 'elevated-bar-main';

  const info = document.createElement('div');
  info.className = 'elevated-bar-info';

  const badges = document.createElement('div');
  badges.className = 'elevated-bar-badges';

  const vaultBadge = document.createElement('span');
  vaultBadge.className = 'elevated-bar-badge secret-prompt-badge-vault';
  vaultBadge.textContent = 'SECRET VAULT';
  badges.appendChild(vaultBadge);

  const nameBadge = document.createElement('span');
  nameBadge.className = 'elevated-bar-badge';
  nameBadge.textContent = item.name;
  badges.appendChild(nameBadge);

  if (item.sessionLabel) {
    const sessionBadge = document.createElement('span');
    sessionBadge.className = 'elevated-bar-badge';
    sessionBadge.textContent = item.sessionLabel;
    badges.appendChild(sessionBadge);
  }

  const purpose = document.createElement('div');
  purpose.className = 'elevated-bar-purpose';
  purpose.textContent = item.purpose;

  info.append(badges, purpose);
  header.appendChild(info);

  const fieldsGrid = document.createElement('div');
  fieldsGrid.className = 'secret-prompt-fields';

  const inputs = new Map<string, HTMLInputElement>();
  for (const field of item.fields) {
    const row = document.createElement('label');
    row.className = 'secret-prompt-field';

    const labelEl = document.createElement('span');
    labelEl.className = 'secret-prompt-field-label';
    labelEl.textContent = field.label;

    const inputWrap = document.createElement('div');
    inputWrap.className = 'secret-prompt-input-wrap';

    const input = document.createElement('input');
    input.className = 'secret-prompt-input';
    input.type = field.secret ? 'password' : 'text';
    input.autocomplete = 'off';
    input.spellcheck = false;
    input.required = field.required;
    if (field.placeholder) input.placeholder = field.placeholder;
    input.addEventListener('keydown', (event) => {
      event.stopPropagation();
    });
    inputs.set(field.key, input);
    inputWrap.appendChild(input);

    if (field.secret) {
      const toggle = document.createElement('button');
      toggle.type = 'button';
      toggle.className = 'secret-prompt-toggle-btn';
      toggle.textContent = 'Show';
      toggle.addEventListener('click', () => {
        const reveal = input.type === 'password';
        input.type = reveal ? 'text' : 'password';
        toggle.textContent = reveal ? 'Hide' : 'Show';
      });
      inputWrap.appendChild(toggle);
    }

    row.append(labelEl, inputWrap);
    fieldsGrid.appendChild(row);
  }

  const errorEl = document.createElement('div');
  errorEl.className = 'secret-prompt-error';
  errorEl.setAttribute('role', 'alert');
  errorEl.hidden = true;

  const actions = document.createElement('div');
  actions.className = 'elevated-bar-actions secret-prompt-actions';

  const hint = document.createElement('span');
  hint.className = 'secret-prompt-hint';
  hint.textContent = 'Encrypted in Secret Vault · values are never returned to the agent';

  const btnCancel = document.createElement('button');
  btnCancel.type = 'button';
  btnCancel.className = 'elevated-bar-btn elevated-bar-btn-deny';
  btnCancel.textContent = 'Cancel';

  const btnSave = document.createElement('button');
  btnSave.type = 'submit';
  btnSave.className = 'elevated-bar-btn elevated-bar-btn-approve';
  btnSave.textContent = 'Save to Vault';

  const clearInputs = (): void => {
    for (const input of inputs.values()) input.value = '';
  };

  btnCancel.addEventListener('click', () => {
    btnCancel.disabled = true;
    btnSave.disabled = true;
    clearInputs();
    void cancelSecretPrompt(item.requestId);
  });

  card.addEventListener('submit', (event) => {
    event.preventDefault();
    if (btnSave.disabled) return;
    const values: Record<string, string> = {};
    for (const [key, input] of inputs.entries()) {
      values[key] = input.value;
    }
    btnSave.disabled = true;
    btnCancel.disabled = true;
    errorEl.hidden = true;
    void submitSecretPrompt(item.requestId, values).then((result) => {
      if (result.ok) {
        clearInputs();
      } else {
        btnSave.disabled = false;
        btnCancel.disabled = false;
        errorEl.textContent = result.error ?? 'Failed to save credentials.';
        errorEl.hidden = false;
      }
    });
  });

  actions.append(hint, btnCancel, btnSave);
  card.append(header, fieldsGrid, errorEl, actions);
  return card;
}

export function initializeSecretPromptBar(args: {
  host: HTMLElement;
  onVisibilityChange?: (visible: boolean) => void;
}): () => void {
  const container = document.createElement('div');
  container.className = 'elevated-bar-stack secret-prompt-stack';
  container.hidden = true;
  args.host.prepend(container);

  const renderedIds = new Set<string>();
  let lastVisible = false;

  const sync = (): void => {
    const items = getActiveSecretPrompts();
    const visible = items.length > 0;
    container.hidden = !visible;

    const activeIds = new Set(items.map((item) => item.requestId));
    for (const child of Array.from(container.children)) {
      const id = (child as HTMLElement).dataset.secretPromptId ?? '';
      if (!activeIds.has(id)) {
        child.remove();
        renderedIds.delete(id);
      }
    }

    for (const item of items) {
      if (!renderedIds.has(item.requestId)) {
        renderedIds.add(item.requestId);
        const card = buildSecretPromptCard(item);
        container.appendChild(card);
        card.querySelector<HTMLInputElement>('input')?.focus();
      }
    }

    if (visible !== lastVisible) {
      lastVisible = visible;
      args.onVisibilityChange?.(visible);
    }
  };

  window.addEventListener(CHANGED_EVENT, sync);
  sync();
  return sync;
}
