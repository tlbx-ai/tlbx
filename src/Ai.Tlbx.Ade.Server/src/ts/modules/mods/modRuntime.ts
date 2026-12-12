import { $activeSessionId, $currentSettings, $sessions } from '../../stores';
import { createLogger } from '../logging';
import { applyXtermThemeToTerminals, setModTerminalThemeOverrides } from '../theming/themes';
import { emitModEvent, subscribeModEvent, subscribeModThemeChange } from './modEvents';
import type {
  ModCommandRegistration,
  ModContext,
  ModDeviceMode,
  ModEventName,
  ModRuntimeItem,
  ModRuntimeSnapshot,
  ModScriptModule,
} from './types';

const log = createLogger('mods');

const DEVICE_MODE_KEY = 'tlbx-mods-device';
const BOOT_WATCHDOG_KEY = 'tlbx-mods-booting';
const MOD_SETTING_VARS_STYLE_ID = 'tlbx-mod-setting-vars';
const SAFE_MODE_BANNER_ID = 'tlbx-mods-safemode-banner';

interface MountedModState {
  item: ModRuntimeItem;
  abortController: AbortController;
  cleanups: Array<() => void>;
  settingsListeners: Set<(settings: Readonly<Record<string, unknown>>) => void>;
  slotContainers: Map<string, HTMLElement | ShadowRoot>;
  status: 'loaded' | 'faulted';
  error?: string | undefined;
  stack?: string | undefined;
}

const mountedMods = new Map<string, MountedModState>();
const registeredCommands = new Map<string, ModCommandRegistration>();
const runtimeChangeListeners = new Set<() => void>();

let latestSnapshot: ModRuntimeSnapshot | null = null;
let safeModeActive = false;
let safeModeReason: string | null = null;
let initialized = false;
let applyingPromise: Promise<void> = Promise.resolve();

function getClientId(): string {
  try {
    const existing = window.sessionStorage.getItem('mt-tab-id');
    if (existing) return existing;
  } catch {
    // Ignore storage errors
  }
  return 'browser';
}

export function getModDeviceMode(): ModDeviceMode {
  try {
    const val = window.localStorage.getItem(DEVICE_MODE_KEY);
    if (val === 'off' || val === 'styles-only' || val === 'default') {
      return val;
    }
  } catch {
    // Ignore
  }
  return 'default';
}

export function setModDeviceMode(mode: ModDeviceMode): void {
  try {
    window.localStorage.setItem(DEVICE_MODE_KEY, mode);
  } catch {
    // Ignore
  }

  // Mirror to a non-auth preference cookie so server-side <link> injection matches on first paint.
  try {
    if (mode === 'default') {
      document.cookie = `${DEVICE_MODE_KEY}=; path=/; max-age=0; SameSite=Lax`;
    } else {
      document.cookie = `${DEVICE_MODE_KEY}=${mode}; path=/; max-age=31536000; SameSite=Lax`;
    }
  } catch {
    // Ignore
  }

  if (latestSnapshot) {
    queueApplySnapshot(latestSnapshot);
  }
  notifyRuntimeChange();
}

export function isModSafeMode(): boolean {
  return safeModeActive;
}

export function getModSafeModeReason(): string | null {
  return safeModeReason;
}

export function getLatestModSnapshot(): ModRuntimeSnapshot | null {
  return latestSnapshot;
}

export function getMountedModErrors(): Map<string, { error: string; stack?: string | undefined }> {
  const result = new Map<string, { error: string; stack?: string | undefined }>();
  for (const [id, state] of mountedMods) {
    if (state.status === 'faulted' && state.error) {
      result.set(id, { error: state.error, stack: state.stack });
    }
  }
  return result;
}

export function getRegisteredModCommands(): ModCommandRegistration[] {
  return Array.from(registeredCommands.values());
}

export function onModRuntimeChange(cb: () => void): () => void {
  runtimeChangeListeners.add(cb);
  return () => {
    runtimeChangeListeners.delete(cb);
  };
}

function notifyRuntimeChange(): void {
  for (const cb of runtimeChangeListeners) {
    try {
      cb();
    } catch {
      // Ignore
    }
  }
}

function detectSafeMode(): void {
  const params = new URLSearchParams(window.location.search);
  const safeParam = params.get('safeMode');
  const modsParam = params.get('mods');
  if (safeParam === '1' || safeParam === 'true' || modsParam === 'off') {
    safeModeActive = true;
    safeModeReason = 'Safe Mode requested via URL parameter.';
    return;
  }

  try {
    const previousBoot = window.sessionStorage.getItem(BOOT_WATCHDOG_KEY);
    if (previousBoot) {
      safeModeActive = true;
      safeModeReason = 'Mods were paused after an incomplete previous boot.';
      window.sessionStorage.removeItem(BOOT_WATCHDOG_KEY);
    }
  } catch {
    // Ignore
  }
}

export function initModRuntime(): void {
  if (initialized) return;
  initialized = true;

  detectSafeMode();
  ensureBackdropAndOverlaySlots();
  wireStoreEvents();
  exposeDebugHandle();

  if (safeModeActive) {
    removeAllModStylesheets();
    renderSafeModeBanner();
    return;
  }

  // Fetch initial runtime snapshot (will also be kept fresh via /ws/settings)
  void fetch('/api/mods/runtime', { credentials: 'same-origin' })
    .then((res) => (res.ok ? (res.json() as Promise<ModRuntimeSnapshot>) : null))
    .then((snapshot) => {
      if (snapshot) {
        applyModRuntimeSnapshot(snapshot);
      }
    })
    .catch((err: unknown) => {
      const msg = err instanceof Error ? err.message : String(err);
      log.warn(() => `Could not fetch initial mod runtime snapshot: ${msg}`);
    });
}

export function applyModRuntimeSnapshot(snapshot: ModRuntimeSnapshot): void {
  latestSnapshot = snapshot;
  if (safeModeActive) {
    notifyRuntimeChange();
    return;
  }
  queueApplySnapshot(snapshot);
}

function queueApplySnapshot(snapshot: ModRuntimeSnapshot): void {
  applyingPromise = applyingPromise
    .then(() => applySnapshotInternal(snapshot))
    .catch((err: unknown) => {
      const msg = err instanceof Error ? err.message : String(err);
      log.error(() => `Failed to apply mod runtime snapshot: ${msg}`);
    });
}

async function applySnapshotInternal(snapshot: ModRuntimeSnapshot): Promise<void> {
  const deviceMode = getModDeviceMode();

  try {
    window.sessionStorage.setItem(BOOT_WATCHDOG_KEY, String(snapshot.revision));
  } catch {
    // Ignore
  }

  try {
    if (deviceMode === 'off') {
      teardownAllMods();
      removeAllModStylesheets();
      applySettingVariables([]);
      setModTerminalThemeOverrides(null);
      applyXtermThemeToTerminals();
      await reportClientStatuses([]);
      notifyRuntimeChange();
      return;
    }

    const active = snapshot.activeMods;
    const allowScripts = snapshot.allowScriptMods && deviceMode !== 'styles-only';

    reconcileStylesheets(active);
    applySettingVariables(active);
    applyMergedTerminalTheme(active);

    const activeById = new Map(active.map((m) => [m.id, m]));

    // Teardown removed or disabled mods
    for (const id of Array.from(mountedMods.keys())) {
      if (!activeById.has(id)) {
        teardownMod(id);
      }
    }

    // Mount or update each active mod
    for (const item of active) {
      await reconcileActiveMod(item, allowScripts);
    }

    await reportClientStatuses(active);
    notifyRuntimeChange();
  } finally {
    try {
      window.sessionStorage.removeItem(BOOT_WATCHDOG_KEY);
    } catch {
      // Ignore
    }
  }
}

async function reconcileActiveMod(item: ModRuntimeItem, allowScripts: boolean): Promise<void> {
  const existing = mountedMods.get(item.id);
  const effectiveScripts = allowScripts ? item.scripts : [];
  const effectiveSlots = allowScripts ? item.slots : [];

  if (existing && existing.item.revision === item.revision) {
    const hadScripts = existing.item.scripts.length > 0 || existing.item.slots.length > 0;
    const wantsScripts = effectiveScripts.length > 0 || effectiveSlots.length > 0;
    if (hadScripts === wantsScripts) {
      existing.item = item;
      for (const listener of existing.settingsListeners) {
        try {
          listener(Object.freeze({ ...item.settings }));
        } catch {
          // Isolated
        }
      }
      return;
    }
  }

  if (existing) {
    teardownMod(item.id);
  }

  await mountMod(item, allowScripts);
}

const SAFE_MOD_ID_RE = /^[a-z0-9][a-z0-9-]{0,63}$/;
const SAFE_SEGMENT_RE = /^[a-zA-Z0-9._-]+$/;

function buildAssetUrl(modId: string, revision: number, relativePath: string): string {
  if (!SAFE_MOD_ID_RE.test(modId)) {
    throw new Error(`Invalid mod id: ${modId}`);
  }
  const safeRev = Math.max(0, Math.trunc(revision));
  const segments = relativePath
    .replace(/^\/+/, '')
    .split('/')
    .filter((segment) => segment.length > 0);
  if (
    segments.length === 0 ||
    segments.some((s) => s === '.' || s === '..' || !SAFE_SEGMENT_RE.test(s))
  ) {
    throw new Error(`Invalid mod asset path: ${relativePath}`);
  }
  const path = `/api/mods/assets/${modId}/${safeRev}/${segments.join('/')}`;
  const resolved = new URL(path, window.location.origin);
  if (
    resolved.origin !== window.location.origin ||
    !resolved.pathname.startsWith('/api/mods/assets/')
  ) {
    throw new Error('Mod asset URL escaped local origin.');
  }
  return resolved.pathname;
}

function reconcileStylesheets(activeMods: ModRuntimeItem[]): void {
  const desired = new Map<string, { modId: string; rev: number; href: string }>();
  for (const mod of activeMods) {
    for (const style of mod.styles) {
      const href = buildAssetUrl(mod.id, mod.revision, style);
      desired.set(href, { modId: mod.id, rev: mod.revision, href });
    }
  }

  const existingLinks = Array.from(
    document.head.querySelectorAll<HTMLLinkElement>('link[data-tlbx-mod-style]'),
  );
  const existingByHref = new Map<string, HTMLLinkElement>();

  for (const link of existingLinks) {
    const href = link.getAttribute('href') ?? '';
    if (!desired.has(href)) {
      link.remove();
    } else {
      existingByHref.set(href, link);
    }
  }

  for (const [href, info] of desired) {
    if (!existingByHref.has(href)) {
      const link = document.createElement('link');
      link.rel = 'stylesheet';
      link.dataset.tlbxModStyle = info.modId;
      link.dataset.tlbxModRev = String(info.rev);
      link.href = href;
      document.head.appendChild(link);
    }
  }
}

function removeAllModStylesheets(): void {
  document.head.querySelectorAll('link[data-tlbx-mod-style]').forEach((el) => {
    el.remove();
  });
}

function formatCssSettingValue(value: unknown): string | null {
  if (typeof value === 'boolean') return value ? '1' : '0';
  if (typeof value === 'number' || typeof value === 'string') {
    return String(value).replace(/[;{}]/g, '');
  }
  return null;
}

function applySettingVariables(activeMods: ModRuntimeItem[]): void {
  let styleEl = document.getElementById(MOD_SETTING_VARS_STYLE_ID) as HTMLStyleElement | null;
  const declarations: string[] = [];

  for (const mod of activeMods) {
    for (const [key, value] of Object.entries(mod.settings)) {
      const cssVal = formatCssSettingValue(value);
      if (cssVal === null) continue;
      const safeKey = key.replace(/[^a-zA-Z0-9_-]/g, '-');
      declarations.push(`  --mod-${mod.id}-${safeKey}: ${cssVal};`);
    }
  }

  if (declarations.length === 0) {
    styleEl?.remove();
    return;
  }

  if (!styleEl) {
    styleEl = document.createElement('style');
    styleEl.id = MOD_SETTING_VARS_STYLE_ID;
    document.head.appendChild(styleEl);
  }
  styleEl.textContent = `:root {\n${declarations.join('\n')}\n}`;
}

function applyMergedTerminalTheme(activeMods: ModRuntimeItem[]): void {
  const merged: Record<string, string> = {};
  let hasAny = false;
  for (const mod of activeMods) {
    if (mod.terminalTheme) {
      for (const [key, value] of Object.entries(mod.terminalTheme)) {
        if (typeof value === 'string' && value.trim().length > 0) {
          merged[key] = value.trim();
          hasAny = true;
        }
      }
    }
  }

  setModTerminalThemeOverrides(hasAny ? merged : null);
  applyXtermThemeToTerminals();
}

async function mountModSlots(state: MountedModState): Promise<void> {
  const { item, abortController } = state;
  for (const slotDef of item.slots) {
    const slotHost = document.querySelector<HTMLElement>(`[data-tlbx-slot="${slotDef.slot}"]`);
    if (!slotHost) continue;

    const htmlUrl = buildAssetUrl(item.id, item.revision, slotDef.html);
    const res = await fetch(htmlUrl, {
      credentials: 'same-origin',
      signal: abortController.signal,
    });
    if (!res.ok) {
      throw new Error(`Failed to load slot HTML '${slotDef.html}' (HTTP ${res.status})`);
    }

    const htmlText = await res.text();
    if (abortController.signal.aborted) return;

    const container = document.createElement('div');
    container.className = 'tlbx-mod-slot-host';
    container.dataset.tlbxMod = item.id;
    container.dataset.tlbxSlot = slotDef.slot;

    if (slotDef.shadow) {
      const shadow = container.attachShadow({ mode: 'open' });
      shadow.innerHTML = htmlText;
      state.slotContainers.set(slotDef.slot, shadow);
    } else {
      container.innerHTML = htmlText;
      state.slotContainers.set(slotDef.slot, container);
    }

    slotHost.appendChild(container);
  }
}

function isAborted(signal: AbortSignal): boolean {
  return signal.aborted;
}

async function mountModScripts(state: MountedModState): Promise<void> {
  const { item, abortController } = state;
  if (item.scripts.length === 0) return;

  const ctx = createModContext(state);
  for (const scriptPath of item.scripts) {
    if (isAborted(abortController.signal)) return;
    const scriptUrl = buildAssetUrl(item.id, item.revision, scriptPath);
    const mod = (await import(scriptUrl)) as ModScriptModule;
    if (isAborted(abortController.signal)) return;

    const entryFn =
      typeof mod.mount === 'function'
        ? mod.mount
        : typeof mod.default === 'function'
          ? mod.default
          : null;
    if (entryFn) {
      const maybeCleanup = await entryFn(ctx);
      if (typeof maybeCleanup === 'function') {
        state.cleanups.push(maybeCleanup);
      }
    }
  }
}

async function mountMod(item: ModRuntimeItem, allowScripts: boolean): Promise<void> {
  const abortController = new AbortController();
  const state: MountedModState = {
    item,
    abortController,
    cleanups: [],
    settingsListeners: new Set(),
    slotContainers: new Map(),
    status: 'loaded',
  };
  mountedMods.set(item.id, state);

  if (!allowScripts) {
    return;
  }

  try {
    await mountModSlots(state);
    await mountModScripts(state);
  } catch (err: unknown) {
    if (abortController.signal.aborted) return;
    const errorMsg = err instanceof Error ? err.message : String(err);
    const stack = err instanceof Error ? err.stack : undefined;
    state.status = 'faulted';
    state.error = errorMsg;
    state.stack = stack;
    log.error(() => `Mod '${item.id}' failed to mount: ${errorMsg}`);
    cleanupModResources(state);
  }
}

function createModContext(state: MountedModState): ModContext {
  const { item, abortController, cleanups, settingsListeners, slotContainers } = state;

  const listen = (
    target: EventTarget,
    type: string,
    listener: EventListenerOrEventListenerObject,
    options?: boolean | AddEventListenerOptions,
  ): void => {
    const merged: AddEventListenerOptions =
      typeof options === 'boolean'
        ? { capture: options, signal: abortController.signal }
        : { ...options, signal: abortController.signal };
    target.addEventListener(type, listener, merged);
  };

  return {
    id: item.id,
    version: item.version,
    revision: item.revision,
    signal: abortController.signal,
    get settings() {
      return Object.freeze({ ...state.item.settings });
    },
    assetUrl: (relativePath: string) => buildAssetUrl(item.id, item.revision, relativePath),
    onCleanup: (fn: () => void) => {
      cleanups.push(fn);
    },
    listen,
    interval: (fn: () => void, ms: number) => {
      const id = window.setInterval(() => {
        if (!abortController.signal.aborted) fn();
      }, ms);
      cleanups.push(() => {
        window.clearInterval(id);
      });
      return id;
    },
    raf: (fn: FrameRequestCallback) => {
      const id = window.requestAnimationFrame((ts) => {
        if (!abortController.signal.aborted) fn(ts);
      });
      cleanups.push(() => {
        window.cancelAnimationFrame(id);
      });
      return id;
    },
    slot: (name: string) => slotContainers.get(name) ?? null,
    onSettingsChange: (cb) => {
      settingsListeners.add(cb);
      const off = () => settingsListeners.delete(cb);
      cleanups.push(off);
      return off;
    },
    storage: {
      get: (key: string): unknown => {
        try {
          const raw = window.localStorage.getItem(`tlbx-mod:${item.id}:${key}`);
          return raw === null ? null : (JSON.parse(raw) as unknown);
        } catch {
          return null;
        }
      },
      set: (key: string, value: unknown) => {
        try {
          window.localStorage.setItem(`tlbx-mod:${item.id}:${key}`, JSON.stringify(value));
        } catch {
          // Ignore storage quota errors
        }
      },
      remove: (key: string) => {
        try {
          window.localStorage.removeItem(`tlbx-mod:${item.id}:${key}`);
        } catch {
          // Ignore
        }
      },
    },
    ui: {
      getTheme: () => $currentSettings.get()?.theme ?? 'dark',
      onThemeChange: (cb) => {
        const off = subscribeModThemeChange(cb);
        cleanups.push(off);
        return off;
      },
      get isMobile() {
        return window.matchMedia('(max-width: 768px)').matches;
      },
      get prefersReducedMotion() {
        return window.matchMedia('(prefers-reduced-motion: reduce)').matches;
      },
      toast: (message: string, kind: 'info' | 'success' | 'warning' | 'error' = 'info') => {
        showModToast(message, kind);
      },
      registerCommand: (command: ModCommandRegistration) => {
        const key = `${item.id}:${command.id}`;
        registeredCommands.set(key, command);
        const off = () => registeredCommands.delete(key);
        cleanups.push(off);
        return off;
      },
    },
    events: {
      on: (name: ModEventName, cb: (payload: unknown) => void) => {
        const off = subscribeModEvent(name, cb);
        cleanups.push(off);
        return off;
      },
    },
  };
}

function cleanupModResources(state: MountedModState): void {
  state.abortController.abort();
  while (state.cleanups.length > 0) {
    const fn = state.cleanups.pop();
    try {
      fn?.();
    } catch {
      // Isolated
    }
  }
  state.settingsListeners.clear();
  state.slotContainers.clear();
  document.querySelectorAll(`[data-tlbx-mod="${CSS.escape(state.item.id)}"]`).forEach((el) => {
    el.remove();
  });
}

function teardownMod(modId: string): void {
  const state = mountedMods.get(modId);
  if (!state) return;
  cleanupModResources(state);
  mountedMods.delete(modId);
}

function teardownAllMods(): void {
  for (const id of Array.from(mountedMods.keys())) {
    teardownMod(id);
  }
}

async function reportClientStatuses(activeMods: ModRuntimeItem[]): Promise<void> {
  const entries = activeMods.map((mod) => {
    const state = mountedMods.get(mod.id);
    return {
      modId: mod.id,
      revision: mod.revision,
      status: state?.status ?? 'loaded',
      error: state?.error ?? null,
      stack: state?.stack ?? null,
    };
  });

  try {
    await fetch('/api/mods/status', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        clientId: getClientId(),
        entries,
      }),
    });
  } catch {
    // Non-critical telemetry
  }
}

function ensureBackdropAndOverlaySlots(): void {
  if (!document.querySelector('[data-tlbx-slot="backdrop"]')) {
    const backdrop = document.createElement('div');
    backdrop.className = 'tlbx-mod-layer tlbx-mod-layer-backdrop';
    backdrop.dataset.tlbxSlot = 'backdrop';
    backdrop.setAttribute('aria-hidden', 'true');
    document.body.prepend(backdrop);
  }

  if (!document.querySelector('[data-tlbx-slot="overlay"]')) {
    const overlay = document.createElement('div');
    overlay.className = 'tlbx-mod-layer tlbx-mod-layer-overlay';
    overlay.dataset.tlbxSlot = 'overlay';
    document.body.appendChild(overlay);
  }
}

function renderSafeModeBanner(): void {
  if (document.getElementById(SAFE_MODE_BANNER_ID)) return;
  const banner = document.createElement('div');
  banner.id = SAFE_MODE_BANNER_ID;
  banner.className = 'tlbx-mods-safemode-banner';
  banner.innerHTML = `
    <span class="tlbx-mods-safemode-text"></span>
    <div class="tlbx-mods-safemode-actions">
      <button type="button" class="tlbx-mods-safemode-btn" data-action="exit">Exit Safe Mode</button>
    </div>
  `;
  const textEl = banner.querySelector('.tlbx-mods-safemode-text');
  if (textEl) {
    textEl.textContent = `UI Mods Safe Mode: ${safeModeReason ?? 'All custom mods are paused.'}`;
  }
  banner.querySelector('[data-action="exit"]')?.addEventListener('click', () => {
    const url = new URL(window.location.href);
    url.searchParams.delete('safeMode');
    url.searchParams.delete('mods');
    window.location.href = url.toString();
  });
  document.body.prepend(banner);
}

function showModToast(message: string, kind: 'info' | 'success' | 'warning' | 'error'): void {
  const toast = document.createElement('div');
  toast.className = `tlbx-mod-toast tlbx-mod-toast-${kind}`;
  toast.textContent = message;
  document.body.appendChild(toast);
  window.setTimeout(() => {
    toast.classList.add('tlbx-mod-toast-hide');
    window.setTimeout(() => {
      toast.remove();
    }, 250);
  }, 3200);
}

function wireStoreEvents(): void {
  $activeSessionId.listen((sessionId) => {
    const sessionsMap = $sessions.get();
    const active = sessionId ? (sessionsMap[sessionId] ?? null) : null;
    emitModEvent('session:active', {
      sessionId,
      session: active
        ? {
            id: active.id,
            name: active.name,
            topic: active.topic ?? null,
            isRunning: active.isRunning,
          }
        : null,
    });
  });

  $sessions.listen((sessionsMap) => {
    emitModEvent(
      'sessions:list',
      Object.values(sessionsMap).map((s) => ({
        id: s.id,
        name: s.name,
        topic: s.topic ?? null,
        isRunning: s.isRunning,
      })),
    );
  });
}

function exposeDebugHandle(): void {
  (window as unknown as Record<string, unknown>).tlbxMods = {
    isSafeMode: () => safeModeActive,
    getDeviceMode: getModDeviceMode,
    setDeviceMode: setModDeviceMode,
    list: () =>
      Array.from(mountedMods.values()).map((m) => ({
        id: m.item.id,
        rev: m.item.revision,
        status: m.status,
        error: m.error ?? null,
      })),
    commands: getRegisteredModCommands,
    reload: () => {
      if (latestSnapshot) {
        queueApplySnapshot(latestSnapshot);
      }
    },
  };
}
