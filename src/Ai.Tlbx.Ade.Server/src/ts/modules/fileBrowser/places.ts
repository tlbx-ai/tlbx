import { getSession } from '../../stores';
import { startSessionHere } from '../fileAddress';
import {
  bindPickerActions,
  collectPickerPlaces,
  detectPickerPathStyle,
  renderPickerPlaces,
} from '../filePicker';
import { normalizeLauncherPathKey } from '../filePaths';
import type { FileNavigation } from '../fileViewer/navigationApi';
import { fetchHomePath, fetchTargetRoots } from '../sessionLauncher/launcherApi';
import {
  getCachedHomeDefaults,
  getCachedTargetRoots,
  setCachedHomeDefaults,
  setCachedTargetRoots,
} from '../sessionLauncher/launcherCache';

const local = { id: 'local', kind: 'local' } as const;
let pending: Promise<unknown> | undefined;

// Share the launcher's local cache. Never wait for drive discovery to open a file.
function loadPlaces(): Promise<unknown> {
  pending ??= Promise.allSettled([
    getCachedHomeDefaults(local.id) ??
      fetchHomePath(local).then((home) => {
        setCachedHomeDefaults(local.id, home);
      }),
    getCachedTargetRoots(local.id) ??
      fetchTargetRoots(local).then((roots) => {
        setCachedTargetRoots(local.id, roots);
      }),
  ]).finally(() => {
    pending = undefined;
  });
  return pending;
}

function mergeUniqueRoots(
  primary: Array<{ name: string; fullPath: string; kind?: string }>,
  extra: Array<{ name: string; fullPath: string; kind?: string }>,
): Array<{ name: string; fullPath: string; kind?: string }> {
  const seen = new Set<string>();
  const merged: Array<{ name: string; fullPath: string; kind?: string }> = [];
  for (const root of [...primary, ...extra]) {
    const key = normalizeLauncherPathKey(root.fullPath);
    if (!key || seen.has(key)) continue;
    seen.add(key);
    merged.push(root);
  }
  return merged;
}

function resolvePathStyle(paths: Array<string | null | undefined>) {
  for (const path of paths) {
    const style = detectPickerPathStyle(path);
    if (style) return style;
  }
  return null;
}

function resolveSessionPlacesContext(sessionId: string, metadata: FileNavigation | null) {
  const session = getSession(sessionId);
  const peerNodeId = session?.originPeerNodeId?.trim() || null;
  const isLocal = !peerNodeId;
  const homePath = isLocal ? (getCachedHomeDefaults(local.id)?.homePath ?? '') : '';
  const pathStyle = resolvePathStyle([metadata?.path, session?.currentDirectory, homePath]);
  const metadataRoots = (metadata?.roots ?? []).map((root) => ({
    name: root.name,
    fullPath: root.path,
    kind: root.kind,
  }));
  const baseRoots = isLocal ? (getCachedTargetRoots(local.id) ?? []) : [];
  return {
    recent: collectPickerPlaces(undefined, undefined, { peerNodeId, pathStyle }).recent,
    homePath,
    roots: mergeUniqueRoots(baseRoots, metadataRoots),
    currentPath: metadata?.path ?? '',
    isLocal,
  };
}

export class BrowserPlaces {
  private metadata: FileNavigation | null = null;
  constructor(
    private readonly sessionId: string,
    private readonly sidebar: HTMLElement,
    private readonly popup: HTMLElement,
    private readonly menu: HTMLDetailsElement,
    navigate: (path: string) => void,
  ) {
    bindPickerActions(sidebar, navigate, startSessionHere);
    bindPickerActions(
      popup,
      (path) => {
        menu.open = false;
        navigate(path);
      },
      (path) => {
        menu.open = false;
        startSessionHere(path);
      },
    );
  }
  public activate(): void {
    const peerNodeId = getSession(this.sessionId)?.originPeerNodeId?.trim() || null;
    if (peerNodeId) {
      if (this.sidebar.isConnected) this.render(this.metadata);
      return;
    }
    void loadPlaces().then(() => {
      if (this.sidebar.isConnected) this.render(this.metadata);
    });
  }
  public render(metadata: FileNavigation | null): void {
    this.metadata = metadata;
    const common = resolveSessionPlacesContext(this.sessionId, metadata);
    renderPickerPlaces(this.sidebar, common);
    if (this.menu.open) {
      renderPickerPlaces(this.popup, common);
    }
  }
}
