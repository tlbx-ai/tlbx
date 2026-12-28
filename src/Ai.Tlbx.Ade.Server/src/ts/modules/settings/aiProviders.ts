import { refreshVoiceAvailability } from '../voice';

interface AiProviderStatus {
  id: string;
  configured: boolean;
  keyPreview: string | null;
  vaultEntry?: string | null;
  vaultField?: string | null;
  isManagedVaultEntry?: boolean;
}

interface AiVaultEntryMeta {
  name: string;
  fields: string[];
}

interface AiVoiceProviderMeta {
  id: string;
  name: string;
  model: string;
  requiresWorker: boolean;
  voices: string[];
}

interface AiSettings {
  providers: AiProviderStatus[];
  vaultEntries?: AiVaultEntryMeta[];
  voiceProvider?: string;
  voiceProviders?: AiVoiceProviderMeta[];
  workerModel: string;
  workerModels: { id: string; name: string; provider: string }[];
}

const VAULT_VALUE_SEP = '\u0000';
let bound = false;

async function request(path: string, body?: unknown): Promise<AiSettings> {
  const response = await fetch(
    `/api/ai/${path}`,
    body === undefined
      ? {}
      : {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(body),
        },
  );
  if (!response.ok) throw new Error(`AI settings could not be saved (${response.status})`);
  return (await response.json()) as AiSettings;
}

function encodeVaultValue(entry: string, field: string): string {
  return `${entry}${VAULT_VALUE_SEP}${field}`;
}

function decodeVaultValue(raw: string): { entry: string; field: string } | null {
  const idx = raw.indexOf(VAULT_VALUE_SEP);
  if (idx <= 0 || idx === raw.length - 1) return null;
  return { entry: raw.slice(0, idx), field: raw.slice(idx + 1) };
}

function formatProviderStatus(provider: AiProviderStatus): string {
  if (!provider.configured) return 'No key configured';
  const vaultLabel =
    provider.vaultEntry && provider.vaultField
      ? `Vault: ${provider.vaultEntry} / ${provider.vaultField}`
      : 'Key saved';
  return provider.keyPreview ? `${vaultLabel} · ${provider.keyPreview}` : vaultLabel;
}

function renderVaultSelect(provider: AiProviderStatus, vaultEntries: AiVaultEntryMeta[]): void {
  const select = document.getElementById(`ai-vault-${provider.id}`) as HTMLSelectElement | null;
  if (!select) return;

  const options: HTMLOptionElement[] = [new Option('Secret Vault…', '')];
  for (const entry of vaultEntries) {
    for (const field of entry.fields) {
      options.push(new Option(`${entry.name} / ${field}`, encodeVaultValue(entry.name, field)));
    }
  }
  select.replaceChildren(...options);

  const selectedValue =
    provider.configured && provider.vaultEntry && provider.vaultField
      ? encodeVaultValue(provider.vaultEntry, provider.vaultField)
      : '';
  select.value = selectedValue;
}

function renderVoiceEngineControls(settings: AiSettings): void {
  const voiceProviders = settings.voiceProviders ?? [];
  const selectedVoiceProvider = settings.voiceProvider ?? 'google';
  const voiceSelect = document.getElementById('ai-voice-provider') as HTMLSelectElement | null;
  if (voiceSelect && voiceProviders.length > 0) {
    voiceSelect.replaceChildren(...voiceProviders.map((vp) => new Option(vp.name, vp.id)));
    voiceSelect.value = selectedVoiceProvider;
  }

  const activeMeta = voiceProviders.find((vp) => vp.id === selectedVoiceProvider);
  const requiresWorker = activeMeta
    ? activeMeta.requiresWorker
    : selectedVoiceProvider === 'openai';
  const workerRow = document.getElementById('ai-worker-model-row');
  if (workerRow) {
    workerRow.classList.toggle('hidden', !requiresWorker);
  }
}

function render(settings: AiSettings): void {
  const vaultEntries = settings.vaultEntries ?? [];
  for (const provider of settings.providers) {
    const status = document.getElementById(`ai-key-status-${provider.id}`);
    if (status) status.textContent = formatProviderStatus(provider);

    renderVaultSelect(provider, vaultEntries);

    const remove = document.getElementById(
      `ai-key-remove-${provider.id}`,
    ) as HTMLButtonElement | null;
    if (remove) {
      remove.disabled = !provider.configured;
      remove.textContent =
        provider.configured && provider.isManagedVaultEntry === false ? 'Unlink' : 'Remove';
    }
  }
  renderVoiceEngineControls(settings);
  const model = document.getElementById('ai-worker-model') as HTMLSelectElement | null;
  if (model) {
    model.replaceChildren(
      ...settings.workerModels.map((m) => new Option(`${m.name} · ${m.provider}`, m.id)),
    );
    model.value = settings.workerModel;
  }
}

async function update(path: string, body: unknown): Promise<void> {
  const status = document.getElementById('ai-settings-status');
  try {
    render(await request(path, body));
    await refreshVoiceAvailability();
    if (status) status.textContent = 'Saved. New voice sessions use these settings.';
  } catch (error) {
    if (status) status.textContent = String(error);
  }
}

export async function initAiProviderSettings(): Promise<void> {
  if (!bound) {
    bound = true;
    for (const provider of ['openai', 'google', 'anthropic', 'xai']) {
      document.getElementById(`ai-vault-${provider}`)?.addEventListener('change', (event) => {
        const raw = (event.target as HTMLSelectElement).value;
        if (!raw) {
          void update(`providers/${provider}`, { apiKey: null });
          return;
        }
        const parsed = decodeVaultValue(raw);
        if (!parsed) return;
        void update(`providers/${provider}`, {
          vaultEntry: parsed.entry,
          vaultField: parsed.field,
        });
      });
      document.getElementById(`ai-key-save-${provider}`)?.addEventListener('click', () => {
        const input = document.getElementById(`ai-key-${provider}`) as HTMLInputElement | null;
        const key = input?.value.trim();
        if (!key) return;
        if (input) input.value = '';
        void update(`providers/${provider}`, { apiKey: key });
      });
      document.getElementById(`ai-key-remove-${provider}`)?.addEventListener('click', () => {
        void update(`providers/${provider}`, { apiKey: null });
      });
    }
    document.getElementById('ai-voice-provider')?.addEventListener('change', (event) => {
      void update('settings', { voiceProvider: (event.target as HTMLSelectElement).value });
    });
    document.getElementById('ai-worker-model')?.addEventListener('change', (event) => {
      void update('settings', { workerModel: (event.target as HTMLSelectElement).value });
    });
  }
  try {
    render(await request('settings'));
  } catch {
    const status = document.getElementById('ai-settings-status');
    if (status) status.textContent = 'AI settings unavailable';
  }
}
