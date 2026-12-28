import { galleryButton } from '../fileViewer/imageGallery';
import { pickerHtml, pickerPart } from '../filePicker';
import { BrowserPlaces } from './places';
import { bindAddressBar, sessionHereButton } from '../fileAddress';
import { normalizeLauncherPathKey } from '../filePaths';
import { t } from '../i18n';
import { readFileNavigation, type FileNavigation } from '../fileViewer/navigationApi';
import { FileNavigationHistory } from '../fileViewer/navigationHistory';
import { fetchTree, type FileTreeEntry, type FileTreeResponse } from './treeApi';
import { beginFileOpen, isFileOpenCurrent, type FileOpenRequest } from '../fileViewer/loadState';
import { createFileVisibilityControls, getFileVisibility } from '../fileViewer/visibility';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { fileBrowserIcon } from './icons';
import { uploadFilesToDirectory } from './uploadApi';

interface BrowserNavigationActions {
  returnToFiles: () => void;
  previewDirectory?: () => string | null;
  confirm: () => Promise<boolean>;
  apply: (path: string, data: FileTreeResponse) => void;
  file: (entry: FileTreeEntry) => Promise<boolean>;
  restoredExpansion?: () => boolean;
  refilter: (path: string, data: FileTreeResponse, signal: AbortSignal) => Promise<void>;
}

function navigationShortcut(event: KeyboardEvent): string | null {
  const key = event.key.toLowerCase();
  if (event.altKey && !event.ctrlKey && !event.metaKey)
    return { arrowleft: 'back', arrowright: 'forward', arrowup: 'up' }[key] ?? null;
  if (event.metaKey && !event.ctrlKey && !event.altKey)
    return { '[': 'back', ']': 'forward', arrowup: 'up' }[key] ?? null;
  return null;
}

function isAddressShortcut(event: KeyboardEvent): boolean {
  const key = event.key.toLowerCase();
  return (
    ((event.ctrlKey || event.metaKey) && key === 'l') ||
    (event.altKey && key === 'd') ||
    (event.metaKey && event.shiftKey && key === 'g')
  );
}

/** Per-session address/history UI. The server defines hierarchy and authorized roots. */
export class BrowserNavigation {
  public readonly root = document.createElement('div');
  private readonly navigation = document.createElement('nav');
  private readonly address: ReturnType<typeof bindAddressBar>;
  private readonly places: BrowserPlaces;
  private readonly gallery = galleryButton(() => {
    const path = this.actions.previewDirectory?.() ?? this.currentPath;
    if (path)
      void import('../fileViewer').then((viewer) => viewer.openGallery(path, this.sessionId));
  });
  private readonly sessionHere = sessionHereButton(
    () => this.actions.previewDirectory?.() ?? this.currentPath,
  );
  private readonly locationsMenu = document.createElement('details');
  private readonly locationsList = document.createElement('div');
  private readonly uploadInput = document.createElement('input');
  private readonly uploadButton = document.createElement('button');
  private readonly error = document.createElement('div');
  private readonly errorText = document.createElement('span');
  private readonly eventsController = new AbortController();
  private releaseBackLayer: (() => void) | null = null;
  private readonly history = new FileNavigationHistory();
  private readonly buttons = new Map<string, HTMLButtonElement>();
  private metadata: FileNavigation | null = null;
  private controller: AbortController | null = null;
  private locationController: AbortController | null = null;
  private generation = 0;
  private cwd: string | null = null;
  private uploading = false;
  private openRequest: FileOpenRequest | null = null;
  private readonly visibility = createFileVisibilityControls(() => {
    void this.refresh();
  });
  private active = false;
  private events: EventSource | null = null;
  private refreshTask: Promise<void> | null = null;
  private refreshAgain = false;
  private refreshTimer: ReturnType<typeof setTimeout> | null = null;
  private refreshController: AbortController | null = null;
  public get hasLocation(): boolean {
    return this.metadata !== null;
  }
  public get busy(): boolean {
    return this.navigation.getAttribute('aria-busy') === 'true';
  }
  public get currentPath(): string | null {
    return this.metadata?.path ?? null;
  }

  public constructor(
    private readonly sessionId: string,
    private readonly actions: BrowserNavigationActions,
  ) {
    this.root.className = 'file-picker-host';
    this.root.innerHTML = pickerHtml('files');
    const toolbar = pickerPart(this.root, '.sl-toolbar');
    this.navigation.className = 'file-browser-navigation';
    this.navigation.setAttribute('aria-label', t('fileViewer.navigation'));
    toolbar.replaceWith(this.navigation);
    this.navigation.append(toolbar);
    const actionsRow = pickerPart(this.root, '.sl-toolbar-actions');
    actionsRow.classList.add('file-browser-navigation-actions');
    const location = pickerPart(this.root, '.sl-address-bar');
    const navigate = (path: string): void => {
      void this.navigate(path);
    };
    this.address = bindAddressBar(location, navigate);
    this.places = new BrowserPlaces(
      this.sessionId,
      pickerPart(this.root, '.sl-places'),
      this.locationsList,
      this.locationsMenu,
      navigate,
    );
    for (const action of ['back', 'forward', 'up', 'cwd', 'refresh'] as const) {
      const button = pickerPart(toolbar, '[data-action="' + action + '"]') as HTMLButtonElement;
      button.dataset.browserNavigation = action;
      button.addEventListener('click', () => {
        if (action === 'refresh') {
          this.places.activate();
          void this.refresh();
        } else void this.navigateAction(action);
      });
      this.buttons.set(action, button);
    }

    this.locationsMenu.className = 'file-locations-menu';
    const locationsSummary = document.createElement('summary');
    locationsSummary.className = 'file-toolbar-dropdown-trigger';
    locationsSummary.title = t('fileBrowser.availableRoots');
    locationsSummary.setAttribute('aria-label', locationsSummary.title);
    locationsSummary.innerHTML = `${fileBrowserIcon('drive', 14)}<span class="file-toolbar-label">${t('fileBrowser.locations')}</span>${fileBrowserIcon('chevronDown', 12)}`;
    this.locationsList.className = 'file-locations-list';
    this.locationsList.setAttribute('aria-label', locationsSummary.title);
    this.locationsMenu.append(locationsSummary, this.locationsList);
    this.locationsMenu.addEventListener('toggle', () => {
      if (this.locationsMenu.open) this.places.render(this.metadata);
      if (this.locationsMenu.open && this.metadata)
        void this.refreshLocation(this.cwd ?? this.metadata.path);
    });

    this.uploadInput.type = 'file';
    this.uploadInput.multiple = true;
    this.uploadInput.hidden = true;
    this.uploadInput.addEventListener('change', () => {
      if (this.uploadInput.files?.length) {
        void this.uploadFiles(this.uploadInput.files);
      }
      this.uploadInput.value = '';
    });

    this.uploadButton.type = 'button';
    this.uploadButton.className = 'sl-icon-btn file-browser-upload-btn';
    this.uploadButton.title = t('fileBrowser.upload');
    this.uploadButton.setAttribute('aria-label', this.uploadButton.title);
    this.uploadButton.innerHTML = `${fileBrowserIcon('upload', 14)}<span class="file-toolbar-label">${t('fileBrowser.upload')}</span>`;
    this.uploadButton.addEventListener('click', () => {
      this.uploadInput.click();
    });

    location.classList.add('file-browser-location');
    this.error.className = 'file-browser-navigation-error';
    this.error.setAttribute('role', 'alert');
    this.error.hidden = true;
    this.errorText.className = 'file-browser-navigation-error-text';
    const dismissError = document.createElement('button');
    dismissError.type = 'button';
    dismissError.className = 'file-browser-navigation-error-dismiss';
    dismissError.setAttribute('aria-label', t('common.close'));
    dismissError.textContent = '×';
    dismissError.addEventListener('click', () => {
      this.error.hidden = true;
    });
    this.error.append(this.errorText, dismissError);
    actionsRow.prepend(this.locationsMenu);
    actionsRow.insertBefore(this.gallery, this.buttons.get('refresh') ?? null);
    actionsRow.insertBefore(this.sessionHere, this.buttons.get('refresh') ?? null);
    actionsRow.insertBefore(this.uploadButton, this.buttons.get('refresh') ?? null);
    const visibilityMenu = document.createElement('details');
    visibilityMenu.className = 'file-visibility-menu';
    const visibilitySummary = document.createElement('summary');
    visibilitySummary.innerHTML = fileBrowserIcon('eye', 15);
    visibilitySummary.title = t('fileBrowser.visibilityOptions');
    visibilitySummary.setAttribute('aria-label', visibilitySummary.title);
    visibilityMenu.append(visibilitySummary, this.visibility.root);
    actionsRow.append(visibilityMenu, this.uploadInput);
    toolbar.after(this.error);
    document.addEventListener(
      'keydown',
      (event) => {
        this.keydown(event);
      },
      {
        signal: this.eventsController.signal,
      },
    );
    this.syncControls();
  }

  public pasteAddress(event: ClipboardEvent): void {
    this.address.paste(event);
  }

  public setCwd(path: string): void {
    this.cwd = path;
    this.syncControls();
    if (!this.metadata) void this.navigate(path);
    else if (this.active && this.locationsMenu.open) void this.refreshLocation(path);
  }

  public dispose(): void {
    this.generation++;
    this.controller?.abort();
    this.locationController?.abort();
    this.visibility.dispose();
    this.setActive(false);
    this.eventsController.abort();
  }

  public setActive(active: boolean): void {
    if (active === this.active && this.events) return;
    if (active && !this.active) this.places.activate();
    this.active = active;
    this.releaseBackLayer?.();
    this.releaseBackLayer = active
      ? registerBackButtonLayer(() => {
          if (this.history.canBack) void this.navigateAction('back');
          else this.actions.returnToFiles();
        })
      : null;
    if (!active) {
      this.locationController?.abort();
      this.refreshController?.abort();
      this.events?.close();
      this.events = null;
      this.cancelRefreshTimer();
    } else {
      this.startWatching();
      if (this.metadata && !this.busy) this.scheduleRefresh();
    }
  }

  private startWatching(): void {
    this.events?.close();
    this.events = null;
    if (!this.active || !this.metadata) return;
    const query = new URLSearchParams({ path: this.metadata.path, sessionId: this.sessionId });
    this.events = new EventSource(`/api/files/events?${query}`);
    this.events.addEventListener('changed', () => {
      this.scheduleRefresh();
    });
    let connected = false;
    this.events.addEventListener('ready', () => {
      if (connected) this.scheduleRefresh();
      connected = true;
    });
  }

  private scheduleRefresh(): void {
    if (this.refreshTimer || !this.active) return;
    this.refreshTimer = setTimeout(() => {
      this.refreshTimer = null;
      void this.refresh();
    }, 500);
  }

  public async refresh(): Promise<void> {
    if (!this.active) {
      this.refreshAgain = true;
      return;
    }
    if (this.refreshTask) {
      this.refreshAgain = true;
      await this.refreshTask;
      return;
    }
    this.refreshTask = this.refilter();
    const button = this.buttons.get('refresh');
    if (button) button.disabled = true;
    try {
      await this.refreshTask;
    } finally {
      this.refreshTask = null;
      this.syncControls();
      if (this.refreshAgain) {
        this.refreshAgain = false;
        this.scheduleRefresh();
      }
    }
  }
  public cancelPending(): void {
    this.generation++;
    this.controller?.abort();
    this.navigation.setAttribute('aria-busy', 'false');
  }

  private async refreshLocation(cwd: string): Promise<void> {
    const path = this.metadata?.path;
    if (!path) return;
    this.locationController?.abort();
    const controller = new AbortController();
    this.locationController = controller;
    try {
      const next = await readFileNavigation(path, this.sessionId, controller.signal);
      if (
        !controller.signal.aborted &&
        this.root.isConnected &&
        this.cwd === cwd &&
        this.metadata?.path === path
      ) {
        this.metadata = next;
        this.renderLocation(!this.address.input.hidden);
        this.syncControls();
      }
    } catch {
      /* Keep the current view and the explicit CWD action if its metadata is unavailable. */
    }
  }

  private async navigateAction(action: string): Promise<void> {
    const path =
      action === 'back'
        ? this.history.backPath
        : action === 'forward'
          ? this.history.forwardPath
          : action === 'up'
            ? this.metadata?.parentPath
            : this.cwd;
    if (path)
      await this.navigate(path, action === 'back' || action === 'forward' ? action : 'push');
  }

  private cancelRefreshTimer(): void {
    if (this.refreshTimer !== null) clearTimeout(this.refreshTimer);
    this.refreshTimer = null;
  }
  public async navigate(
    path: string,
    action: 'push' | 'back' | 'forward' = 'push',
  ): Promise<boolean> {
    if (!path) return false;
    this.cancelRefreshTimer();
    const generation = ++this.generation;
    this.locationController?.abort();
    this.refreshController?.abort();
    // Initial folder hydration belongs to this pane, even if another session opens a file.
    // Interactive navigation still invalidates superseded document opens.
    this.openRequest = this.metadata && this.active ? beginFileOpen(this.sessionId) : null;
    this.controller?.abort();
    this.controller = new AbortController();
    this.error.hidden = true;
    this.navigation.setAttribute('aria-busy', 'true');
    try {
      const next = await readFileNavigation(path, this.sessionId, this.controller.signal, false);
      if (!this.current(generation)) return false;
      if (!next.exists) throw new Error(t('fileViewer.fileNotFound'));
      if (!next.isDirectory)
        return await this.openFileLocation(next, generation, this.controller.signal);
      return await this.openDirectoryLocation(next, action, generation, this.controller.signal);
    } catch (reason: unknown) {
      if (!this.current(generation)) return false;
      this.errorText.textContent =
        reason instanceof Error ? reason.message : t('fileBrowser.unableToLoad');
      this.error.hidden = false;
      return false;
    } finally {
      if (generation === this.generation) {
        this.navigation.setAttribute('aria-busy', 'false');
        this.syncControls();
      }
    }
  }

  private async openFileLocation(
    next: FileNavigation,
    generation: number,
    signal: AbortSignal,
  ): Promise<boolean> {
    if (!next.file) throw new Error(t('fileViewer.fileNotFound'));
    if (
      next.parentPath &&
      normalizeLauncherPathKey(next.parentPath) !== normalizeLauncherPathKey(this.currentPath ?? '')
    ) {
      // The server already supplied the authorized parent chain for this file.
      const parent: FileNavigation = {
        ...next,
        path: next.parentPath,
        parentPath: next.breadcrumbs[next.breadcrumbs.length - 2]?.path ?? null,
        isDirectory: true,
        file: null,
      };
      if (
        !(await this.openDirectoryLocation(parent, 'push', generation, signal)) ||
        !this.current(generation)
      )
        return false;
    }
    const accepted = await this.actions.file(next.file);
    this.restoreAddress();
    return accepted;
  }

  private async openDirectoryLocation(
    next: FileNavigation,
    action: 'push' | 'back' | 'forward',
    generation: number,
    signal: AbortSignal,
  ): Promise<boolean> {
    const preferences = getFileVisibility();
    const data = await fetchTree(next.path, this.sessionId, signal);
    if (!this.current(generation)) return false;
    if (!data) throw new Error(t('fileBrowser.unableToLoad'));
    if (preferences !== getFileVisibility())
      return await this.openDirectoryLocation(next, action, generation, signal);
    if (!(await this.actions.confirm()) || !this.current(generation)) {
      this.restoreAddress();
      return false;
    }
    if (action === 'back') this.history.back();
    else if (action === 'forward') this.history.forward();
    else this.history.push(next.path);
    this.metadata = next;
    this.actions.apply(next.path, data);
    if (this.actions.restoredExpansion?.()) this.scheduleRefresh();
    this.visibility.update(data.visibility);
    this.renderLocation();
    this.startWatching();
    // Optional terminal-detected locations can involve slow/offline paths. Enrich
    // the location chooser after rendering, independently from folder navigation.
    if (this.locationsMenu.open) void this.refreshLocation(this.cwd ?? next.path);
    return true;
  }

  private async refilter(): Promise<void> {
    const path = this.metadata?.path;
    if (!path) return;
    const preferences = getFileVisibility();
    const controller = new AbortController();
    this.refreshController = controller;
    this.error.hidden = true;
    const data = await fetchTree(path, this.sessionId, controller.signal);
    if (
      this.active &&
      !controller.signal.aborted &&
      this.root.isConnected &&
      this.metadata?.path === path &&
      getFileVisibility() === preferences
    ) {
      if (!data) {
        this.errorText.textContent = t('fileBrowser.unableToLoad');
        this.error.hidden = false;
        return;
      }
      await this.actions.refilter(path, data, controller.signal);
      this.visibility.update(data.visibility);
    }
  }

  private current(generation: number): boolean {
    return (
      generation === this.generation &&
      this.root.isConnected &&
      (!this.openRequest || isFileOpenCurrent(this.openRequest))
    );
  }
  public async uploadFiles(files: FileList | File[]): Promise<void> {
    const directory = this.metadata?.path;
    if (!directory || this.uploading) return;
    this.uploading = true;
    this.error.hidden = true;
    this.syncControls();
    const label = this.uploadButton.querySelector<HTMLElement>('.file-toolbar-label');
    const restoreLabel = (): void => {
      if (label) label.textContent = t('fileBrowser.upload');
      this.uploadButton.title = t('fileBrowser.upload');
    };
    try {
      const result = await uploadFilesToDirectory(directory, this.sessionId, files, {
        signal: this.eventsController.signal,
        onProgress: ({ fileName, uploadedBytes, totalBytes }) => {
          const pct =
            totalBytes > 0 ? Math.min(100, Math.round((uploadedBytes / totalBytes) * 100)) : 100;
          if (label) label.textContent = `${pct}%`;
          this.uploadButton.title = `${t('fileBrowser.upload')}: ${fileName} (${pct}%)`;
        },
      });
      if (result.errors.length > 0) {
        this.errorText.textContent = result.errors.join(' · ');
        this.error.hidden = false;
      }
      if (result.uploaded.length > 0) {
        await this.refresh();
      }
    } catch (reason: unknown) {
      if (!this.eventsController.signal.aborted) {
        this.errorText.textContent =
          reason instanceof Error ? reason.message : t('fileBrowser.uploadFailed');
        this.error.hidden = false;
      }
    } finally {
      restoreLabel();
      this.uploading = false;
      this.syncControls();
    }
  }

  private restoreAddress(): void {
    const data = this.metadata;
    if (data)
      this.address.show(
        data.path,
        data.breadcrumbs.map((item, index) => ({
          fullPath: item.path,
          label: index === 0 ? item.path : item.name,
        })),
      );
  }

  private keydown(event: KeyboardEvent): void {
    if (
      !this.active ||
      event.defaultPrevented ||
      event.isComposing ||
      document.querySelector('.modal-overlay, .file-unsaved-overlay, .modal:not(.hidden)')
    )
      return;
    const key = event.key.toLowerCase();
    const editing =
      event.target instanceof HTMLElement &&
      !!event.target.closest('textarea, input, [contenteditable="true"]');
    const action = navigationShortcut(event);
    if (action && !editing) {
      event.preventDefault();
      void this.navigateAction(action);
    } else if (isAddressShortcut(event)) {
      event.preventDefault();
      this.address.focus();
    } else if (key === 'f5' && this.root.parentElement?.contains(document.activeElement)) {
      event.preventDefault();
      void this.refresh();
    }
  }

  private renderLocation(preserveAddress = false): void {
    if (!this.metadata) return;
    if (!preserveAddress) this.restoreAddress();
    this.places.render(this.metadata);
  }

  public mount(browser: HTMLElement): void {
    const layout = pickerPart(browser, '.file-browser-layout');
    pickerPart(this.root, '.sl-main').append(layout);
    browser.prepend(this.root);
  }

  private syncControls(): void {
    const enabled = {
      back: this.history.canBack,
      forward: this.history.canForward,
      up: !!this.metadata?.parentPath,
      cwd:
        !!this.cwd &&
        normalizeLauncherPathKey(this.cwd) !== normalizeLauncherPathKey(this.currentPath ?? ''),
      refresh: !!this.metadata && !this.refreshTask,
    };
    for (const [action, button] of this.buttons)
      button.disabled = !enabled[action as keyof typeof enabled];
    this.gallery.disabled = !this.metadata;
    this.sessionHere.disabled = !this.metadata;
    this.uploadButton.disabled = !this.metadata || this.uploading;
    this.uploadButton.classList.toggle('is-uploading', this.uploading);
    const cwdButton = this.buttons.get('cwd');
    if (cwdButton) {
      cwdButton.hidden = !enabled.cwd;
      cwdButton.title = `${t('fileBrowser.toCwd')}: ${this.cwd ?? ''}`;
    }
    for (const action of ['back', 'forward', 'up']) {
      const button = this.buttons.get(action);
      if (!button) continue;
      const path =
        action === 'back'
          ? this.history.backPath
          : action === 'forward'
            ? this.history.forwardPath
            : this.metadata?.parentPath;
      button.title = `${t(`fileViewer.${action}`)}${path ? `: ${path}` : ''}`;
    }
  }
}
