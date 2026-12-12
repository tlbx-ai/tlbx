import { createLogger } from '../logging';
import {
  getModDeviceMode,
  getMountedModErrors,
  isModSafeMode,
  onModRuntimeChange,
  setModDeviceMode,
} from './modRuntime';
import type { ModDeviceMode, ModInfoDto, ModListResponse, ModSettingDefinition } from './types';

const log = createLogger('mods-ui');

let panelContainer: HTMLElement | null = null;
let initialized = false;
let currentList: ModListResponse | null = null;

export function initModsSettingsPanel(): void {
  panelContainer = document.getElementById('settings-mods-root');
  if (!panelContainer || initialized) return;
  initialized = true;

  onModRuntimeChange(() => {
    if (
      panelContainer &&
      !panelContainer.closest('.settings-panel')?.classList.contains('hidden')
    ) {
      void refreshModsSettingsPanel();
    }
  });

  void refreshModsSettingsPanel();
}

export async function refreshModsSettingsPanel(): Promise<void> {
  if (!panelContainer) {
    panelContainer = document.getElementById('settings-mods-root');
  }
  if (!panelContainer) return;

  try {
    const res = await fetch('/api/mods', { credentials: 'same-origin' });
    if (!res.ok) {
      renderError(panelContainer, `Could not load mods (HTTP ${res.status}).`);
      return;
    }
    currentList = (await res.json()) as ModListResponse;
    renderPanel(panelContainer, currentList);
  } catch (err: unknown) {
    const msg = err instanceof Error ? err.message : String(err);
    renderError(panelContainer, `Could not load mods: ${msg}`);
  }
}

function renderError(container: HTMLElement, message: string): void {
  container.innerHTML = '';
  const el = document.createElement('div');
  el.className = 'mods-error-banner';
  el.textContent = message;
  container.appendChild(el);
}

function renderPanel(container: HTMLElement, data: ModListResponse): void {
  container.innerHTML = '';

  const deviceMode = getModDeviceMode();
  const safeMode = isModSafeMode();
  const mountedErrors = getMountedModErrors();

  // Header & Global Controls
  const controlsCard = document.createElement('div');
  controlsCard.className = 'mods-controls-card';

  // Device mode selector (All / Styles only / Off on this device - ideal for mobile opt-out)
  const deviceRow = document.createElement('div');
  deviceRow.className = 'mods-control-row';
  deviceRow.innerHTML = `
    <div class="mods-control-info">
      <div class="mods-control-title">This device mode</div>
      <div class="mods-control-desc">Mods apply across all devices by default. Opt out of JS effects or all mods on this browser/phone without affecting the host.</div>
    </div>
  `;
  const deviceSelect = document.createElement('select');
  deviceSelect.className = 'mods-select';
  deviceSelect.setAttribute('aria-label', 'This device mod mode');
  const deviceOptions: Array<{ value: ModDeviceMode; label: string }> = [
    { value: 'default', label: 'All mods (default)' },
    { value: 'styles-only', label: 'Styles only (no JS effects)' },
    { value: 'off', label: 'Off on this device' },
  ];
  for (const opt of deviceOptions) {
    const option = document.createElement('option');
    option.value = opt.value;
    option.textContent = opt.label;
    option.selected = opt.value === deviceMode;
    deviceSelect.appendChild(option);
  }
  deviceSelect.addEventListener('change', () => {
    setModDeviceMode(deviceSelect.value as ModDeviceMode);
  });
  deviceRow.appendChild(deviceSelect);
  controlsCard.appendChild(deviceRow);

  // Global allowScriptMods toggle
  const scriptRow = document.createElement('div');
  scriptRow.className = 'mods-control-row';
  scriptRow.innerHTML = `
    <div class="mods-control-info">
      <div class="mods-control-title">Allow custom JS &amp; HTML mods</div>
      <div class="mods-control-desc">Enabled by default for prompt-created mods. Turn off to restrict this host to CSS and terminal color overrides only.</div>
    </div>
  `;
  const scriptToggle = document.createElement('input');
  scriptToggle.type = 'checkbox';
  scriptToggle.className = 'mods-checkbox';
  scriptToggle.checked = data.allowScriptMods;
  scriptToggle.addEventListener('change', () => {
    void patchGlobalConfig(scriptToggle.checked);
  });
  scriptRow.appendChild(scriptToggle);
  controlsCard.appendChild(scriptRow);

  // Action bar: Import zip + Safe Mode reload
  const actionsRow = document.createElement('div');
  actionsRow.className = 'mods-actions-row';

  const fileInput = document.createElement('input');
  fileInput.type = 'file';
  fileInput.accept = '.zip,.tlbxmod.zip';
  fileInput.hidden = true;
  fileInput.addEventListener('change', () => {
    const file = fileInput.files?.[0];
    if (file) {
      void uploadModArchive(file);
    }
    fileInput.value = '';
  });

  const importBtn = document.createElement('button');
  importBtn.type = 'button';
  importBtn.className = 'mods-btn mods-btn-primary';
  importBtn.textContent = 'Import .tlbxmod.zip';
  importBtn.addEventListener('click', () => {
    fileInput.click();
  });

  const safeBtn = document.createElement('button');
  safeBtn.type = 'button';
  safeBtn.className = 'mods-btn';
  safeBtn.textContent = safeMode ? 'Exit Safe Mode' : 'Reload in Safe Mode';
  safeBtn.addEventListener('click', () => {
    const url = new URL(window.location.href);
    if (safeMode) {
      url.searchParams.delete('safeMode');
      url.searchParams.delete('mods');
    } else {
      url.searchParams.set('safeMode', '1');
    }
    window.location.href = url.toString();
  });

  actionsRow.append(fileInput, importBtn, safeBtn);
  controlsCard.appendChild(actionsRow);

  // Drag-and-drop dropzone
  const dropZone = document.createElement('div');
  dropZone.className = 'mods-dropzone';
  dropZone.textContent =
    'Drop a .tlbxmod.zip pack here, or prompt your AI agent to create/style a mod directly via tlbx MCP.';
  dropZone.addEventListener('dragover', (e) => {
    e.preventDefault();
    dropZone.classList.add('mods-dropzone-active');
  });
  dropZone.addEventListener('dragleave', () => {
    dropZone.classList.remove('mods-dropzone-active');
  });
  dropZone.addEventListener('drop', (e) => {
    e.preventDefault();
    dropZone.classList.remove('mods-dropzone-active');
    const file = e.dataTransfer?.files[0];
    if (file) {
      void uploadModArchive(file);
    }
  });
  controlsCard.appendChild(dropZone);

  container.appendChild(controlsCard);

  // Installed Mods list
  const listEl = document.createElement('div');
  listEl.className = 'mods-list';

  if (data.mods.length === 0) {
    const empty = document.createElement('div');
    empty.className = 'mods-empty';
    empty.textContent =
      'No UI mods installed yet. Try prompting an agent: "Give my tlbx a warm retro CRT style with subtle scanlines."';
    listEl.appendChild(empty);
  } else {
    for (const mod of data.mods) {
      listEl.appendChild(renderModCard(mod, mountedErrors.get(mod.id)));
    }
  }

  container.appendChild(listEl);
}

function appendModMetaSections(
  card: HTMLElement,
  mod: ModInfoDto,
  localError?: { error: string; stack?: string | undefined },
): void {
  if (mod.manifest.description) {
    const desc = document.createElement('div');
    desc.className = 'mods-card-desc';
    desc.textContent = mod.manifest.description;
    card.appendChild(desc);
  }

  const caps = mod.manifest.capabilities ?? [];
  if (caps.length > 0) {
    const pills = document.createElement('div');
    pills.className = 'mods-cap-pills';
    for (const cap of caps) {
      const pill = document.createElement('span');
      pill.className = `mods-cap-pill${cap === 'js' || cap === 'slots' ? ' mods-cap-pill-exec' : ''}`;
      pill.textContent = cap;
      pills.appendChild(pill);
    }
    card.appendChild(pills);
  }

  const reportedError =
    localError?.error ?? mod.clientReports.find((r) => r.status === 'faulted')?.error;
  if (reportedError) {
    const errEl = document.createElement('div');
    errEl.className = 'mods-card-error';
    errEl.textContent = `Runtime error: ${reportedError}`;
    card.appendChild(errEl);
  }

  const settingDefs = mod.manifest.settings ?? [];
  if (settingDefs.length > 0) {
    const settingsBox = document.createElement('div');
    settingsBox.className = 'mods-card-settings';
    for (const def of settingDefs) {
      settingsBox.appendChild(renderSettingControl(mod, def));
    }
    card.appendChild(settingsBox);
  }
}

function renderModCard(
  mod: ModInfoDto,
  localError?: { error: string; stack?: string | undefined },
): HTMLElement {
  const card = document.createElement('div');
  card.className = `mods-card${mod.enabled ? '' : ' mods-card-disabled'}`;

  const header = document.createElement('div');
  header.className = 'mods-card-header';

  const titleWrap = document.createElement('div');
  titleWrap.className = 'mods-card-title-wrap';

  const title = document.createElement('div');
  title.className = 'mods-card-title';
  title.textContent = mod.manifest.name || mod.id;

  const meta = document.createElement('div');
  meta.className = 'mods-card-meta';
  meta.textContent = `${mod.id} · v${mod.manifest.version || '1.0.0'} · rev ${mod.revision} · ${mod.source}`;

  titleWrap.append(title, meta);

  const headerActions = document.createElement('div');
  headerActions.className = 'mods-card-actions';

  const toggle = document.createElement('input');
  toggle.type = 'checkbox';
  toggle.className = 'mods-checkbox';
  toggle.checked = mod.enabled;
  toggle.title = mod.enabled ? 'Disable mod' : 'Enable mod';
  toggle.addEventListener('change', () => {
    void patchModState(mod.id, { enabled: toggle.checked });
  });

  const exportBtn = document.createElement('a');
  exportBtn.className = 'mods-btn mods-btn-sm';
  exportBtn.href = `/api/mods/${encodeURIComponent(mod.id)}/export`;
  exportBtn.download = `${mod.id}.tlbxmod.zip`;
  exportBtn.textContent = 'Export';

  const deleteBtn = document.createElement('button');
  deleteBtn.type = 'button';
  deleteBtn.className = 'mods-btn mods-btn-sm mods-btn-danger';
  deleteBtn.textContent = 'Delete';
  deleteBtn.addEventListener('click', () => {
    if (window.confirm(`Delete mod "${mod.manifest.name || mod.id}"?`)) {
      void deleteMod(mod.id);
    }
  });

  headerActions.append(toggle, exportBtn, deleteBtn);
  header.append(titleWrap, headerActions);
  card.appendChild(header);
  appendModMetaSections(card, mod, localError);

  return card;
}

function toDisplayString(val: unknown): string {
  if (typeof val === 'string') return val;
  if (typeof val === 'number' || typeof val === 'boolean') return String(val);
  return '';
}

function buildRangeControl(
  modId: string,
  def: ModSettingDefinition,
  currentVal: unknown,
): HTMLElement {
  const wrap = document.createElement('div');
  wrap.className = 'mods-range-wrap';
  const input = document.createElement('input');
  input.type = 'range';
  input.min = String(def.min ?? 0);
  input.max = String(def.max ?? 100);
  input.step = String(def.step ?? 1);
  input.value = String(typeof currentVal === 'number' ? currentVal : (def.min ?? 0));
  const valSpan = document.createElement('span');
  valSpan.className = 'mods-range-val';
  valSpan.textContent = input.value;
  input.addEventListener('input', () => {
    valSpan.textContent = input.value;
  });
  input.addEventListener('change', () => {
    void patchModState(modId, { settings: { [def.key]: Number(input.value) } });
  });
  wrap.append(input, valSpan);
  return wrap;
}

function buildSettingInput(
  modId: string,
  def: ModSettingDefinition,
  currentVal: unknown,
): HTMLElement {
  if (def.type === 'boolean') {
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.className = 'mods-checkbox';
    input.checked = Boolean(currentVal);
    input.addEventListener('change', () => {
      void patchModState(modId, { settings: { [def.key]: input.checked } });
    });
    return input;
  }

  if (def.type === 'range') {
    return buildRangeControl(modId, def, currentVal);
  }

  if (def.type === 'color') {
    const input = document.createElement('input');
    input.type = 'color';
    input.value =
      typeof currentVal === 'string' && currentVal.startsWith('#') ? currentVal : '#7ba2f7';
    input.addEventListener('change', () => {
      void patchModState(modId, { settings: { [def.key]: input.value } });
    });
    return input;
  }

  if (def.type === 'select' && def.options && def.options.length > 0) {
    const select = document.createElement('select');
    select.className = 'mods-select';
    const currentStr = toDisplayString(currentVal);
    for (const opt of def.options) {
      const option = document.createElement('option');
      option.value = opt;
      option.textContent = opt;
      option.selected = opt === currentStr;
      select.appendChild(option);
    }
    select.addEventListener('change', () => {
      void patchModState(modId, { settings: { [def.key]: select.value } });
    });
    return select;
  }

  const input = document.createElement('input');
  input.type = 'text';
  input.className = 'mods-text-input';
  input.value = toDisplayString(currentVal);
  input.addEventListener('change', () => {
    void patchModState(modId, { settings: { [def.key]: input.value } });
  });
  return input;
}

function renderSettingControl(mod: ModInfoDto, def: ModSettingDefinition): HTMLElement {
  const row = document.createElement('label');
  row.className = 'mods-setting-row';

  const label = document.createElement('span');
  label.className = 'mods-setting-label';
  label.textContent = def.label || def.key;
  if (def.description) {
    label.title = def.description;
  }

  const currentVal = mod.settings[def.key] ?? def.default;
  row.append(label, buildSettingInput(mod.id, def, currentVal));
  return row;
}

async function patchGlobalConfig(allowScriptMods: boolean): Promise<void> {
  try {
    await fetch('/api/mods/config', {
      method: 'PATCH',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ allowScriptMods }),
    });
    await refreshModsSettingsPanel();
  } catch (err: unknown) {
    log.error(
      () => `Failed to update mod config: ${err instanceof Error ? err.message : String(err)}`,
    );
  }
}

async function patchModState(
  modId: string,
  patch: { enabled?: boolean; order?: number; settings?: Record<string, unknown> },
): Promise<void> {
  try {
    await fetch(`/api/mods/${encodeURIComponent(modId)}/state`, {
      method: 'PATCH',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(patch),
    });
    await refreshModsSettingsPanel();
  } catch (err: unknown) {
    log.error(
      () => `Failed to update mod '${modId}': ${err instanceof Error ? err.message : String(err)}`,
    );
  }
}

async function deleteMod(modId: string): Promise<void> {
  try {
    await fetch(`/api/mods/${encodeURIComponent(modId)}`, {
      method: 'DELETE',
      credentials: 'same-origin',
    });
    await refreshModsSettingsPanel();
  } catch (err: unknown) {
    log.error(
      () => `Failed to delete mod '${modId}': ${err instanceof Error ? err.message : String(err)}`,
    );
  }
}

async function uploadModArchive(file: File): Promise<void> {
  const form = new FormData();
  form.append('file', file);
  form.append('enable', 'true');

  try {
    const res = await fetch('/api/mods/import', {
      method: 'POST',
      credentials: 'same-origin',
      body: form,
    });
    if (!res.ok) {
      const text = await res.text();
      window.alert(`Failed to import mod archive: ${text || res.statusText}`);
      return;
    }
    await refreshModsSettingsPanel();
  } catch (err: unknown) {
    window.alert(
      `Failed to import mod archive: ${err instanceof Error ? err.message : String(err)}`,
    );
  }
}
