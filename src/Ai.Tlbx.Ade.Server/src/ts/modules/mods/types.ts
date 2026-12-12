export type ModDeviceMode = 'default' | 'styles-only' | 'off';

export interface ModSlotDefinition {
  slot: string;
  html: string;
  shadow?: boolean;
  htmlContent?: string | null;
}

export interface ModSettingDefinition {
  key: string;
  label: string;
  description?: string | null;
  type: 'boolean' | 'range' | 'color' | 'select' | 'string';
  default?: unknown;
  min?: number | null;
  max?: number | null;
  step?: number | null;
  options?: string[] | null;
}

export interface ModManifest {
  schemaVersion: number;
  id: string;
  name: string;
  version: string;
  description?: string | null;
  author?: string | null;
  tags?: string[] | null;
  order: number;
  minTlbxVersion?: string | null;
  capabilities?: string[] | null;
  styles?: string[] | null;
  scripts?: string[] | null;
  terminalTheme?: Record<string, string> | null;
  slots?: ModSlotDefinition[] | null;
  settings?: ModSettingDefinition[] | null;
}

export interface ModClientReport {
  clientId: string;
  modId: string;
  revision: number;
  status: 'loaded' | 'faulted' | 'disabled';
  error?: string | null;
  stack?: string | null;
  reportedAt: string;
}

export interface ModInfoDto {
  id: string;
  enabled: boolean;
  order: number;
  revision: number;
  installedAt: string;
  updatedAt: string;
  source: string;
  manifest: ModManifest;
  files: string[];
  settings: Record<string, unknown>;
  clientReports: ModClientReport[];
}

export interface ModListResponse {
  revision: number;
  allowScriptMods: boolean;
  mods: ModInfoDto[];
}

export interface ModRuntimeItem {
  id: string;
  name: string;
  version: string;
  revision: number;
  order: number;
  capabilities: string[];
  styles: string[];
  scripts: string[];
  slots: ModSlotDefinition[];
  terminalTheme?: Record<string, string> | null;
  settings: Record<string, unknown>;
  settingDefinitions: ModSettingDefinition[];
}

export interface ModRuntimeSnapshot {
  revision: number;
  allowScriptMods: boolean;
  activeMods: ModRuntimeItem[];
}

export type ModEventName =
  'session:active' | 'sessions:list' | 'terminal:bell' | 'agent:state' | 'layout:change';

export interface ModCommandRegistration {
  id: string;
  title: string;
  shortcut?: string;
  run: () => void | Promise<void>;
}

export interface ModContext {
  readonly id: string;
  readonly version: string;
  readonly revision: number;
  readonly signal: AbortSignal;
  readonly settings: Readonly<Record<string, unknown>>;
  assetUrl(relativePath: string): string;
  onCleanup(fn: () => void): void;
  listen<K extends keyof WindowEventMap>(
    target: Window,
    type: K,
    listener: (ev: WindowEventMap[K]) => void,
    options?: boolean | AddEventListenerOptions,
  ): void;
  listen<K extends keyof DocumentEventMap>(
    target: Document,
    type: K,
    listener: (ev: DocumentEventMap[K]) => void,
    options?: boolean | AddEventListenerOptions,
  ): void;
  listen(
    target: EventTarget,
    type: string,
    listener: EventListenerOrEventListenerObject,
    options?: boolean | AddEventListenerOptions,
  ): void;
  interval(fn: () => void, ms: number): number;
  raf(fn: FrameRequestCallback): number;
  slot(name: string): HTMLElement | ShadowRoot | null;
  onSettingsChange(cb: (settings: Readonly<Record<string, unknown>>) => void): () => void;
  storage: {
    get(key: string): unknown;
    set(key: string, value: unknown): void;
    remove(key: string): void;
  };
  ui: {
    getTheme(): string;
    onThemeChange(cb: (theme: string) => void): () => void;
    readonly isMobile: boolean;
    readonly prefersReducedMotion: boolean;
    toast(message: string, kind?: 'info' | 'success' | 'warning' | 'error'): void;
    registerCommand(command: ModCommandRegistration): () => void;
  };
  events: {
    on(name: ModEventName, cb: (payload: unknown) => void): () => void;
  };
}

export type ModMountFn = (
  ctx: ModContext,
) => (() => void) | undefined | Promise<(() => void) | undefined>;

export interface ModScriptModule {
  mount?: ModMountFn;
  default?: ModMountFn;
}
