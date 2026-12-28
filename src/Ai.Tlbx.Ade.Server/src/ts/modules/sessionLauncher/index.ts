import { LauncherRequests } from './launcherRequests';
import { bindPickerActions, collectPickerPlaces, renderPickerPlaces } from '../filePicker';
import { renderPickerFolders } from '../filePickerRows';
import { bindAddressBar } from '../fileAddress';
import { escapeHtml } from '../../utils/dom';
import type { AgentControllerInstallation } from '../../api/types';
import { showTextPrompt } from '../../utils/dialog';
import { $activeSessionId, $serverHostname, $sessionList } from '../../stores';
import { t } from '../i18n';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { getLaunchableHubMachines, refreshHubState, subscribeHubState } from '../hub/runtime';
import type { LaunchEntry } from '../history/historyDropdown';
import { openProviderResumePicker } from '../providerResume';
import { bindLauncherBookmarksPane } from './launcherBookmarks';
import {
  applyLauncherBrowserDefaults,
  commitLauncherPathForAction,
  filterLauncherDirectoryEntries,
} from './launcherInit';
import {
  getCachedConversationDirs,
  getCachedDirectoryListing,
  getCachedHistoryEntries,
  getCachedHomeDefaults,
  getCachedInstallations,
  getCachedTargetRoots,
  getRememberedBookmarkOrder,
  getRememberedLauncherRecentPaths,
  getRememberedShowCloudTargets,
  getRememberedSurfaceMode,
  invalidateCachedDirectoryListing,
  rememberLauncherRecentPath,
  rememberShowCloudTargets,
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
  fetchPeerHistoryEntries,
  fetchScopeBoxPeers,
  fetchTargetRoots,
  fetchWritableDirectory,
  type LauncherDirectoryEntry,
  type LauncherDirectoryListResponse,
  type ScopeBoxPeerInfo,
} from './launcherApi';
import {
  buildBookmarksPaneHtml,
  buildCloudLaunchBarHtml,
  buildLauncherModalShellHtml,
  buildProviderBarHtml,
  formatPrimaryLaunchLabel,
  type LauncherBookmarkItem,
  type LauncherRenderProviderDef,
} from './launcherRender';
import { createAntigravityAgentPicker } from './antigravityAgentPicker';
import {
  fetchOnlineCloudDevices,
  getSidebarCloudDevices,
  type SidebarCloudDevice,
} from '../sidebar/cloudDevicesState';

import {
  buildSessionLauncherTargets,
  getLauncherTargetWarning,
  getRememberedSessionLauncherProvider,
  getSessionLauncherProviderDefinitions,
  isProviderSupportedOnTarget,
  LOCAL_TARGET_ID,
  rememberSessionLauncherProvider,
  type LauncherLaunchMode,
  type LauncherProvider,
  type SessionLauncherSelection,
  type SessionLauncherTarget,
} from './launcherTargets';

export {
  buildSessionLauncherTargets,
  getRememberedSessionLauncherProvider,
  getSessionLauncherProviderDefinitions,
  hasMatchingMajorMinorVersion,
  isProviderSupportedOnTarget,
  rememberSessionLauncherProvider,
  type CloudSessionLauncherTarget,
  type HubSessionLauncherTarget,
  type LauncherLaunchMode,
  type LauncherProvider,
  type LocalSessionLauncherTarget,
  type SessionLauncherSelection,
  type SessionLauncherTarget,
} from './launcherTargets';
export type { LauncherSurfaceMode };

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
  cloudEnvDraft: string;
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

export async function openSessionLauncher(
  preset?: string,
  peerId?: string,
): Promise<SessionLauncherSelection | null> {
  if (activeLauncherPromise) {
    return null;
  }
  activeLauncherPromise = openSessionLauncherInternal(preset, peerId);
  try {
    return await activeLauncherPromise;
  } finally {
    activeLauncherPromise = null;
  }
}

/* eslint-disable complexity, max-lines-per-function -- modal controller coordinates keyboard navigation, async directory loading, and cached places in one closure. */
async function openSessionLauncherInternal(
  preset?: string,
  peerId?: string,
): Promise<SessionLauncherSelection | null> {
  const isInitialCloud = Boolean(peerId?.startsWith('cloud:'));
  const isInitialRemotePeer = Boolean(peerId && !isInitialCloud);
  const initialPeers = isInitialRemotePeer ? await fetchScopeBoxPeers() : [];
  if (isInitialRemotePeer && !initialPeers.some((peer) => peer.nodeId === peerId))
    throw new Error(t('auth.connectionError'));
  const cachedCloudDevices = getSidebarCloudDevices().filter(
    (device) => device.online && device.supportsCreate,
  );
  const initialCloudDevices = isInitialCloud
    ? cachedCloudDevices.some((device) => `cloud:${device.id}` === peerId)
      ? cachedCloudDevices
      : await fetchOnlineCloudDevices()
    : cachedCloudDevices;
  const initialId = isInitialCloud
    ? (peerId ?? LOCAL_TARGET_ID)
    : isInitialRemotePeer
      ? `peer:${peerId}`
      : LOCAL_TARGET_ID;
  return new Promise((resolve) => {
    const overlay = document.createElement('div');
    overlay.className = 'modal-overlay session-launcher-overlay';
    overlay.innerHTML = buildLauncherModalShellHtml();

    const cachedInstallations = isInitialRemotePeer ? null : getCachedInstallations();
    const rememberedProvider = getRememberedSessionLauncherProvider() ?? 'terminal';
    const openingPresetPath =
      preset ?? (isInitialRemotePeer ? undefined : resolveOpeningPresetPath());
    const cacheTargetKey = isInitialCloud ? LOCAL_TARGET_ID : initialId;
    const cachedHome = getCachedHomeDefaults(cacheTargetKey);
    const cachedRoots = getCachedTargetRoots(cacheTargetKey) ?? [];
    const initialCandidatePath =
      openingPresetPath ?? cachedHome?.startPath ?? cachedHome?.homePath ?? '';
    const cachedInitialListing = initialCandidatePath
      ? getCachedDirectoryListing(cacheTargetKey, initialCandidatePath)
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
      targets: buildSessionLauncherTargets(
        getLaunchableHubMachines(),
        initialPeers,
        initialCloudDevices,
      ),
      selectedTargetId: initialId,
      selectedProvider: rememberedProvider,
      surfaceMode: getRememberedSurfaceMode(rememberedProvider),
      agentControllerInstallations: cachedInstallations ?? [],
      cloudEnvDraft: '',
    };

    const requests = new LauncherRequests(state);
    function requireEl(selector: string): HTMLElement {
      const el = overlay.querySelector<HTMLElement>(selector);
      if (!el) throw new Error(`Session launcher element missing: ${selector}`);
      return el;
    }

    const bookmarksPaneEl = requireEl('[data-role="bookmarks-pane"]');
    const targetsEl = requireEl('[data-role="targets"]');
    const cloudToggleBtn = requireEl('[data-role="cloud-toggle"]') as HTMLButtonElement;
    const providersEl = requireEl('[data-role="providers"]');
    const agyAgentPicker = createAntigravityAgentPicker(providersEl);
    const providerHintEl = requireEl('[data-role="provider-hint"]');
    const addressBarEl = requireEl('[data-role="address-bar"]');
    const address = bindAddressBar(
      addressBarEl,
      (path) => {
        clearPendingPathFollow();
        state.pathDraft = path;
        state.pathDirty = true;
        void loadDirectory(path).then((ok) => {
          if (ok && state.pathDraft === state.currentPath) exitPathEditMode(false);
        });
      },
      enterPathEditMode,
    );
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

    let scopeBoxPeers: ScopeBoxPeerInfo[] = initialPeers;
    let cloudDevices: SidebarCloudDevice[] = initialCloudDevices;
    let showCloudTargets = isInitialCloud || getRememberedShowCloudTargets();
    let savedBookmarkOrder: string[] = getRememberedBookmarkOrder();
    const remoteBookmarksByPeer = new Map<string, LaunchEntry[]>();

    function getLocalTargetLabel(): string {
      const hostname = $serverHostname.get().trim();
      return hostname
        ? `${hostname} (${t('sessionLauncher.localHereSuffix')})`
        : t('sessionLauncher.localTargetTitle');
    }

    function collectAllBookmarkItems(): LauncherBookmarkItem[] {
      const localLabel = getLocalTargetLabel();
      const items: LauncherBookmarkItem[] = state.historyEntries.map((entry) => ({
        entry,
        originTargetId: LOCAL_TARGET_ID,
        originLabel: localLabel,
        peerNodeId: null,
      }));
      for (const peer of scopeBoxPeers) {
        const entries = remoteBookmarksByPeer.get(peer.nodeId) ?? [];
        for (const entry of entries) {
          items.push({
            entry,
            originTargetId: `peer:${peer.nodeId}`,
            originLabel: peer.name,
            peerNodeId: peer.nodeId,
          });
        }
      }
      return items;
    }

    function renderTargets(): void {
      const allTargets = buildSessionLauncherTargets(
        getLaunchableHubMachines(),
        scopeBoxPeers,
        cloudDevices,
      );
      const hasCloudTargets = allTargets.some((target) => target.kind === 'cloud');
      cloudToggleBtn.hidden = !hasCloudTargets;
      cloudToggleBtn.classList.toggle('active', showCloudTargets);
      cloudToggleBtn.setAttribute('aria-checked', showCloudTargets ? 'true' : 'false');

      state.targets = showCloudTargets
        ? allTargets
        : allTargets.filter((target) => target.kind !== 'cloud');

      if (!state.targets.some((target) => target.id === state.selectedTargetId)) {
        invalidateTargetRequests();
        state.selectedTargetId = LOCAL_TARGET_ID;
        loadInstallationsForTarget(getSelectedTarget());
        void loadSelectedTargetBrowser(getSelectedTarget());
      }
      const show = state.targets.length > 1 || hasCloudTargets;
      targetsEl.hidden = !show;
      if (!show) {
        targetsEl.innerHTML = '';
        return;
      }
      const localLabel = getLocalTargetLabel();
      targetsEl.innerHTML = state.targets
        .map((target) => {
          const active = state.selectedTargetId === target.id ? ' active' : '';
          if (target.kind === 'cloud') {
            return `<button type="button" class="sl-target-pill sl-target-pill-cloud${active}" data-target-id="${escapeHtml(target.id)}">${escapeHtml(target.cloudDevice.name)}<span class="sl-target-cloud-tag">${escapeHtml(target.cloudDevice.badge)}</span></button>`;
          }
          const label = target.kind === 'local' ? localLabel : target.machineName;
          return `<button type="button" class="sl-target-pill${active}" data-target-id="${escapeHtml(target.id)}">${escapeHtml(label)}</button>`;
        })
        .join('');
    }

    function renderProvidersAndFooter(): void {
      const target = getSelectedTarget();
      if (target.kind === 'cloud') {
        agyAgentPicker.sync({
          provider: '',
          surfaceMode: '',
          workingDirectory: null,
          peerNodeId: null,
        });
        const currentCloudBar = providersEl.querySelector<HTMLElement>('[data-cloud-bar-provider]');
        if (currentCloudBar?.dataset.cloudBarProvider !== target.cloudDevice.id) {
          providersEl.innerHTML = buildCloudLaunchBarHtml({
            device: target.cloudDevice,
            environmentValue: state.cloudEnvDraft,
          });
        }
        providerHintEl.hidden = false;
        const hintKey = target.cloudDevice.agentChatProfile
          ? 'cloudDevices.chatThreadNote'
          : 'cloudDevices.subscriptionNote';
        providerHintEl.textContent = t(hintKey).replace('{cli}', target.cloudDevice.cliName);
        launchBtn.disabled = state.loading;
        launchBtn.textContent = target.cloudDevice.name;
        resumeBtn.hidden = true;
        const displayPath = state.currentPath || state.pathDraft;
        footerPathEl.textContent = displayPath;
        footerPathEl.title = displayPath;
        return;
      }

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
      agyAgentPicker.sync({
        provider: state.selectedProvider,
        surfaceMode: effectiveMode,
        workingDirectory: state.currentPath,
        peerNodeId: target.kind === 'hub' ? target.id : null,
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
      address.setEditing(state.pathEditing);
      if (!state.pathEditing) {
        address.show(state.currentPath || state.pathDraft);
      } else if (pathEl.value !== state.pathDraft) {
        pathEl.value = state.pathDraft;
      }
    }

    function renderPlaces(): void {
      bookmarksPaneEl.innerHTML = buildBookmarksPaneHtml(
        collectAllBookmarkItems(),
        state.selectedTargetId,
        savedBookmarkOrder,
      );
      const target = getSelectedTarget();
      const { recent } = collectPickerPlaces(state.historyEntries, state.conversationDirs);
      renderPickerPlaces(placesEl, {
        recent,
        homePath: state.homePath,
        roots: state.roots,
        currentPath: state.currentPath,
        isLocal: target.kind !== 'hub',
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
      renderPickerFolders(listEl, {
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
      const controller = new AbortController();
      rootsController = controller;
      try {
        const entries = await fetchTargetRoots(target, controller.signal);
        if (controller.signal.aborted || state.selectedTargetId !== target.id) return;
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
      const revision = requests.targetRevision;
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
        if (revision !== requests.targetRevision || state.selectedTargetId !== target.id) return;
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
        if (revision !== requests.targetRevision || state.selectedTargetId !== target.id) return;
        if (!state.currentPath) {
          state.error = error instanceof Error ? error.message : String(error);
          renderStatus();
        }
      }
    }

    function invalidateTargetRequests(): void {
      requests.invalidate();
      rootsController?.abort();
    }

    function close(result: SessionLauncherSelection | null): void {
      invalidateTargetRequests();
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
      if (target.kind === 'cloud') {
        const environmentId = state.cloudEnvDraft.trim();
        const workingDirectory =
          options?.overridePath?.trim() ||
          state.currentPath.trim() ||
          state.pathDraft.trim() ||
          null;
        if (workingDirectory) {
          rememberLauncherRecentPath(workingDirectory);
        }
        if (target.cloudDevice.agentChatProfile) {
          close({
            provider: target.cloudDevice.agentChatProfile,
            launchMode: 'new',
            surfaceMode: 'acp',
            workingDirectory,
            agent: environmentId || null,
            target: { id: LOCAL_TARGET_ID, kind: 'local' },
          });
          return;
        }
        close({
          provider: 'terminal',
          launchMode: 'new',
          surfaceMode: 'tui',
          workingDirectory,
          target,
          cloudLaunch: {
            device: target.cloudDevice,
            environmentId: environmentId || null,
          },
        });
        return;
      }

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
        agent: activeDef.provider === 'antigravity' ? agyAgentPicker.getSelectedAgent() : null,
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
      const revision = requests.targetRevision;
      const parentPath = await commitCurrentPath();
      if (!parentPath || revision !== requests.targetRevision) return;
      const target = getSelectedTarget();
      await requests.clone(
        async (current) => {
          const access = await fetchWritableDirectory(target, parentPath);
          if (!current()) return;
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
          if (!repositoryUrl || !current()) return;
          state.loading = true;
          state.loadingMessage = t('sessionLauncher.cloningRepo');
          renderStatus();
          renderProvidersAndFooter();
          const cloned = await cloneLauncherRepository(target, access.path, repositoryUrl);
          invalidateCachedDirectoryListing(target.id, access.path);
          if (current()) await launch({ overridePath: cloned.path });
        },
        () => {
          renderStatus();
          renderProvidersAndFooter();
        },
      );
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
    providersEl.addEventListener('input', (event) => {
      const input = event.target as HTMLInputElement | null;
      if (!input) return;
      if (input.dataset.cloudInput === 'environment') {
        state.cloudEnvDraft = input.value;
      }
    });

    providersEl.addEventListener('keydown', (event) => {
      if (
        event.key === 'Enter' &&
        (event.target as HTMLElement | null)?.dataset.cloudInput !== undefined
      ) {
        event.preventDefault();
        void launch();
      }
    });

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
      const current = requests.beginInstallations();
      const targetId = target.id;
      state.providersLoaded = false;
      renderProvidersAndFooter();
      void fetchAgentControllerInstallations(target)
        .then((installations) => {
          if (!current() || state.selectedTargetId !== targetId) return;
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
          if (!current() || state.selectedTargetId !== targetId) return;
          state.providersLoaded = true;
          renderProvidersAndFooter();
        });
    }

    cloudToggleBtn.addEventListener('click', () => {
      showCloudTargets = !showCloudTargets;
      rememberShowCloudTargets(showCloudTargets);
      renderTargets();
      renderProvidersAndFooter();
    });

    targetsEl.addEventListener('click', (event) => {
      const targetId = (event.target as HTMLElement | null)?.closest<HTMLElement>(
        '[data-target-id]',
      )?.dataset.targetId;
      if (!targetId || state.selectedTargetId === targetId) return;
      const previousKind = getSelectedTarget().kind;
      clearPendingPathFollow();
      invalidateTargetRequests();
      state.selectedTargetId = targetId;
      const nextTarget = getSelectedTarget();
      const sameLocalFs = previousKind !== 'hub' && nextTarget.kind !== 'hub';
      if (!sameLocalFs) {
        state.pathDirty = false;
        state.pathEditing = false;
        state.pathHistory = [];
        state.currentPath = '';
        state.pathDraft = '';
        state.entries = [];
        state.roots =
          getCachedTargetRoots(nextTarget.kind === 'cloud' ? LOCAL_TARGET_ID : targetId) ?? [];
      }
      renderAll();
      if (!sameLocalFs) {
        void loadSelectedTargetBrowser(nextTarget);
      }
      if (nextTarget.kind !== 'cloud') {
        loadInstallationsForTarget(nextTarget);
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
      if (!state.pathEditing) return;
      clearPendingPathFollow();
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

    for (const host of [placesEl, listEl]) {
      bindPickerActions(
        host,
        (path) => {
          clearPendingPathFollow();
          void loadDirectory(path);
        },
        (path) => {
          void launch({ overridePath: path });
        },
      );
    }

    bindLauncherBookmarksPane({
      bookmarksPaneEl,
      collectAllBookmarkItems,
      getLocalHistoryEntries: () => state.historyEntries,
      setLocalHistoryEntries: (entries) => {
        state.historyEntries = entries;
        setCachedHistoryEntries(entries);
      },
      getScopeBoxPeers: () => scopeBoxPeers,
      remoteBookmarksByPeer,
      onOrderChanged: (orderedKeys) => {
        savedBookmarkOrder = orderedKeys;
      },
      onRenderBookmarks: () => {
        renderPlaces();
      },
      onLaunchBookmark: (item) => {
        close({
          provider: 'terminal',
          launchMode: 'new',
          workingDirectory: item.entry.workingDirectory || null,
          target: getSelectedTarget(),
          bookmarkEntry: item.entry,
          bookmarkPeerNodeId: item.peerNodeId,
          bookmarkPeerName: item.originLabel,
        });
      },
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
    void (isInitialRemotePeer ? Promise.resolve(initialPeers) : fetchScopeBoxPeers()).then(
      (peers) => {
        scopeBoxPeers = peers;
        renderTargets();
        for (const peer of peers) {
          void fetchPeerHistoryEntries(peer.nodeId).then((entries) => {
            if (entries.length > 0) {
              remoteBookmarksByPeer.set(peer.nodeId, entries);
              renderPlaces();
            }
          });
        }
      },
    );
    void fetchOnlineCloudDevices().then((devices) => {
      cloudDevices = devices;
      renderTargets();
      if (getSelectedTarget().kind === 'cloud') {
        renderProvidersAndFooter();
      }
    });
    if (getSelectedTarget().kind !== 'cloud') {
      loadInstallationsForTarget(getSelectedTarget());
    }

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
