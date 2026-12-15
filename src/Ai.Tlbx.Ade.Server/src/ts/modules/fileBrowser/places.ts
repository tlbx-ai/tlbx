import { startSessionHere } from '../fileAddress';
import { bindPickerActions, collectPickerPlaces, renderPickerPlaces } from '../filePicker';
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

export class BrowserPlaces {
  private metadata: FileNavigation | null = null;
  constructor(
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
    void loadPlaces().then(() => {
      if (this.sidebar.isConnected) this.render(this.metadata);
    });
  }
  public render(metadata: FileNavigation | null): void {
    this.metadata = metadata;
    const common = {
      recent: collectPickerPlaces().recent,
      homePath: getCachedHomeDefaults(local.id)?.homePath ?? '',
      roots: getCachedTargetRoots(local.id) ?? [],
      currentPath: metadata?.path ?? '',
      isLocal: true,
    };
    renderPickerPlaces(this.sidebar, common);
    if (this.menu.open) {
      const extra = (metadata?.roots ?? []).map((root) => ({
        name: root.name,
        fullPath: root.path,
        kind: root.kind,
      }));
      renderPickerPlaces(this.popup, { ...common, roots: [...common.roots, ...extra] });
    }
  }
}
