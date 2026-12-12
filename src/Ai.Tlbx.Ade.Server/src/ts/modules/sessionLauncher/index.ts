import { escapeHtml } from '../../utils/dom';
import type { AgentControllerInstallation } from '../../api/types';
import { showTextPrompt } from '../../utils/dialog';
import { JS_BUILD_VERSION } from '../../constants';
import { $activeSessionId, $sessionList } from '../../stores';
import { t } from '../i18n';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { getLaunchableHubMachines, refreshHubState, subscribeHubState } from '../hub/runtime';
import type { HubMachineState } from '../hub/types';
import type { LaunchEntry } from '../history/historyDropdown';
import { removeHistoryEntry } from '../history/historyApi';
import { openProviderResumePicker } from '../providerResume';
import {
  applyLauncherBrowserDefaults,
  buildLauncherPlaces,
  commitLauncherPathForAction,
  filterLauncherDirectoryEntries,
  resolveTuiCommandForProfile,
  type LauncherPlaceItem,
} from './launcherInit';
import {
  getCachedConversationDirs,
  getCachedDirectoryListing,
  getCachedHistoryEntries,
  getCachedHomeDefaults,
  getCachedInstallations,
  getCachedTargetRoots,
  getRememberedLauncherRecentPaths,
  getRememberedSurfaceMode,
  invalidateCachedDirectoryListing,
  rememberLauncherRecentPath,
  rememberSurfaceMode,
  setCachedConversationDirs,
  setCachedDirectoryListing,
  setCachedHistoryEntries,
  setCachedHomeDefaults,
  setCachedInstallations,
  setCachedTargetRoots,
  type LauncherSurfaceMode,
} from './launcherCache';
import {
  cloneLauncherRepository,
  createLauncherFolder,
  fetchAgentControllerInstallations,
  fetchDirectories,
  fetchHomePath,
  fetchLauncherConversationDirs,
  fetchLauncherHistoryEntries,
  fetchScopeBoxPeers,
  fetchTargetRoots,
  fetchWritableDirectory,
  type LauncherDirectoryEntry,
  type LauncherDirectoryListResponse,
  type ScopeBoxPeerInfo,
} from './launcherApi';
import {
  buildBookmarksPaneHtml,
  buildBreadcrumbsHtml,
  buildFolderListHtml,
  buildPlacesSidebarHtml,
  buildProviderBarHtml,
  formatPrimaryLaunchLabel,
  type LauncherRenderProviderDef,
} from './launcherRender';

export type LauncherProvider = string;
export type LauncherLaunchMode = 'new' | 'resume';
export type { LauncherSurfaceMode };

const LOCAL_TARGET_ID = 'local';
const LAST_PROVIDER_STORAGE_KEY = 'tlbx.sessionLauncher.lastProvider';

export function getRememberedSessionLauncherProvider(): LauncherProvider | null {
  if (typeof localStorage === 'undefined') {
    return null;
  }
  try {
    return localStorage.getItem(LAST_PROVIDER_STORAGE_KEY)?.trim() || null;
  } catch {
    return null;
  }
}

export function rememberSessionLauncherProvider(provider: LauncherProvider): void {
  const normalizedProvider = provider.trim();
  if (!normalizedProvider || typeof localStorage === 'undefined') {
    return;
  }
  try {
    localStorage.setItem(LAST_PROVIDER_STORAGE_KEY, normalizedProvider);
  } catch {
    // Ignore storage failures.
  }
}

export interface LocalSessionLauncherTarget {
  id: typeof LOCAL_TARGET_ID;
  kind: 'local';
}

export interface HubSessionLauncherTarget {
  id: string;
  kind: 'hub';
  machineId: string;
  machineName: string;
  baseUrl: string;
  currentVersion: string | null;
}

export type SessionLauncherTarget = LocalSessionLauncherTarget | HubSessionLauncherTarget;

export interface SessionLauncherSelection {
  provider: LauncherProvider;
  launchMode: LauncherLaunchMode;
  surfaceMode?: LauncherSurfaceMode;
  tuiCommand?: string | null;
  workingDirectory: string | null;
  resumeThreadId?: string | null;
  target: SessionLauncherTarget;
  bookmarkEntry?: LaunchEntry | null;
}

let activeLauncherPromise: Promise<SessionLauncherSelection | null> | null = null;

interface LauncherState {
  homePath: string;
  startPath: string;
  currentPath: string;
  pathDraft: string;
  pathDirty: boolean;
  pathEditing: boolean;
  filterQuery: string;
  highlightedIndex: number;
  providersLoaded: boolean;
  pathHistory: string[];
  parentPath: string | null;
  roots: LauncherDirectoryEntry[];
  entries: LauncherDirectoryEntry[];
  historyEntries: LaunchEntry[];
  conversationDirs: Array<{ path: string; providerHint?: string | null }>;
  loading: boolean;
  loadingMessage: string | null;
  error: string | null;
  requestToken: number;
  targets: SessionLauncherTarget[];
  selectedTargetId: string;
  selectedProvider: LauncherProvider;
  surfaceMode: LauncherSurfaceMode;
  agentControllerInstallations: AgentControllerInstallation[];
}

export function buildSessionLauncherTargets(
  machines: ReadonlyArray<HubMachineState>,
  scopePeers: ReadonlyArray<ScopeBoxPeerInfo> = [],
): SessionLauncherTarget[] {
  const peerTargets: HubSessionLauncherTarget[] = scopePeers
    .filter((peer) => peer.online)
    .map((peer) => ({
      id: `peer:${peer.nodeId}`,
      kind: 'hub' as const,
      machineId: peer.nodeId,
      machineName: peer.name,
      baseUrl: peer.linkUrl,
      currentVersion: peer.version ?? null,
    }));

  const seenIds = new Set(peerTargets.map((target) => target.machineId));
  const hubTargets: HubSessionLauncherTarget[] = machines
    .filter((machine) => !seenIds.has(machine.machine.id))
    .map((machine) => ({
      id: `hub:${machine.machine.id}`,
      kind: 'hub' as const,
      machineId: machine.machine.id,
      machineName: machine.machine.name,
      baseUrl: machine.machine.baseUrl,
      currentVersion: machine.currentVersion ?? null,
    }));

  return [{ id: LOCAL_TARGET_ID, kind: 'local' }, ...peerTargets, ...hubTargets];
}

export function isProviderSupportedOnTarget(
  _provider: LauncherProvider,
  _target: SessionLauncherTarget,
): boolean {
  return true;
}

function getMajorMinorVersion(version: string | null | undefined): string | null {
  const match = version?.trim().match(/^v?(\d+)\.(\d+)/i);
  return match ? `${match[1]}.${match[2]}` : null;
}

export function hasMatchingMajorMinorVersion(
  localVersion: string | null | undefined,
  remoteVersion: string | null | undefined,
): boolean {
  const localMajorMinor = getMajorMinorVersion(localVersion);
  const remoteMajorMinor = getMajorMinorVersion(remoteVersion);
  return !localMajorMinor || !remoteMajorMinor || localMajorMinor === remoteMajorMinor;
}

export function getSessionLauncherProviderDefinitions(
  installations: ReadonlyArray<AgentControllerInstallation> = [],
): ReadonlyArray<LauncherRenderProviderDef> {
  return [
    {
      provider: 'terminal',
      title: t('sessionLauncher.terminalTitle'),
      description: t('sessionLauncher.terminalDescription'),
      launchLabel: t('sessionLauncher.startTerminal'),
      tuiCommand: null,
    },
    ...installations.map((installation) => ({
      provider: installation.profile,
      title: installation.name,
      description: `${installation.protocol} · ${installation.command}`,
      launchLabel: installation.name,
      supportsResume: installation.supportsResume,
      tuiCommand: resolveTuiCommandForProfile(installation.profile, installation.command),
    })),
  ];
}

function resolveOpeningPresetPath(): string | null {
  const activeId = $activeSessionId.get();
  const sessions = $sessionList.get();
  const activeSession = activeId ? sessions.find((s) => s.id === activeId) : undefined;
  const activeDir = activeSession?.currentDirectory?.trim();
  if (activeDir) {
    return activeDir;
  }
  const recent = getRememberedLauncherRecentPaths();
  return recent[0] ?? null;
}

function collectLauncherPlaces(state: LauncherState): {
  bookmarks: LauncherPlaceItem[];
  recent: LauncherPlaceItem[];
} {
  const bookmarkItems = state.historyEntries
    .filter((entry) => entry.isStarred && entry.workingDirectory.trim().length > 0)
    .sort((a, b) => a.order - b.order)
    .map((entry) => ({
      label: entry.label?.trim() || '',
      path: entry.workingDirectory.trim(),
    }));

  const recentItems: Array<{ path: string; label?: string | null; providerHint?: string | null }> =
    [];

  for (const path of getRememberedLauncherRecentPaths()) {
    recentItems.push({ path });
  }
  for (const session of $sessionList.get()) {
    if (session.currentDirectory?.trim()) {
      recentItems.push({
        path: session.currentDirectory.trim(),
        providerHint: session.profileHint,
      });
    }
  }
  for (const dir of state.conversationDirs) {
    recentItems.push(dir);
  }
  for (const entry of state.historyEntries) {
    if (!entry.isStarred && entry.workingDirectory.trim().length > 0) {
      recentItems.push({ path: entry.workingDirectory.trim() });
    }
  }

  return buildLauncherPlaces({ bookmarks: bookmarkItems, recentPaths: recentItems });
}

function getLauncherTargetWarning(target: SessionLauncherTarget): string | null {
  if (target.kind !== 'hub') {
    return null;
  }
  const localVersion = JS_BUILD_VERSION;
  if (!hasMatchingMajorMinorVersion(localVersion, target.currentVersion)) {
    return `${t('sessionLauncher.remoteVersionWarning')} (${target.currentVersion ?? '?'} vs ${localVersion})`;
  }
  return null;
}

function buildModalShellHtml(): string {
  return `
    <div class="modal session-launcher-modal" role="dialog" aria-modal="true" aria-labelledby="session-launcher-title">
      <div class="modal-content session-launcher-content">
        <div class="sl-header">
          <div class="sl-header-left">
            <h3 id="session-launcher-title">${escapeHtml(t('sessionLauncher.title'))}</h3>
            <div class="sl-targets" data-role="targets" hidden></div>
          </div>
          <button class="modal-close" type="button" data-role="cancel" aria-label="${escapeHtml(t('dialog.cancel'))}">&times;</button>
        </div>
        <div class="sl-dialog-split">
          <aside class="sl-bookmarks-pane" data-role="bookmarks-pane" aria-label="${escapeHtml(t('sessionLauncher.bookmarks'))}"></aside>
          <div class="sl-new-session-pane">
            <div class="sl-provider-bar" data-role="providers"></div>
            <div class="sl-provider-hint" data-role="provider-hint" hidden></div>
            <div class="sl-picker">
              <div class="sl-toolbar">
                <div class="sl-nav-group">
                  <button type="button" class="sl-icon-btn" data-action="back" title="${escapeHtml(t('sessionLauncher.back'))}" aria-label="${escapeHtml(t('sessionLauncher.back'))}" disabled>
                    <svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12.5 5 7.5 10l5 5"/></svg>
                  </button>
                  <button type="button" class="sl-icon-btn" data-action="up" title="${escapeHtml(t('sessionLauncher.up'))}" aria-label="${escapeHtml(t('sessionLauncher.up'))}" disabled>
                    <svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M10 15V5m0 0-4 4m4-4 4 4"/></svg>
                  </button>
                </div>
                <div class="sl-address-bar" data-role="address-bar">
                  <div class="sl-breadcrumbs" data-role="breadcrumbs"></div>
                  <input
                    type="text"
                    class="sl-path-input"
                    data-role="path"
                    spellcheck="false"
                    autocomplete="off"
                    hidden
                  />
                </div>
                <div class="sl-toolbar-actions">
                  <input
                    type="search"
                    class="sl-filter-input"
                    data-role="filter"
                    placeholder="${escapeHtml(t('sessionLauncher.filterFolders'))}"
                    aria-label="${escapeHtml(t('sessionLauncher.filterFolders'))}"
                    spellcheck="false"
                    autocomplete="off"
                  />
                  <button type="button" class="sl-icon-btn" data-action="new-folder" title="${escapeHtml(t('sessionLauncher.newFolder'))}" aria-label="${escapeHtml(t('sessionLauncher.newFolder'))}">
                    <svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2.5 5.5A1.5 1.5 0 0 1 4 4h3.4l1.6 1.8H16A1.5 1.5 0 0 1 17.5 7.3v7.2A1.5 1.5 0 0 1 16 16H4a1.5 1.5 0 0 1-1.5-1.5V5.5Z"/><path d="M10 8.5v4.5M7.75 10.75h4.5"/></svg>
                  </button>
                  <button type="button" class="sl-icon-btn" data-action="clone-repo" title="${escapeHtml(t('sessionLauncher.cloneRepo'))}" aria-label="${escapeHtml(t('sessionLauncher.cloneRepo'))}">
                    <svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="6" cy="5.5" r="1.8"/><circle cx="14" cy="5.5" r="1.8"/><circle cx="10" cy="14.5" r="1.8"/><path d="M6 7.3v1.5a2 2 0 0 0 2 2h4a2 2 0 0 0 2-2V7.3M10 10.8v1.9"/></svg>
                  </button>
                </div>
              </div>
              <div class="sl-panes">
                <aside class="sl-places" data-role="places" aria-label="${escapeHtml(t('sessionLauncher.places'))}"></aside>
                <div class="sl-main">
                  <div class="sl-status" data-role="status" hidden></div>
                  <div class="sl-folder-list" data-role="list" role="listbox"></div>
                </div>
              </div>
            </div>
            <div class="sl-footer">
              <div class="sl-footer-path" data-role="footer-path"></div>
              <div class="sl-footer-actions">
                <button type="button" class="sl-btn sl-btn-ghost" data-role="cancel">${escapeHtml(t('dialog.cancel'))}</button>
                <button type="button" class="sl-btn sl-btn-secondary" data-role="resume-btn" hidden>${escapeHtml(t('providerResume.title'))}</button>
                <button type="button" class="sl-btn sl-btn-primary" data-role="launch-btn">${escapeHtml(t('sessionLauncher.startTerminal'))}</button>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  `;
}

export async function openSessionLauncher(): Promise<SessionLauncherSelection | null> {
  if (activeLauncherPromise) {
    return null;
  }
  activeLauncherPromise = openSessionLauncherInternal();
  try {
    return await activeLauncherPromise;
  } finally {
    activeLauncherPromise = null;
  }
}

/* eslint-disable complexity, max-lines-per-function -- modal controller coordinates keyboard navigation, async directory loading, and cached places in one closure. */
async function openSessionLauncherInternal(): Promise<SessionLauncherSelection | null> {
  return new Promise((resolve) => {
    const overlay = document.createElement('div');
    overlay.className = 'modal-overlay session-launcher-overlay';
    overlay.innerHTML = buildModalShellHtml();

    const cachedInstallations = getCachedInstallations();
    const rememberedProvider = getRememberedSessionLauncherProvider() ?? 'terminal';
    const openingPresetPath = resolveOpeningPresetPath();
    const cachedHome = getCachedHomeDefaults(LOCAL_TARGET_ID);
    const cachedRoots = getCachedTargetRoots(LOCAL_TARGET_ID) ?? [];
    const initialCandidatePath =
      openingPresetPath ?? cachedHome?.startPath ?? cachedHome?.homePath ?? '';
    const cachedInitialListing = initialCandidatePath
      ? getCachedDirectoryListing(LOCAL_TARGET_ID, initialCandidatePath)
      : null;

    const state: LauncherState = {
      homePath: cachedHome?.homePath ?? '',
      startPath: cachedHome?.startPath ?? '',
      currentPath: cachedInitialListing?.path ?? initialCandidatePath,
      pathDraft: cachedInitialListing?.path ?? initialCandidatePath,
      pathDirty: false,
      pathEditing: false,
      filterQuery: '',
      highlightedIndex: -1,
      providersLoaded: cachedInstallations !== null,
      pathHistory: [],
      parentPath: cachedInitialListing?.parentPath ?? null,
      roots: cachedRoots,
      entries: cachedInitialListing?.entries ?? [],
      historyEntries: getCachedHistoryEntries() ?? [],
      conversationDirs: getCachedConversationDirs() ?? [],
      loading: false,
      loadingMessage: null,
      error: null,
      requestToken: 0,
      targets: buildSessionLauncherTargets(getLaunchableHubMachines()),
      selectedTargetId: LOCAL_TARGET_ID,
      selectedProvider: rememberedProvider,
      surfaceMode: getRememberedSurfaceMode(rememberedProvider),
      agentControllerInstallations: cachedInstallations ?? [],
    };

    function requireEl(selector: string): HTMLElement {
      const el = overlay.querySelector<HTMLElement>(selector);
      if (!el) throw new Error(`Session launcher element missing: ${selector}`);
      return el;
    }

    const bookmarksPaneEl = requireEl('[data-role="bookmarks-pane"]');
    const targetsEl = requireEl('[data-role="targets"]');
    const providersEl = requireEl('[data-role="providers"]');
    const providerHintEl = requireEl('[data-role="provider-hint"]');
    const addressBarEl = requireEl('[data-role="address-bar"]');
    const breadcrumbsEl = requireEl('[data-role="breadcrumbs"]');
    const pathEl = requireEl('[data-role="path"]') as HTMLInputElement;
    const filterEl = requireEl('[data-role="filter"]') as HTMLInputElement;
    const placesEl = requireEl('[data-role="places"]');
    const statusEl = requireEl('[data-role="status"]');
    const listEl = requireEl('[data-role="list"]');
    const footerPathEl = requireEl('[data-role="footer-path"]');
    const launchBtn = requireEl('[data-role="launch-btn"]') as HTMLButtonElement;
    const resumeBtn = requireEl('[data-role="resume-btn"]') as HTMLButtonElement;
    const backBtn = requireEl('[data-action="back"]') as HTMLButtonElement;
    const upBtn = requireEl('[data-action="up"]') as HTMLButtonElement;

    let releaseBackButtonLayer: (() => void) | null = null;
    let rootsController: AbortController | undefined;
    let pathFollowTimer: number | null = null;

    function clearPendingPathFollow(): void {
      if (pathFollowTimer !== null) {
        window.clearTimeout(pathFollowTimer);
        pathFollowTimer = null;
      }
    }

    function getSelectedTarget(): SessionLauncherTarget {
      return (
        state.targets.find((target) => target.id === state.selectedTargetId) ?? {
          id: LOCAL_TARGET_ID,
          kind: 'local',
        }
      );
    }

    function getActiveProviderDef(): LauncherRenderProviderDef | undefined {
      const target = getSelectedTarget();
      const defs = getSessionLauncherProviderDefinitions(state.agentControllerInstallations);
      return (
        defs.find(
          (def) =>
            def.provider === state.selectedProvider &&
            isProviderSupportedOnTarget(def.provider, target),
        ) ?? defs[0]
      );
    }

    function getVisibleEntries(): LauncherDirectoryEntry[] {
      return filterLauncherDirectoryEntries(state.entries, state.filterQuery);
    }

    let scopeBoxPeers: ScopeBoxPeerInfo[] = [];

    function renderTargets(): void {
      state.targets = buildSessionLauncherTargets(getLaunchableHubMachines(), scopeBoxPeers);
      if (!state.targets.some((target) => target.id === state.selectedTargetId)) {
        state.selectedTargetId = LOCAL_TARGET_ID;
      }
      const show = state.targets.length > 1;
      targetsEl.hidden = !show;
      if (!show) {
        targetsEl.innerHTML = '';
        return;
      }
      targetsEl.innerHTML = state.targets
        .map((target) => {
          const active = state.selectedTargetId === target.id ? ' active' : '';
          const label =
            target.kind === 'local' ? t('sessionLauncher.localTargetTitle') : target.machineName;
          return `<button type="button" class="sl-target-pill${active}" data-target-id="${escapeHtml(target.id)}">${escapeHtml(label)}</button>`;
        })
        .join('');
    }

    function renderProvidersAndFooter(): void {
      const target = getSelectedTarget();
      const definitions = getSessionLauncherProviderDefinitions(state.agentControllerInstallations);
      const activeDef = getActiveProviderDef();
      const effectiveMode: LauncherSurfaceMode =
        activeDef?.tuiCommand && state.surfaceMode === 'tui' ? 'tui' : 'acp';

      providersEl.innerHTML = buildProviderBarHtml({
        definitions,
        selectedProvider: state.selectedProvider,
        surfaceMode: effectiveMode,
        isProviderSupported: (provider) => isProviderSupportedOnTarget(provider, target),
        providersLoading: !state.providersLoaded,
      });

      const warning = getLauncherTargetWarning(target);
      providerHintEl.hidden = !warning;
      providerHintEl.textContent = warning ?? '';

      const canLaunch = !state.loading && Boolean(state.currentPath || state.pathDraft.trim());
      launchBtn.disabled = !canLaunch;
      launchBtn.textContent = formatPrimaryLaunchLabel(activeDef, effectiveMode);

      const showResume =
        activeDef !== undefined &&
        activeDef.provider !== 'terminal' &&
        effectiveMode === 'acp' &&
        activeDef.supportsResume !== false &&
        target.kind === 'local';
      resumeBtn.hidden = !showResume;
      resumeBtn.disabled = !canLaunch;

      const displayPath = state.currentPath || state.pathDraft;
      footerPathEl.textContent = displayPath;
      footerPathEl.title = displayPath;
    }

    function renderNavigation(): void {
      backBtn.disabled = state.pathHistory.length === 0;
      upBtn.disabled = !state.parentPath;
      breadcrumbsEl.hidden = state.pathEditing;
      pathEl.hidden = !state.pathEditing;
      if (!state.pathEditing) {
        breadcrumbsEl.innerHTML = buildBreadcrumbsHtml(state.currentPath || state.pathDraft);
      } else if (pathEl.value !== state.pathDraft) {
        pathEl.value = state.pathDraft;
      }
    }

    function renderPlaces(): void {
      bookmarksPaneEl.innerHTML = buildBookmarksPaneHtml(state.historyEntries);
      const target = getSelectedTarget();
      const { bookmarks, recent } = collectLauncherPlaces(state);
      placesEl.innerHTML = buildPlacesSidebarHtml({
        bookmarks,
        recent,
        homePath: state.homePath,
        roots: state.roots,
        currentPath: state.currentPath,
        isLocal: target.kind === 'local',
      });
    }

    function renderStatus(): void {
      const show = Boolean(state.error) || (state.loading && state.entries.length === 0);
      statusEl.hidden = !show;
      statusEl.classList.toggle('error', Boolean(state.error));
      statusEl.textContent = state.error
        ? state.error
        : (state.loadingMessage ?? t('sessionLauncher.loading'));
    }

    function renderList(): void {
      const visible = getVisibleEntries();
      if (state.highlightedIndex >= visible.length) {
        state.highlightedIndex = visible.length - 1;
      }
      listEl.innerHTML = buildFolderListHtml({
        entries: visible,
        highlightedIndex: state.highlightedIndex,
        filterQuery: state.filterQuery,
      });
    }

    function renderAll(): void {
      renderTargets();
      renderProvidersAndFooter();
      renderNavigation();
      renderPlaces();
      renderStatus();
      renderList();
    }

    function enterPathEditMode(): void {
      state.pathEditing = true;
      state.pathDraft = state.currentPath || state.pathDraft;
      renderNavigation();
      pathEl.focus();
      pathEl.select();
    }

    function exitPathEditMode(revert: boolean): void {
      if (!state.pathEditing) return;
      state.pathEditing = false;
      if (revert) {
        state.pathDraft = state.currentPath;
        state.error = null;
      }
      renderNavigation();
      renderStatus();
    }

    function applyDirectoryResponse(
      response: LauncherDirectoryListResponse,
      previousPath: string,
      recordHistory: boolean | undefined,
      requestedDraft: string,
    ): void {
      state.currentPath = response.path;
      if (state.pathDraft === requestedDraft || !state.pathEditing) {
        state.pathDraft = response.path;
      }
      state.parentPath = response.parentPath;
      state.entries = response.entries;
      state.filterQuery = '';
      if (filterEl.value) filterEl.value = '';
      state.highlightedIndex = -1;
      if (
        recordHistory !== false &&
        previousPath &&
        previousPath !== response.path &&
        state.pathHistory[state.pathHistory.length - 1] !== previousPath
      ) {
        state.pathHistory.push(previousPath);
      }
      state.error = null;
    }

    async function loadDirectory(
      path: string,
      options?: {
        recordHistory?: boolean;
        suppressErrors?: boolean;
        target?: SessionLauncherTarget;
        initial?: boolean;
        bypassCache?: boolean;
      },
    ): Promise<boolean> {
      if (!options?.initial) {
        state.pathDirty = true;
      }

      const target = options?.target ?? getSelectedTarget();
      const targetId = target.id;
      const previousPath = state.currentPath;
      const requestedDraft = state.pathDraft;
      const requestToken = ++state.requestToken;

      const cached = options?.bypassCache ? null : getCachedDirectoryListing(targetId, path);
      if (cached) {
        applyDirectoryResponse(cached, previousPath, options?.recordHistory, requestedDraft);
        renderNavigation();
        renderPlaces();
        renderList();
        renderProvidersAndFooter();
        renderStatus();
      } else {
        state.loading = true;
        state.loadingMessage = t('sessionLauncher.loading');
        if (!options?.suppressErrors) state.error = null;
        renderStatus();
        renderProvidersAndFooter();
      }

      try {
        const response = await fetchDirectories(target, path);
        if (requestToken !== state.requestToken || state.selectedTargetId !== targetId) {
          return false;
        }
        setCachedDirectoryListing(targetId, response);
        applyDirectoryResponse(
          response,
          cached ? response.path : previousPath,
          cached ? false : options?.recordHistory,
          requestedDraft,
        );
        return true;
      } catch (error) {
        if (requestToken !== state.requestToken || state.selectedTargetId !== targetId) {
          return false;
        }
        if (!options?.suppressErrors) {
          state.error = error instanceof Error ? error.message : String(error);
        }
        return false;
      } finally {
        if (requestToken === state.requestToken) {
          state.loading = false;
          state.loadingMessage = null;
          renderNavigation();
          renderPlaces();
          renderList();
          renderProvidersAndFooter();
          renderStatus();
        }
      }
    }

    async function loadRoots(target: SessionLauncherTarget): Promise<void> {
      rootsController?.abort();
      rootsController = new AbortController();
      try {
        const entries = await fetchTargetRoots(target, rootsController.signal);
        if (rootsController.signal.aborted || state.selectedTargetId !== target.id) return;
        state.roots = entries;
        setCachedTargetRoots(target.id, entries);
        renderPlaces();
      } catch {
        // Roots are optional.
      }
    }

    async function loadSelectedTargetBrowser(
      target: SessionLauncherTarget,
      presetPath?: string | null,
    ): Promise<void> {
      void loadRoots(target);
      const cached = getCachedHomeDefaults(target.id);
      if (cached) {
        const pathToLoad = applyLauncherBrowserDefaults(state, cached, presetPath);
        if (pathToLoad) {
          void loadDirectory(pathToLoad, { recordHistory: false, target, initial: true });
        }
      }

      try {
        const defaults = await fetchHomePath(target);
        if (state.selectedTargetId !== target.id) return;
        setCachedHomeDefaults(target.id, defaults);
        if (!cached) {
          const pathToLoad = applyLauncherBrowserDefaults(state, defaults, presetPath);
          if (pathToLoad) {
            await loadDirectory(pathToLoad, { recordHistory: false, target, initial: true });
          }
        } else {
          state.homePath = defaults.homePath || defaults.path;
          renderPlaces();
        }
      } catch (error) {
        if (state.selectedTargetId !== target.id) return;
        if (!state.currentPath) {
          state.error = error instanceof Error ? error.message : String(error);
          renderStatus();
        }
      }
    }

    function close(result: SessionLauncherSelection | null): void {
      rootsController?.abort();
      clearPendingPathFollow();
      document.removeEventListener('keydown', onKeyDown);
      releaseHubStateSubscription();
      releaseBackButtonLayer?.();
      releaseBackButtonLayer = null;
      overlay.remove();
      resolve(result);
    }

    async function commitCurrentPath(): Promise<string | null> {
      clearPendingPathFollow();
      return commitLauncherPathForAction(
        {
          getPathDraft: () => state.pathDraft,
          getCurrentPath: () => state.currentPath,
          getTargetId: () => state.selectedTargetId,
          loadDirectory: (p) => loadDirectory(p),
          setError: (msg) => {
            state.error = msg;
            renderStatus();
          },
        },
        'Path is required',
      );
    }

    async function launch(options?: {
      launchMode?: LauncherLaunchMode;
      overridePath?: string | null;
      resumeThreadId?: string | null;
    }): Promise<void> {
      const target = getSelectedTarget();
      const activeDef = getActiveProviderDef();
      if (!activeDef || !isProviderSupportedOnTarget(activeDef.provider, target)) {
        return;
      }

      const workingDirectory = options?.overridePath?.trim() || (await commitCurrentPath());
      if (!workingDirectory || state.selectedTargetId !== target.id) {
        return;
      }

      const effectiveSurfaceMode: LauncherSurfaceMode =
        activeDef.provider !== 'terminal' && activeDef.tuiCommand && state.surfaceMode === 'tui'
          ? 'tui'
          : 'acp';

      rememberSessionLauncherProvider(activeDef.provider);
      if (activeDef.provider !== 'terminal') {
        rememberSurfaceMode(activeDef.provider, effectiveSurfaceMode);
      }
      if (target.kind === 'local') {
        rememberLauncherRecentPath(workingDirectory);
      }

      close({
        provider: activeDef.provider,
        launchMode: options?.launchMode ?? 'new',
        surfaceMode: activeDef.provider === 'terminal' ? 'tui' : effectiveSurfaceMode,
        tuiCommand: effectiveSurfaceMode === 'tui' ? (activeDef.tuiCommand ?? null) : null,
        workingDirectory,
        resumeThreadId: options?.resumeThreadId?.trim() || null,
        target,
      });
    }

    async function runCreateFolder(): Promise<void> {
      const parentPath = await commitCurrentPath();
      if (!parentPath) return;
      const target = getSelectedTarget();
      try {
        const access = await fetchWritableDirectory(target, parentPath);
        if (!access.canWrite) {
          state.error = t('sessionLauncher.directoryNotWritable');
          renderStatus();
          return;
        }
        const folderName = await showTextPrompt({
          title: t('sessionLauncher.newFolderTitle'),
          message: t('sessionLauncher.newFolderPrompt'),
          placeholder: t('sessionLauncher.newFolderPlaceholder'),
          confirmLabel: t('sessionLauncher.createFolder'),
          validate: (value) => {
            if (!value.trim()) return t('sessionLauncher.folderNameRequired');
            if (/[\\/]/.test(value)) return t('sessionLauncher.folderNameInvalid');
            return null;
          },
        });
        if (!folderName) return;
        const created = await createLauncherFolder(target, access.path, folderName);
        invalidateCachedDirectoryListing(target.id, access.path);
        await loadDirectory(created.path, { bypassCache: true });
      } catch (error) {
        state.error = error instanceof Error ? error.message : String(error);
        renderStatus();
      }
    }

    async function runCloneRepo(): Promise<void> {
      const parentPath = await commitCurrentPath();
      if (!parentPath) return;
      const target = getSelectedTarget();
      try {
        const access = await fetchWritableDirectory(target, parentPath);
        if (!access.canWrite) {
          state.error = t('sessionLauncher.directoryNotWritable');
          renderStatus();
          return;
        }
        const repositoryUrl = await showTextPrompt({
          title: t('sessionLauncher.cloneRepoTitle'),
          message: t('sessionLauncher.cloneRepoPrompt'),
          placeholder: t('sessionLauncher.cloneRepoPlaceholder'),
          confirmLabel: t('sessionLauncher.cloneRepoAction'),
          validate: (value) => (value.trim() ? null : t('sessionLauncher.repoUrlRequired')),
        });
        if (!repositoryUrl) return;
        state.loading = true;
        state.loadingMessage = t('sessionLauncher.cloningRepo');
        renderStatus();
        renderProvidersAndFooter();
        const cloned = await cloneLauncherRepository(target, access.path, repositoryUrl);
        invalidateCachedDirectoryListing(target.id, access.path);
        await launch({ overridePath: cloned.path });
      } catch (error) {
        state.loading = false;
        state.loadingMessage = null;
        state.error = error instanceof Error ? error.message : String(error);
        renderStatus();
        renderProvidersAndFooter();
      }
    }

    async function navigateBack(): Promise<boolean> {
      clearPendingPathFollow();
      while (state.pathHistory.length > 0) {
        const previous = state.pathHistory.pop();
        if (!previous || previous === state.currentPath) continue;
        if (await loadDirectory(previous, { recordHistory: false })) return true;
      }
      return false;
    }

    function onKeyDown(event: KeyboardEvent): void {
      if (event.key === 'Escape') {
        event.preventDefault();
        if (state.pathEditing) {
          exitPathEditMode(true);
          return;
        }
        if (state.filterQuery) {
          state.filterQuery = '';
          filterEl.value = '';
          state.highlightedIndex = -1;
          renderList();
          return;
        }
        if (!state.loading) close(null);
        return;
      }

      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'l') {
        event.preventDefault();
        enterPathEditMode();
        return;
      }

      const activeTag = (document.activeElement as HTMLElement | null)?.tagName;
      const inInput = activeTag === 'INPUT' || activeTag === 'TEXTAREA';

      if (inInput) {
        return;
      }

      // 1-9 quick provider selection
      if (!event.ctrlKey && !event.metaKey && !event.altKey && /^[1-9]$/.test(event.key)) {
        const defs = getSessionLauncherProviderDefinitions(state.agentControllerInstallations);
        const picked = defs[Number(event.key) - 1];
        if (picked && isProviderSupportedOnTarget(picked.provider, getSelectedTarget())) {
          event.preventDefault();
          state.selectedProvider = picked.provider;
          state.surfaceMode = getRememberedSurfaceMode(picked.provider);
          rememberSessionLauncherProvider(picked.provider);
          renderProvidersAndFooter();
        }
        return;
      }

      const visible = getVisibleEntries();
      if (event.key === 'ArrowDown' && visible.length > 0) {
        event.preventDefault();
        state.highlightedIndex = Math.min(visible.length - 1, state.highlightedIndex + 1);
        renderList();
        listEl.querySelector('.sl-folder-row.highlighted')?.scrollIntoView({ block: 'nearest' });
        return;
      }
      if (event.key === 'ArrowUp' && visible.length > 0) {
        event.preventDefault();
        state.highlightedIndex = Math.max(-1, state.highlightedIndex - 1);
        renderList();
        listEl.querySelector('.sl-folder-row.highlighted')?.scrollIntoView({ block: 'nearest' });
        return;
      }
      const highlightedEntry =
        state.highlightedIndex >= 0 ? visible[state.highlightedIndex] : undefined;
      if (event.key === 'ArrowRight' && highlightedEntry) {
        event.preventDefault();
        void loadDirectory(highlightedEntry.fullPath);
        return;
      }
      if (event.key === 'Backspace' && state.parentPath) {
        event.preventDefault();
        void loadDirectory(state.parentPath);
        return;
      }
      if (event.key === 'Enter') {
        event.preventDefault();
        const highlighted =
          state.highlightedIndex >= 0 ? visible[state.highlightedIndex] : undefined;
        if (highlighted && (event.ctrlKey || event.metaKey)) {
          void launch({ overridePath: highlighted.fullPath });
        } else if (highlighted) {
          void loadDirectory(highlighted.fullPath);
        } else {
          void launch();
        }
      }
    }

    const releaseHubStateSubscription = subscribeHubState(() => {
      renderTargets();
      renderProvidersAndFooter();
    });

    // Event bindings
    providersEl.addEventListener('click', (event) => {
      const target = event.target as HTMLElement | null;
      const modeBtn = target?.closest<HTMLElement>('[data-surface-mode]');
      if (modeBtn) {
        const mode = modeBtn.dataset.surfaceMode as LauncherSurfaceMode;
        state.surfaceMode = mode;
        rememberSurfaceMode(state.selectedProvider, mode);
        renderProvidersAndFooter();
        return;
      }
      const providerBtn = target?.closest<HTMLElement>('[data-select-provider]');
      const provider = providerBtn?.dataset.selectProvider;
      if (provider) {
        state.selectedProvider = provider;
        state.surfaceMode = getRememberedSurfaceMode(provider);
        rememberSessionLauncherProvider(provider);
        renderProvidersAndFooter();
      }
    });

    function loadInstallationsForTarget(target: SessionLauncherTarget): void {
      const targetId = target.id;
      state.providersLoaded = false;
      renderProvidersAndFooter();
      void fetchAgentControllerInstallations(target)
        .then((installations) => {
          if (state.selectedTargetId !== targetId) return;
          if (target.kind === 'local') {
            setCachedInstallations(installations);
          }
          state.agentControllerInstallations = installations;
          state.providersLoaded = true;
          const exists = getSessionLauncherProviderDefinitions(installations).some(
            (def) => def.provider === state.selectedProvider,
          );
          if (!exists) {
            state.selectedProvider = 'terminal';
            rememberSessionLauncherProvider(state.selectedProvider);
          }
          renderProvidersAndFooter();
        })
        .catch(() => {
          if (state.selectedTargetId !== targetId) return;
          state.providersLoaded = true;
          renderProvidersAndFooter();
        });
    }

    targetsEl.addEventListener('click', (event) => {
      const targetId = (event.target as HTMLElement | null)?.closest<HTMLElement>(
        '[data-target-id]',
      )?.dataset.targetId;
      if (!targetId || state.selectedTargetId === targetId) return;
      clearPendingPathFollow();
      state.selectedTargetId = targetId;
      state.pathDirty = false;
      state.pathEditing = false;
      state.pathHistory = [];
      state.currentPath = '';
      state.pathDraft = '';
      state.entries = [];
      state.roots = getCachedTargetRoots(targetId) ?? [];
      renderAll();
      const nextTarget = getSelectedTarget();
      void loadSelectedTargetBrowser(nextTarget);
      loadInstallationsForTarget(nextTarget);
    });

    addressBarEl.addEventListener('click', (event) => {
      const target = event.target as HTMLElement | null;
      const crumb = target?.closest<HTMLElement>('[data-crumb-path]');
      if (crumb?.dataset.crumbPath) {
        clearPendingPathFollow();
        void loadDirectory(crumb.dataset.crumbPath);
        return;
      }
      if (!state.pathEditing && target !== pathEl) {
        enterPathEditMode();
      }
    });

    pathEl.addEventListener('input', () => {
      state.pathDraft = pathEl.value;
      state.pathDirty = true;
      clearPendingPathFollow();
      pathFollowTimer = window.setTimeout(() => {
        pathFollowTimer = null;
        const candidate = state.pathDraft.trim();
        if (candidate && candidate !== state.currentPath) {
          void loadDirectory(candidate, { suppressErrors: true });
        }
      }, 280);
    });

    pathEl.addEventListener('keydown', (event) => {
      if (event.key === 'Enter') {
        event.preventDefault();
        clearPendingPathFollow();
        const candidate = state.pathDraft.trim();
        exitPathEditMode(false);
        if (candidate && candidate !== state.currentPath) {
          void loadDirectory(candidate);
        }
      } else if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        exitPathEditMode(true);
      }
    });

    pathEl.addEventListener('blur', () => {
      const candidate = state.pathDraft.trim();
      exitPathEditMode(false);
      if (candidate && candidate !== state.currentPath) {
        void loadDirectory(candidate, { suppressErrors: true });
      }
    });

    filterEl.addEventListener('input', () => {
      state.filterQuery = filterEl.value;
      state.highlightedIndex = state.filterQuery.trim() ? 0 : -1;
      renderList();
    });

    filterEl.addEventListener('keydown', (event) => {
      if (event.key === 'Enter') {
        event.preventDefault();
        const visible = getVisibleEntries();
        const firstEntry = visible.length === 1 ? visible[0] : undefined;
        const highlighted =
          state.highlightedIndex >= 0 ? visible[state.highlightedIndex] : undefined;
        if (firstEntry) {
          void loadDirectory(firstEntry.fullPath);
        } else if (highlighted) {
          void loadDirectory(highlighted.fullPath);
        } else {
          void launch();
        }
      }
    });

    placesEl.addEventListener('click', (event) => {
      const target = event.target as HTMLElement | null;
      const quickLaunch = target?.closest<HTMLElement>('[data-quick-launch-path]')?.dataset
        .quickLaunchPath;
      if (quickLaunch) {
        event.stopPropagation();
        void launch({ overridePath: quickLaunch });
        return;
      }
      const placePath = target?.closest<HTMLElement>('[data-place-path]')?.dataset.placePath;
      if (placePath) {
        clearPendingPathFollow();
        void loadDirectory(placePath);
      }
    });

    placesEl.addEventListener('dblclick', (event) => {
      const placePath = (event.target as HTMLElement | null)?.closest<HTMLElement>(
        '[data-place-path]',
      )?.dataset.placePath;
      if (placePath) {
        void launch({ overridePath: placePath });
      }
    });

    listEl.addEventListener('click', (event) => {
      const target = event.target as HTMLElement | null;
      const quickLaunch = target?.closest<HTMLElement>('[data-quick-launch-path]')?.dataset
        .quickLaunchPath;
      if (quickLaunch) {
        event.stopPropagation();
        void launch({ overridePath: quickLaunch });
        return;
      }
      const openPath = target?.closest<HTMLElement>('[data-open-path]')?.dataset.openPath;
      if (openPath) {
        clearPendingPathFollow();
        void loadDirectory(openPath);
      }
    });

    bookmarksPaneEl.addEventListener('click', (event) => {
      const target = event.target as HTMLElement | null;
      const deleteBtn = target?.closest<HTMLElement>('[data-delete-bookmark-id]');
      const deleteId = deleteBtn?.dataset.deleteBookmarkId;
      if (deleteId) {
        event.stopPropagation();
        void removeHistoryEntry(deleteId)
          .then(() => {
            state.historyEntries = state.historyEntries.filter((entry) => entry.id !== deleteId);
            setCachedHistoryEntries(state.historyEntries);
            renderPlaces();
          })
          .catch(() => {});
        return;
      }

      const launchBtnEl = target?.closest<HTMLElement>('[data-launch-bookmark-id]');
      const bookmarkId = launchBtnEl?.dataset.launchBookmarkId;
      if (!bookmarkId) return;
      const entry = state.historyEntries.find((candidate) => candidate.id === bookmarkId);
      if (!entry) return;
      close({
        provider: 'terminal',
        launchMode: 'new',
        workingDirectory: entry.workingDirectory || null,
        target: getSelectedTarget(),
        bookmarkEntry: entry,
      });
    });

    launchBtn.addEventListener('click', () => {
      void launch();
    });

    resumeBtn.addEventListener('click', () => {
      const activeDef = getActiveProviderDef();
      if (!activeDef || activeDef.provider === 'terminal') return;
      void (async () => {
        const workingDirectory = await commitCurrentPath();
        if (!workingDirectory) return;
        const resumeEntry = await openProviderResumePicker({
          provider: activeDef.provider,
          workingDirectory,
          initialScope: 'current',
        });
        if (!resumeEntry) return;
        await launch({
          launchMode: 'resume',
          overridePath: resumeEntry.workingDirectory,
          resumeThreadId: resumeEntry.sessionId,
        });
      })();
    });

    overlay.addEventListener('click', (event) => {
      const target = event.target as HTMLElement | null;
      if (target === overlay || target?.closest('[data-role="cancel"]')) {
        if (!state.loading) close(null);
        return;
      }
      const action = target?.closest<HTMLElement>('[data-action]')?.dataset.action;
      if (action === 'back') {
        void navigateBack();
      } else if (action === 'up' && state.parentPath) {
        clearPendingPathFollow();
        void loadDirectory(state.parentPath);
      } else if (action === 'new-folder') {
        void runCreateFolder();
      } else if (action === 'clone-repo') {
        void runCloneRepo();
      }
    });

    // Mount immediately with cached state (0ms interactive open)
    renderAll();
    document.body.appendChild(overlay);
    document.addEventListener('keydown', onKeyDown);
    releaseBackButtonLayer = registerBackButtonLayer(() => {
      if (state.loading) return;
      void (async () => {
        if (!(await navigateBack())) close(null);
      })();
    });

    // Background revalidation (non-blocking)
    void loadSelectedTargetBrowser(getSelectedTarget(), openingPresetPath);
    void refreshHubState().catch(() => {});
    void fetchScopeBoxPeers().then((peers) => {
      scopeBoxPeers = peers;
      renderTargets();
    });
    loadInstallationsForTarget(getSelectedTarget());

    void fetchLauncherHistoryEntries().then((entries) => {
      if (entries.length > 0) {
        setCachedHistoryEntries(entries);
        state.historyEntries = entries;
        renderPlaces();
      }
    });

    void fetchLauncherConversationDirs().then((dirs) => {
      if (dirs.length > 0) {
        setCachedConversationDirs(dirs);
        state.conversationDirs = dirs;
        renderPlaces();
      }
    });
  });
}
/* eslint-enable complexity, max-lines-per-function */
