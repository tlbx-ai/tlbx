import { openSettings } from './settings/panel';
import { switchSettingsTab } from './settings/tabs';

export interface VoiceVaultEntryMeta {
  name: string;
  description?: string;
  tags?: string[];
  fields: string[];
}

export interface VoiceKeySetupOptions {
  provider: string;
  engineLabel: string;
  vaultEntries: VoiceVaultEntryMeta[];
  onConfigured: () => Promise<void>;
}

interface FlatVaultOption {
  entry: string;
  field: string;
  description: string;
  tags: string[];
  searchBlob: string;
  relevance: number;
}

let overlayEl: HTMLElement | null = null;

function providerDisplayName(provider: string): string {
  switch (provider) {
    case 'google':
      return 'Google AI Studio';
    case 'openai':
      return 'OpenAI';
    case 'anthropic':
      return 'Anthropic';
    case 'xai':
      return 'xAI';
    default:
      return provider;
  }
}

function providerKeywords(provider: string): string[] {
  switch (provider) {
    case 'google':
      return ['google', 'gemini', 'aistudio', 'ai_studio', 'vertex'];
    case 'openai':
      return ['openai', 'gpt', 'chatgpt'];
    case 'anthropic':
      return ['anthropic', 'claude'];
    case 'xai':
      return ['xai', 'grok'];
    default:
      return [provider];
  }
}

function scoreRelevance(
  provider: string,
  entry: string,
  field: string,
  description: string,
  tags: string[],
): number {
  const haystack = `${entry} ${field} ${description} ${tags.join(' ')}`.toLowerCase();
  let score = 0;
  for (const kw of providerKeywords(provider)) {
    if (haystack.includes(kw)) score += 10;
  }
  const fieldLower = field.toLowerCase();
  if (fieldLower.includes('key') || fieldLower.includes('token')) score += 3;
  if (entry.toLowerCase() === `tlbx-ai-${provider}`) score += 5;
  return score;
}

function buildFlatOptions(provider: string, entries: VoiceVaultEntryMeta[]): FlatVaultOption[] {
  const flat: FlatVaultOption[] = [];
  for (const item of entries) {
    const desc = item.description ?? '';
    const tags = item.tags ?? [];
    for (const field of item.fields) {
      flat.push({
        entry: item.name,
        field,
        description: desc,
        tags,
        searchBlob: `${item.name} ${field} ${desc} ${tags.join(' ')}`.toLowerCase(),
        relevance: scoreRelevance(provider, item.name, field, desc, tags),
      });
    }
  }
  flat.sort((a, b) => b.relevance - a.relevance || a.entry.localeCompare(b.entry));
  return flat;
}

function closeSetupModal(): void {
  overlayEl?.remove();
  overlayEl = null;
}

async function saveProviderPayload(provider: string, body: unknown): Promise<void> {
  const res = await fetch(`/api/ai/providers/${encodeURIComponent(provider)}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
  if (!res.ok) {
    throw new Error(`HTTP ${res.status}`);
  }
}

function renderVaultList(
  container: HTMLElement,
  options: FlatVaultOption[],
  query: string,
  onSelect: (opt: FlatVaultOption) => void,
): void {
  const tokens = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const matched =
    tokens.length === 0
      ? options
      : options.filter((opt) => tokens.every((tok) => opt.searchBlob.includes(tok)));

  container.replaceChildren();
  if (matched.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'voice-key-setup-empty';
    empty.textContent =
      options.length === 0
        ? 'Noch keine Einträge im tlbx Secret Vault vorhanden.'
        : 'Keine passenden Secret-Vault-Einträge gefunden.';
    container.append(empty);
    return;
  }

  for (const opt of matched.slice(0, 40)) {
    const row = document.createElement('div');
    row.className = 'voice-key-setup-item';
    if (opt.relevance >= 10) row.classList.add('suggested');

    const meta = document.createElement('div');
    meta.className = 'voice-key-setup-item-meta';

    const title = document.createElement('div');
    title.className = 'voice-key-setup-item-title';
    title.textContent = `${opt.entry} / ${opt.field}`;
    meta.append(title);

    const subParts: string[] = [];
    if (opt.description) subParts.push(opt.description);
    if (opt.tags.length > 0) subParts.push(opt.tags.map((tag) => `#${tag}`).join(' '));
    if (subParts.length > 0) {
      const sub = document.createElement('div');
      sub.className = 'voice-key-setup-item-sub';
      sub.textContent = subParts.join(' · ');
      meta.append(sub);
    }

    const assignBtn = document.createElement('button');
    assignBtn.type = 'button';
    assignBtn.className = 'voice-recording-btn primary';
    assignBtn.textContent = 'Zuordnen';
    assignBtn.addEventListener('click', () => {
      onSelect(opt);
    });

    row.append(meta, assignBtn);
    container.append(row);
  }
}

export function openVoiceKeySetupModal(opts: VoiceKeySetupOptions): void {
  closeSetupModal();

  const providerLabel = providerDisplayName(opts.provider);
  const flatOptions = buildFlatOptions(opts.provider, opts.vaultEntries);

  const overlay = document.createElement('div');
  overlay.className = 'voice-recordings-overlay';
  overlay.addEventListener('click', (e) => {
    if (e.target === overlay) closeSetupModal();
  });

  const dialog = document.createElement('div');
  dialog.className = 'voice-recordings-dialog voice-key-setup-dialog';
  dialog.setAttribute('role', 'dialog');
  dialog.setAttribute('aria-modal', 'true');

  const header = document.createElement('div');
  header.className = 'voice-recordings-header';

  const titleWrap = document.createElement('div');
  const title = document.createElement('h3');
  title.textContent = `${providerLabel} API-Key fehlt`;
  const subtitle = document.createElement('p');
  subtitle.className = 'voice-key-setup-subtitle';
  subtitle.textContent = `Für ${opts.engineLabel} ein Secret aus dem tlbx Secret Vault zuordnen oder einen neuen Key speichern.`;
  titleWrap.append(title, subtitle);

  const closeBtn = document.createElement('button');
  closeBtn.type = 'button';
  closeBtn.className = 'voice-recordings-close';
  closeBtn.textContent = '×';
  closeBtn.setAttribute('aria-label', 'Close');
  closeBtn.addEventListener('click', closeSetupModal);
  header.append(titleWrap, closeBtn);

  const body = document.createElement('div');
  body.className = 'voice-key-setup-body';

  const errorEl = document.createElement('div');
  errorEl.className = 'voice-key-setup-error hidden';
  errorEl.setAttribute('role', 'alert');

  const showError = (message: string): void => {
    errorEl.textContent = message;
    errorEl.classList.remove('hidden');
  };

  const searchLabel = document.createElement('label');
  searchLabel.className = 'voice-key-setup-label';
  searchLabel.textContent = 'In tlbx Secrets suchen & zuordnen';

  const searchInput = document.createElement('input');
  searchInput.type = 'search';
  searchInput.className = 'voice-key-setup-search';
  searchInput.placeholder = `z. B. ${opts.provider}, api_key, Tag…`;
  searchInput.autocomplete = 'off';

  const listEl = document.createElement('div');
  listEl.className = 'voice-key-setup-list';

  let busy = false;
  const assignVaultOption = async (opt: FlatVaultOption): Promise<void> => {
    if (busy) return;
    busy = true;
    errorEl.classList.add('hidden');
    try {
      await saveProviderPayload(opts.provider, {
        vaultEntry: opt.entry,
        vaultField: opt.field,
      });
      closeSetupModal();
      await opts.onConfigured();
    } catch (err) {
      busy = false;
      showError(
        `Zuordnung fehlgeschlagen (${err instanceof Error ? err.message : String(err)}). Prüfe, ob das Feld nicht leer ist.`,
      );
    }
  };

  renderVaultList(listEl, flatOptions, '', (opt) => {
    void assignVaultOption(opt);
  });
  searchInput.addEventListener('input', () => {
    renderVaultList(listEl, flatOptions, searchInput.value, (opt) => {
      void assignVaultOption(opt);
    });
  });

  const divider = document.createElement('div');
  divider.className = 'voice-key-setup-divider';
  divider.textContent = 'oder neuen Key direkt im Secret Vault speichern';

  const pasteRow = document.createElement('div');
  pasteRow.className = 'voice-key-setup-paste-row';

  const keyInput = document.createElement('input');
  keyInput.type = 'password';
  keyInput.className = 'voice-key-setup-input';
  keyInput.placeholder = `${providerLabel} API-Key einfügen…`;
  keyInput.autocomplete = 'off';
  keyInput.spellcheck = false;

  const saveBtn = document.createElement('button');
  saveBtn.type = 'button';
  saveBtn.className = 'voice-recording-btn primary';
  saveBtn.textContent = 'Speichern & starten';
  saveBtn.addEventListener('click', () => {
    const val = keyInput.value.trim();
    if (!val || busy) return;
    busy = true;
    errorEl.classList.add('hidden');
    void (async () => {
      try {
        await saveProviderPayload(opts.provider, { apiKey: val });
        closeSetupModal();
        await opts.onConfigured();
      } catch (err) {
        busy = false;
        showError(
          `Speichern fehlgeschlagen (${err instanceof Error ? err.message : String(err)}).`,
        );
      }
    })();
  });
  keyInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter') saveBtn.click();
  });

  pasteRow.append(keyInput, saveBtn);

  const footer = document.createElement('div');
  footer.className = 'voice-key-setup-footer';
  const settingsBtn = document.createElement('button');
  settingsBtn.type = 'button';
  settingsBtn.className = 'voice-recording-btn';
  settingsBtn.textContent = 'AI & Voice Einstellungen öffnen';
  settingsBtn.addEventListener('click', () => {
    closeSetupModal();
    openSettings();
    switchSettingsTab('ai-voice');
  });
  footer.append(settingsBtn);

  body.append(errorEl, searchLabel, searchInput, listEl, divider, pasteRow, footer);
  dialog.append(header, body);
  overlay.append(dialog);
  document.body.append(overlay);
  overlayEl = overlay;

  setTimeout(() => {
    if (flatOptions.length > 0) searchInput.focus();
    else keyInput.focus();
  }, 20);
}
