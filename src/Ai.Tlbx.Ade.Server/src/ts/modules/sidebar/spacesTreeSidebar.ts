import type { LaunchEntry, Session } from '../../api/types';
import type { SessionSelectionOptions } from '../../sessionActions';
import { patchHistoryEntry, setSessionNotes as apiSetSessionNotes } from '../../api/client';
import { patchPeerHistoryEntry } from '../history';
import { icon } from '../../constants';
import { dom } from '../../state';
import { syncSidebarComputerUse } from './computerUse';
import { syncSessionSwarm } from './sessionSwarm';
import {
  createServerHeader,
  automationSection,
  syncAutomationButtons,
  type SidebarSessionRef,
} from './automationSection';
import {
  $activeSessionId,
  $currentSettings,
  $sessionList,
  $settingsOpen,
  $terminalSizeControls,
  getSession,
  setSession,
} from '../../stores';
import { getHubSidebarSections } from '../hub/runtime';
import { t } from '../i18n';
import { syncMobileTabActionState } from '../sessionTabs/mobileActions';
import { bindPeerMenu, createPeerLogin, patchPeerMenu } from './remotePeerLogin';
import {
  getActiveDesktopForPeer,
  isDesktopWorkspaceVisible,
  onDesktopStateChange,
  patchPeerHeaderDesktopBadge,
  refreshDesktopPeers,
  tryActivatePeerDesktop,
} from './desktop';
import { addProcessStateListener, getForegroundInfo } from '../process';
import { addGitRepoCacheListener } from '../git';
import { reconcileKeyedChildren } from '../../utils/domReconcile';
import {
  createSessionFilterController,
  type SessionFilterControllerElements,
} from './sessionFilterController';
import {
  getSessionActivityTitle,
  pruneHeatSessions,
  registerHeatCanvas,
  unregisterHeatCanvas,
} from './heatIndicator';
import { shouldShowAdHocBookmarkAction } from './spacesTreeSidebarLogic';
import {
  getSessionDisplayInfo,
  getSessionDisplayName as getLegacySessionDisplayName,
} from './sessionList';
import { getSessionHarnessChipLabel } from '../sessionSurface';
import { getSessionControlMode } from './sessionListLogic';
import {
  dockSession,
  isLayoutActive,
  isSessionInLayout,
  undockSession,
} from '../layout/layoutStore';
import { closeSidebar } from './collapse';
import {
  syncSpacesTreeSidebarSessionProcessInfo,
  syncSpacesTreeSidebarSessionProcessInfoElement,
} from './spacesTreeSidebarProcessInfo';
import { syncSidebarSessionStructuralClasses } from './spacesTreeSidebarDisplay';
import {
  buildHierarchicalSessionEntries,
  filterSessionsWithAncestors,
  syncSidebarSessionTreeChrome,
  type HierarchicalSessionEntry,
} from './sessionTree';
import {
  clearSidebarRemotePeerLoading,
  expandSidebarRemotePeer,
  getSidebarLocalServer,
  getSidebarRemotePeers,
  initSidebarRemotePeers,
  isSidebarRemotePeerExpanded,
  isSidebarRemotePeerLoading,
  toggleSidebarRemotePeer,
  type SidebarRemotePeer,
} from './remotePeersState';

export interface SessionListCallbacks {
  onSelect: (sessionId: string, options?: SessionSelectionOptions) => void;
  onDelete: (sessionId: string) => void;
  onRename: (sessionId: string) => void;
  onContextHandoff: (sessionId: string) => void;
  onToggleAgentControl: (sessionId: string) => void;
  onPinToHistory: (sessionId: string) => void;
  onEnableMidtermFeatures?: (sessionId: string) => void;
  onCloseSidebar: () => void;
  onLaunchRecent?: (machineId: string | null, entry: LaunchEntry) => void;
}

interface SidebarSessionNodeOptions {
  reorderScope?: string | null;
}

type SidebarTreeEntry = HierarchicalSessionEntry<SidebarSessionRef>;

type SidebarRootItem =
  | { kind: 'adhoc'; sessions: SidebarSessionRef[] }
  | { kind: 'peer'; peer: SidebarRemotePeer; sessions: SidebarSessionRef[] };

let callbacks: SessionListCallbacks | null = null;
let queuedRenderFrameId: number | null = null;
let revealedRemoteSessionId: string | null = null;
const queuedProcessInfoSessionIds = new Set<string>();
const expandedNotesSessionIds = new Set<string>();
const collapsedParentSessionIds = new Set<string>();
const patchAutomations = automationSection(
  reconcileSidebarSessions,
  renderSessionList,
  () => {
    localSessionsExpanded = true;
  },
  getSearchValue,
);
const pendingNoteSaveTimers = new Map<string, number>();

const SESSION_FILTER_STORAGE_KEY = 'midterm.sidebar.sessionFilter';
const SESSION_NOTES_SAVE_DELAY_MS = 350;
const SESSION_NOTES_MAX_LINES = 5;
const SESSION_NOTES_MAX_CHARS = 600;

export function getSessionDisplayName(session: Session): string {
  return getLegacySessionDisplayName(session);
}

function loadStoredSessionFilter(): string {
  try {
    return (localStorage.getItem(SESSION_FILTER_STORAGE_KEY) ?? '').trim();
  } catch {
    return '';
  }
}

function persistSessionFilter(value: string): void {
  try {
    if (value === '') {
      localStorage.removeItem(SESSION_FILTER_STORAGE_KEY);
    } else {
      localStorage.setItem(SESSION_FILTER_STORAGE_KEY, value);
    }
  } catch {
    // Ignore localStorage failures.
  }
}

function isSidebarSessionFilterEnabled(): boolean {
  return $currentSettings.get()?.showSidebarSessionFilter === true;
}

const sessionFilterController = createSessionFilterController({
  getElements: () =>
    ({
      filterBar: dom.sessionFilterBar,
      filterInput: dom.sessionFilterInput,
      filterClear: dom.sessionFilterClear,
    }) satisfies SessionFilterControllerElements,
  isEnabled: isSidebarSessionFilterEnabled,
  areSettingsLoaded: () => $currentSettings.get() !== null,
  loadStoredFilter: loadStoredSessionFilter,
  persistFilter: persistSessionFilter,
  render: () => {
    renderSessionList();
    updateEmptyState();
  },
  translate: t,
});

export function initializeSessionList(): void {
  addProcessStateListener(queueSidebarSessionProcessInfoUpdate);
  addGitRepoCacheListener(queueSidebarSessionProcessInfoUpdate);
  sessionFilterController.initialize();
  syncSearchControls();
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') {
      closeMobileSessionActionMenu();
    }
  });
  window.addEventListener('resize', closeMobileSessionActionMenu);
  window.addEventListener('orientationchange', closeMobileSessionActionMenu);
  $terminalSizeControls.subscribe(renderSessionList);
  initSidebarRemotePeers(() => {
    refreshDesktopPeers();
    syncMobileTabActionState();
    renderSessionList();
  });
  onDesktopStateChange(renderSessionList);
}

export function setSessionListCallbacks(nextCallbacks: SessionListCallbacks): void {
  callbacks = nextCallbacks;
}

export function applySessionFilterSettingChange(): void {
  sessionFilterController.applySettingChange();
  syncSearchControls();
}

export function isSessionFilterActive(): boolean {
  return sessionFilterController.isActive();
}

export function renderSessionList(): void {
  if (!dom.sessionList) {
    return;
  }

  renderSidebarTree();
}

export function updateEmptyState(): void {
  if (!dom.emptyState) {
    return;
  }

  if ($settingsOpen.get() || isDesktopWorkspaceVisible()) {
    dom.emptyState.classList.add('hidden');
    return;
  }

  const hasSessions = getAllSidebarSessions().length > 0;
  dom.emptyState.classList.toggle('hidden', hasSessions);
}

export function updateMobileTitle(): void {
  if (!dom.mobileTitle) {
    return;
  }

  const activeSessionId = $activeSessionId.get();
  const activeSession = getAllSidebarSessions().find(
    (entry) => entry.id === activeSessionId,
  )?.session;
  dom.mobileTitle.textContent = activeSession ? getSessionDisplayName(activeSession) : 'tlbx';
}

function renderSidebarTree(): void {
  if (!dom.sessionList) {
    return;
  }

  const host = dom.sessionList;
  host.className = 'session-list spaces-sidebar-tree';
  pruneHeatSessions(getAllSidebarSessions().map((entry) => entry.id));
  reconcileKeyedChildren(host, getSidebarRootItems(), {
    key: getSidebarRootItemKey,
    create: createSidebarRootNode,
    patch: patchSidebarRootNode,
    destroy: destroySidebarTreeNode,
  });

  syncSidebarComputerUse(host, getAllSidebarSessions);
  const openMenuItem = host.querySelector<HTMLElement>('.session-item.menu-open');
  if (openMenuItem) {
    queueSessionActionMenuPosition(openMenuItem);
  }
}

function getSidebarRootItems(): SidebarRootItem[] {
  const items: SidebarRootItem[] = [];
  const visibleSessions = getVisibleSessions();
  const localSessions = visibleSessions.filter((entry) => !entry.session.originPeerNodeId);
  if (localSessions.length > 0 || getActiveDesktopForPeer('') !== null) {
    items.push({ kind: 'adhoc', sessions: localSessions });
  }

  const remoteByPeer = new Map<string, SidebarSessionRef[]>();
  const activeId = $activeSessionId.get();
  if (activeId !== revealedRemoteSessionId) revealedRemoteSessionId = null;
  for (const entry of visibleSessions) {
    const peerId = entry.session.originPeerNodeId;
    if (!peerId) continue;
    clearSidebarRemotePeerLoading(peerId);
    if (entry.id === activeId && revealedRemoteSessionId !== activeId) {
      // Reveal a newly selected session once, then respect a manual collapse.
      revealedRemoteSessionId = activeId;
      expandSidebarRemotePeer(peerId);
    }
    const list = remoteByPeer.get(peerId) ?? [];
    list.push(entry);
    remoteByPeer.set(peerId, list);
  }

  for (const peer of getSidebarRemotePeers()) {
    const peerSessions = remoteByPeer.get(peer.nodeId) ?? [];
    items.push({ kind: 'peer', peer, sessions: peerSessions });
  }

  return items;
}

function getSidebarRootItemKey(item: SidebarRootItem): string {
  if (item.kind === 'adhoc') return 'adhoc';
  return `peer:${item.peer.nodeId}`;
}

function getSessionKey(entry: SidebarSessionRef): string {
  return `session:${entry.id}`;
}

function createSidebarRootNode(item: SidebarRootItem): HTMLElement {
  if (item.kind === 'adhoc') return createAdHocSection();
  return createRemotePeerCategorySection(item.peer.nodeId);
}

function patchSidebarRootNode(node: HTMLElement, item: SidebarRootItem): void {
  if (item.kind === 'adhoc') {
    patchAdHocSection(node, item.sessions);
    return;
  }
  patchRemotePeerCategorySection(node, item.peer, item.sessions);
}

function createRemotePeerCategorySection(nodeId: string): HTMLElement {
  const wrapper = document.createElement('section');
  wrapper.className = 'sidebar-peer-category session-group session-group-flat';
  wrapper.dataset.peerNodeId = nodeId;

  const header = createServerHeader(wrapper);
  bindPeerMenu(header, nodeId);
  header.addEventListener('click', () => {
    const id = wrapper.dataset.peerNodeId ?? '';
    if (tryActivatePeerDesktop(id)) {
      callbacks?.onCloseSidebar();
      return;
    }
    if (id) toggleSidebarRemotePeer(id);
  });

  const list = document.createElement('div');
  list.className = 'sidebar-peer-sessions session-group-items';
  wrapper.appendChild(list);

  const status = document.createElement('div');
  status.className = 'sidebar-peer-status';
  status.hidden = true;
  wrapper.appendChild(status);

  return wrapper;
}

function patchRemotePeerCategorySection(
  wrapper: HTMLElement,
  peer: SidebarRemotePeer,
  sessions: SidebarSessionRef[],
): void {
  wrapper.dataset.peerNodeId = peer.nodeId;
  const expanded = isSidebarRemotePeerExpanded(peer.nodeId);
  const regular = patchAutomations(wrapper, peer.nodeId, sessions, expanded && !peer.requiresLogin);
  const hasVisibleSessions = expanded && !peer.requiresLogin && regular.length > 0;
  wrapper.classList.toggle('expanded', expanded);
  wrapper.classList.toggle('offline', !peer.online);
  wrapper.classList.toggle('is-empty', !hasVisibleSessions);

  patchRemotePeerHeader(wrapper, peer, expanded);

  const list = wrapper.querySelector<HTMLElement>('.sidebar-peer-sessions');
  if (list) {
    list.hidden = !hasVisibleSessions;
    reconcileSidebarSessions(list, hasVisibleSessions ? regular : [], {
      reorderScope: null,
    });
  }

  patchRemotePeerStatus(wrapper, peer, expanded, sessions.length);
}

function patchRemotePeerHeader(
  wrapper: HTMLElement,
  peer: SidebarRemotePeer,
  expanded: boolean,
): void {
  const header = wrapper.querySelector<HTMLButtonElement>('.sidebar-peer-header');
  if (header) {
    header.setAttribute('aria-expanded', expanded ? 'true' : 'false');
    patchPeerMenu(header, peer);
    patchPeerHeaderDesktopBadge(header, peer.nodeId);
    const activeDesktop = getActiveDesktopForPeer(peer.nodeId);
    const osSuffix = peer.os ? ` (${peer.os})` : '';
    const actionHint =
      activeDesktop && !activeDesktop.visible
        ? `Click to focus ${activeDesktop.protocol.toUpperCase()} session`
        : expanded
          ? 'Click to collapse'
          : 'Click to show remote sessions';
    header.title = peer.online
      ? `${peer.name}${osSuffix} · ${actionHint}`
      : `${peer.name} (offline)`;
  }

  wrapper.querySelector<HTMLElement>('.sidebar-peer-dot')?.classList.toggle('online', peer.online);
  setElementTextIfChanged(wrapper.querySelector<HTMLElement>('.sidebar-peer-name'), peer.name);

  setElementTextIfChanged(
    wrapper.querySelector<HTMLElement>('.sidebar-peer-meta'),
    [peer.os, peer.online ? '' : 'offline'].filter(Boolean).join(' · '),
  );
}

function patchRemotePeerStatus(
  wrapper: HTMLElement,
  peer: SidebarRemotePeer,
  expanded: boolean,
  sessionCount: number,
): void {
  const statusEl = wrapper.querySelector<HTMLElement>('.sidebar-peer-status');
  if (!statusEl) return;

  if (expanded && peer.online && peer.requiresLogin) {
    statusEl.hidden = false;
    // Keep an in-progress password across background sidebar refreshes.
    if (!statusEl.querySelector('form')) statusEl.replaceChildren(createPeerLogin(peer));
    return;
  }
  if (statusEl.querySelector('form')) statusEl.replaceChildren();

  if (!expanded || sessionCount > 0) {
    statusEl.hidden = true;
    return;
  }

  statusEl.hidden = false;
  if (!peer.online) {
    statusEl.textContent = 'Offline';
  } else if (isSidebarRemotePeerLoading(peer.nodeId) || peer.sessionCount > 0) {
    statusEl.textContent = 'Connecting…';
  } else {
    statusEl.textContent = 'No open sessions';
  }
}

function setElementTextIfChanged(el: HTMLElement | null, text: string): void {
  if (el && el.textContent !== text) el.textContent = text;
}

function getAllSidebarSessions(): SidebarSessionRef[] {
  const localSessions = $sessionList.get().map((session) => ({
    id: session.id,
    machineId: null,
    session,
  }));
  const remoteSessions = getHubSidebarSections().flatMap((machine) =>
    machine.sessions.map((session) => ({
      id: session.id,
      machineId: machine.machine.machine.id,
      session,
    })),
  );
  return [...localSessions, ...remoteSessions];
}

function getVisibleSessions(): SidebarSessionRef[] {
  const all = getAllSidebarSessions();
  return getSearchValue() === ''
    ? all
    : filterSessionsWithAncestors(all, matchesSidebarSessionSearch);
}

function toggleParentSessionChildren(parentSessionId: string): void {
  if (collapsedParentSessionIds.has(parentSessionId))
    collapsedParentSessionIds.delete(parentSessionId);
  else collapsedParentSessionIds.add(parentSessionId);
  renderSessionList();
}

function createSidebarSessionNode(
  tree: SidebarTreeEntry,
  options: SidebarSessionNodeOptions = {},
): HTMLElement {
  const { entry } = tree;
  const reorderScope = normalizeSidebarReorderScope(options.reorderScope);
  const isReorderable = canReorderSidebarSession(entry, reorderScope);
  const item = document.createElement('div');
  configureSidebarSessionNode(item, entry, reorderScope, isReorderable);
  item.addEventListener('click', (event) => {
    callbacks?.onSelect(entry.id, { userInitiated: event.isTrusted, returnToPrimary: true });
    callbacks?.onCloseSidebar();
  });

  const heatIndicator = document.createElement('div');
  heatIndicator.className = 'heat-canvas';
  item.addEventListener('pointerenter', () => {
    item.title = getSessionActivityTitle(entry.id);
  });
  registerHeatCanvas(entry.id, heatIndicator);
  item.appendChild(heatIndicator);

  const info = document.createElement('div');
  info.className = 'session-info';

  const titleRow = document.createElement('div');
  titleRow.className = 'session-title-row';

  const primaryTitle = getSidebarPrimaryTitle(entry.session);
  const title = document.createElement('div');
  title.className = 'session-title';
  title.textContent = primaryTitle;
  title.title = primaryTitle;
  titleRow.appendChild(title);

  syncTerminalSizeControlIndicator(titleRow, entry);

  const harnessChip = document.createElement('span');
  harnessChip.className = 'session-harness-chip';
  harnessChip.textContent = getSessionHarnessChipLabel(entry.session);
  titleRow.appendChild(harnessChip);

  info.appendChild(titleRow);

  const processInfo = document.createElement('div');
  processInfo.className = 'session-process-info';
  if (!tree.isCompactChild) {
    syncSpacesTreeSidebarSessionProcessInfoElement(processInfo, entry);
  }
  info.appendChild(processInfo);

  info.appendChild(createSessionNotesPane(entry));

  item.appendChild(info);
  item.appendChild(createSidebarSessionActions(entry, tree.isCompactChild));
  item.appendChild(createSidebarSessionMenuButton(item, entry));
  syncAutomationButtons(item, entry);
  syncSidebarSessionTreeChrome(item, tree, toggleParentSessionChildren);
  syncFoldAction(item, entry);
  syncSessionSwarm(item, entry.session.supervisor?.swarm);
  return item;
}

function patchSidebarSessionNode(
  item: HTMLElement,
  tree: SidebarTreeEntry,
  options: SidebarSessionNodeOptions = {},
): void {
  const { entry } = tree;
  const reorderScope = normalizeSidebarReorderScope(options.reorderScope);
  configureSidebarSessionNode(
    item,
    entry,
    reorderScope,
    canReorderSidebarSession(entry, reorderScope),
  );
  syncSidebarSessionItemDisplayText(item, entry.session);

  const titleRow = item.querySelector<HTMLElement>('.session-title-row');
  if (titleRow) {
    syncTerminalSizeControlIndicator(titleRow, entry);
  }

  const processInfo = item.querySelector<HTMLElement>('.session-process-info');
  if (processInfo && !tree.isCompactChild) {
    syncSpacesTreeSidebarSessionProcessInfoElement(processInfo, entry);
  }

  let notesPane = item.querySelector<HTMLDivElement>('.session-notes-pane');
  const info = item.querySelector<HTMLElement>('.session-info');
  if (!notesPane && info) {
    notesPane = createSessionNotesPane(entry);
    info.appendChild(notesPane);
  }
  if (notesPane) syncSessionNotesPane(notesPane, entry);

  const actions = item.querySelector<HTMLDivElement>('.session-actions');
  if (actions) {
    patchSidebarSessionActions(actions, entry, tree.isCompactChild);
  }
  syncAutomationButtons(item, entry);
  syncSidebarSessionTreeChrome(item, tree, toggleParentSessionChildren);
  syncFoldAction(item, entry);
  syncSessionSwarm(item, entry.session.supervisor?.swarm);
}

// Desktop docking uses drag and drop. On a divided touch screen offer the
// same two-terminal layout without turning a reorder gesture into a split.
function foldAction(entry: SidebarSessionRef): 'dock' | 'undock' | null {
  const layout = dom.app?.dataset.foldLayout;
  if (!layout || !canDockSidebarSession(entry) || entry.session.appServerControlOnly) return null;
  if (isSessionInLayout(entry.id)) return layout.endsWith('-split') ? 'undock' : null;
  if (isLayoutActive() || !['book', 'flat', 'laptop'].includes(layout)) return null;
  const active = $activeSessionId.get();
  const current = active && getSession(active);
  return current && active !== entry.id && !current.appServerControlOnly ? 'dock' : null;
}

function syncFoldAction(item: HTMLElement, entry: SidebarSessionRef): void {
  if (!document.documentElement.dataset.tlbxFoldKeys) return;
  const action = foldAction(entry);
  const old = item.querySelector<HTMLButtonElement>('.session-fold-action');
  if (!action) {
    old?.remove();
    return;
  }
  const title = t(action === 'dock' ? 'session.openInSplit' : 'session.removeFromLayout');
  if (old?.title === title) return;
  old?.remove();
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'session-fold-action';
  button.title = title;
  button.setAttribute('aria-label', title);
  button.innerHTML =
    action === 'undock'
      ? icon('undock')
      : '<svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="3"/><path d="M12 4v16"/></svg>';
  button.addEventListener('click', (event) => {
    event.stopPropagation();
    if (foldAction(entry) !== action) return;
    const active = $activeSessionId.get();
    if (!active) return;
    closeSidebar();
    if (action === 'undock') undockSession(entry.id);
    else dockSession(active, entry.id, 'right');
  });
  item.appendChild(button);
}

export function syncSidebarSessionProcessInfo(sessionId: string): boolean {
  const host = dom.sessionList;
  if (!host) {
    return false;
  }

  return syncSpacesTreeSidebarSessionProcessInfo(host, getAllSidebarSessions(), sessionId);
}

function reconcileSidebarSessions(
  container: HTMLElement,
  sessions: SidebarSessionRef[],
  options: SidebarSessionNodeOptions = {},
): void {
  const treeEntries = buildHierarchicalSessionEntries(
    sessions,
    collapsedParentSessionIds,
    $activeSessionId.get(),
    getSearchValue() !== '',
  );
  reconcileKeyedChildren(container, treeEntries, {
    key: (tree) => getSessionKey(tree.entry),
    create: (tree) => createSidebarSessionNode(tree, options),
    patch: (item, tree) => {
      patchSidebarSessionNode(item, tree, options);
    },
    destroy: destroySidebarSessionNode,
  });
}

function destroySidebarSessionNode(item: HTMLElement): void {
  if (item.classList.contains('menu-open')) {
    closeMobileSessionActionMenu();
  }
  const sessionId = item.dataset.sessionId;
  if (sessionId) {
    unregisterHeatCanvas(sessionId);
  }
}

function destroySidebarTreeNode(element: HTMLElement): void {
  if (element.matches('.session-item[data-session-id]')) {
    destroySidebarSessionNode(element);
  }
  element.querySelectorAll<HTMLElement>('.session-item[data-session-id]').forEach((item) => {
    destroySidebarSessionNode(item);
  });
}

function getSidebarPrimaryTitle(session: Session): string {
  const topic = session.topic?.trim();
  if (topic) return topic;
  const bgTask = session.isBackground ? session.backgroundTask?.trim() : '';
  if (bgTask) return bgTask;
  return getSessionDisplayInfo(session).primary;
}

function syncSidebarSessionItemDisplayText(item: HTMLElement, session: Session): boolean {
  const title = item.querySelector<HTMLElement>('.session-title');
  const titleRow = item.querySelector<HTMLElement>('.session-title-row');
  if (!title || !titleRow) {
    return false;
  }

  let chip = titleRow.querySelector<HTMLElement>('.session-harness-chip');
  const chipLabel = getSessionHarnessChipLabel(session);
  if (!chip) {
    chip = document.createElement('span');
    chip.className = 'session-harness-chip';
    titleRow.appendChild(chip);
  } else if (chip !== titleRow.lastElementChild) {
    titleRow.appendChild(chip);
  }
  if (chip.textContent !== chipLabel) {
    chip.textContent = chipLabel;
  }

  const primaryTitle = getSidebarPrimaryTitle(session);
  if (title.textContent !== primaryTitle) {
    title.textContent = primaryTitle;
  }
  if (title.title !== primaryTitle) {
    title.title = primaryTitle;
  }

  item.querySelector<HTMLElement>('.session-subtitle')?.remove();
  item.querySelector<HTMLElement>('.session-topic')?.remove();

  return true;
}

function syncTerminalSizeControlIndicator(titleRow: HTMLElement, entry: SidebarSessionRef): void {
  let indicator = titleRow.querySelector<HTMLElement>('.session-size-control-indicator');
  const status = $terminalSizeControls.get()[entry.id];

  if (!status || entry.session.appServerControlOnly) {
    indicator?.remove();
    return;
  }

  if (!indicator) {
    indicator = document.createElement('span');
    indicator.className = 'session-size-control-indicator';
    indicator.setAttribute('role', 'img');
    const chip = titleRow.querySelector<HTMLElement>('.session-harness-chip');
    titleRow.insertBefore(indicator, chip);
  }

  const label = status.isOwner
    ? t('terminal.sizeControlledHere')
    : status.hasOwner
      ? t('terminal.sizeControlledElsewhere')
      : t('terminal.sizeControlUnassigned');
  indicator.className = `session-size-control-indicator ${status.isOwner ? 'owned' : 'remote'}`;
  indicator.title = label;
  indicator.setAttribute('aria-label', label);
}

function configureSidebarSessionNode(
  item: HTMLElement,
  entry: SidebarSessionRef,
  reorderScope: string,
  isReorderable: boolean,
): void {
  const isChild = !!entry.session.parentSessionId;
  syncSidebarSessionStructuralClasses(item, {
    active: entry.id === $activeSessionId.get(),
    reorderable: isReorderable,
    child: isChild,
    inLayout: isSessionInLayout(entry.id),
  });

  if (isChild) {
    item.dataset.parentId = entry.session.parentSessionId ?? '';
  } else {
    delete item.dataset.parentId;
  }
  item.dataset.sessionId = entry.id;
  item.dataset.controlMode = getSessionControlMode(entry.session);
  if (reorderScope) {
    item.dataset.reorderScope = reorderScope;
  } else {
    delete item.dataset.reorderScope;
  }
  item.setAttribute('aria-current', entry.id === $activeSessionId.get() ? 'true' : 'false');
  item.draggable = isReorderable || canDockSidebarSession(entry);
}

function normalizeSidebarReorderScope(value: string | null | undefined): string {
  return value?.trim() || '';
}

function canReorderSidebarSession(entry: SidebarSessionRef, reorderScope: string): boolean {
  return reorderScope !== '' && !entry.session.parentSessionId && getSearchValue() === '';
}

function canDockSidebarSession(entry: SidebarSessionRef): boolean {
  return entry.machineId === null && !entry.session.parentSessionId && getSearchValue() === '';
}

function createSidebarSessionActions(entry: SidebarSessionRef, closeOnly = false): HTMLDivElement {
  const actions = document.createElement('div');
  actions.className = 'session-actions';
  actions.setAttribute('role', 'menu');
  // Capture phase: action buttons stopPropagation, but clicking any of them
  // must still dismiss the session action popover menu.
  actions.addEventListener(
    'click',
    (event) => {
      if ((event.target as HTMLElement | null)?.closest('button')) {
        closeMobileSessionActionMenu();
      }
    },
    true,
  );
  patchSidebarSessionActions(actions, entry, closeOnly);
  return actions;
}

function getSidebarSessionActionsSignature(entry: SidebarSessionRef, closeOnly = false): string {
  if (closeOnly) {
    return [entry.id, 'close-only', t('session.close')].join('\u001f');
  }
  return [
    entry.id,
    entry.session.bookmarkId ?? '',
    shouldShowAdHocBookmarkAction(
      entry.session,
      entry.machineId,
      $currentSettings.get()?.showBookmarks !== false,
      $currentSettings.get()?.allowAdHocSessionBookmarks === true,
    ),
    isSessionNotesExpanded(entry.id),
    !!normalizeSessionNotes(entry.session.notes),
    t('session.pinToQuickLaunch'),
    t('session.notes'),
    t(isSessionNotesExpanded(entry.id) ? 'session.collapseNotes' : 'session.expandNotes'),
    isSessionInLayout(entry.id),
    t('session.removeFromLayout'),
    t('contextHandoff.title'),
    t('session.rename'),
    t('session.close'),
  ].join('\u001f');
}

function patchSidebarSessionActions(
  actions: HTMLDivElement,
  entry: SidebarSessionRef,
  closeOnly = false,
): void {
  actions.id = `session-actions-${entry.id}`;
  actions.className = 'session-actions';
  actions.setAttribute('role', 'menu');

  const signature = getSidebarSessionActionsSignature(entry, closeOnly);
  if (actions.dataset.actionsSignature === signature) {
    return;
  }

  actions.dataset.actionsSignature = signature;
  actions.replaceChildren();

  const closeButton = document.createElement('button');
  closeButton.className = 'session-close';
  closeButton.setAttribute('role', 'menuitem');
  closeButton.title = t('session.close');
  closeButton.setAttribute('aria-label', t('session.close'));
  closeButton.innerHTML = `
    <span class="session-action-icon">${icon('close')}</span>
    <span class="session-action-label">${escapeHtml(t('session.close'))}</span>
  `;
  closeButton.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    callbacks?.onDelete(entry.id);
  });
  actions.appendChild(closeButton);

  if (closeOnly) {
    return;
  }

  const divider = document.createElement('div');
  divider.className = 'session-actions-divider';
  divider.setAttribute('role', 'separator');
  actions.appendChild(divider);

  if (
    shouldShowAdHocBookmarkAction(
      entry.session,
      entry.machineId,
      $currentSettings.get()?.showBookmarks !== false,
      $currentSettings.get()?.allowAdHocSessionBookmarks === true,
    )
  ) {
    const pinButton = document.createElement('button');
    pinButton.className = `session-pin${entry.session.bookmarkId ? ' pinned' : ''}`;
    pinButton.setAttribute('role', 'menuitem');
    pinButton.setAttribute('aria-pressed', entry.session.bookmarkId ? 'true' : 'false');
    pinButton.title = t('session.pinToQuickLaunch');
    pinButton.setAttribute('aria-label', t('session.pinToQuickLaunch'));
    pinButton.innerHTML = `
      <span class="session-action-icon">${entry.session.bookmarkId ? '★' : '☆'}</span>
      <span class="session-action-label">${escapeHtml(t('session.pinToQuickLaunch'))}</span>
    `;
    pinButton.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      callbacks?.onPinToHistory(entry.id);
    });
    actions.appendChild(pinButton);
  }

  if (entry.machineId === null && isSessionInLayout(entry.id)) {
    const undockButton = document.createElement('button');
    undockButton.className = 'session-undock';
    undockButton.setAttribute('role', 'menuitem');
    undockButton.title = t('session.removeFromLayout');
    undockButton.setAttribute('aria-label', t('session.removeFromLayout'));
    undockButton.innerHTML = `
      <span class="session-action-icon">${icon('undock')}</span>
      <span class="session-action-label">${escapeHtml(t('session.removeFromLayout'))}</span>
    `;
    undockButton.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      undockSession(entry.id);
    });
    actions.appendChild(undockButton);
  }

  appendContextHandoffAction(actions, entry);

  const renameButton = document.createElement('button');
  renameButton.className = 'session-rename';
  renameButton.setAttribute('role', 'menuitem');
  renameButton.title = t('session.rename');
  renameButton.setAttribute('aria-label', t('session.rename'));
  renameButton.innerHTML = `
    <span class="session-action-icon">${icon('rename')}</span>
    <span class="session-action-label">${escapeHtml(t('session.rename'))}</span>
  `;
  renameButton.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    callbacks?.onRename(entry.id);
  });
  actions.appendChild(renameButton);
}

function appendContextHandoffAction(actions: HTMLElement, entry: SidebarSessionRef): void {
  if (entry.machineId !== null) return;
  const handoffButton = document.createElement('button');
  handoffButton.className = 'session-context-handoff';
  handoffButton.setAttribute('role', 'menuitem');
  handoffButton.title = t('contextHandoff.title');
  handoffButton.setAttribute('aria-label', handoffButton.title);
  handoffButton.innerHTML = `
    <span class="session-action-icon text-icon" aria-hidden="true">⇢</span>
    <span class="session-action-label">${escapeHtml(handoffButton.title)}</span>
  `;
  handoffButton.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    callbacks?.onContextHandoff(entry.id);
  });
  actions.appendChild(handoffButton);
}

// =============================================================================
// Session Action Menu (Desktop hover hamburger + Mobile touch menu)
// =============================================================================

let sessionActionBackdrop: HTMLDivElement | null = null;
let sessionActionPositionFrameId: number | null = null;

/**
 * Close any open session action menus.
 */
export function closeMobileSessionActionMenu(): void {
  if (sessionActionPositionFrameId !== null) {
    window.cancelAnimationFrame(sessionActionPositionFrameId);
    sessionActionPositionFrameId = null;
  }

  document.querySelectorAll<HTMLElement>('.session-item.menu-open').forEach((el) => {
    el.classList.remove('menu-open');
    el.classList.remove('menu-open-up');

    const actions = el.querySelector<HTMLElement>('.session-actions');
    if (actions) {
      if (actions.matches(':popover-open')) {
        actions.hidePopover();
      }
      actions.removeAttribute('popover');
      actions.style.removeProperty('left');
      actions.style.removeProperty('top');
      actions.style.removeProperty('max-height');
    }

    const menuBtn = el.querySelector<HTMLButtonElement>('.session-menu-btn');
    menuBtn?.setAttribute('aria-expanded', 'false');
  });
  if (sessionActionBackdrop) {
    sessionActionBackdrop.remove();
    sessionActionBackdrop = null;
  }
}

function queueSessionActionMenuPosition(item: HTMLElement): void {
  if (sessionActionPositionFrameId !== null) {
    window.cancelAnimationFrame(sessionActionPositionFrameId);
  }

  sessionActionPositionFrameId = window.requestAnimationFrame(() => {
    sessionActionPositionFrameId = null;
    if (item.isConnected && item.classList.contains('menu-open')) {
      positionSessionActionMenu(item);
    }
  });
}

function showSessionActionBackdrop(): void {
  if (sessionActionBackdrop) return;
  sessionActionBackdrop = document.createElement('div');
  sessionActionBackdrop.className = 'session-action-backdrop';
  sessionActionBackdrop.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    closeMobileSessionActionMenu();
  });
  document.body.appendChild(sessionActionBackdrop);
}

/**
 * Position the action dropdown next to its hamburger trigger while keeping it on-screen.
 */
function positionSessionActionMenu(item: HTMLElement): void {
  const actions = item.querySelector<HTMLElement>('.session-actions');
  const menuBtn = item.querySelector<HTMLElement>('.session-menu-btn');
  if (!actions || !menuBtn) {
    return;
  }

  const viewportPadding = 12;
  const gap = 6;
  const triggerRect = menuBtn.getBoundingClientRect();

  item.classList.remove('menu-open-up');
  actions.style.removeProperty('max-height');

  const initialRect = actions.getBoundingClientRect();
  const availableBelow = window.innerHeight - triggerRect.bottom - viewportPadding - gap;
  const availableAbove = triggerRect.top - viewportPadding - gap;
  const openUp =
    availableBelow < Math.min(initialRect.height, 220) && availableAbove > availableBelow;

  item.classList.toggle('menu-open-up', openUp);

  const heightBudget = Math.max(
    96,
    Math.min(openUp ? availableAbove : availableBelow, window.innerHeight - viewportPadding * 2),
  );
  actions.style.maxHeight = `${heightBudget}px`;

  const menuRect = actions.getBoundingClientRect();
  const menuHeight = Math.min(menuRect.height, heightBudget);
  const menuWidth = menuRect.width;

  let left = triggerRect.right - menuWidth;
  left = Math.max(viewportPadding, Math.min(left, window.innerWidth - viewportPadding - menuWidth));

  let top = triggerRect.bottom + gap;
  if (openUp) {
    top = Math.max(viewportPadding, triggerRect.top - menuHeight - gap);
  } else {
    top = Math.min(top, window.innerHeight - viewportPadding - menuHeight);
  }

  actions.style.left = `${left}px`;
  actions.style.top = `${top}px`;
}

function createSidebarSessionMenuButton(
  item: HTMLElement,
  entry: SidebarSessionRef,
): HTMLButtonElement {
  const menuBtn = document.createElement('button');
  menuBtn.type = 'button';
  menuBtn.className = 'session-menu-btn';
  menuBtn.innerHTML = icon('menu');
  menuBtn.title = t('session.actions');
  menuBtn.setAttribute('aria-label', t('session.actions'));
  menuBtn.setAttribute('aria-haspopup', 'menu');
  menuBtn.setAttribute('aria-controls', `session-actions-${entry.id}`);
  menuBtn.setAttribute('aria-expanded', 'false');
  menuBtn.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();

    const isOpen = item.classList.contains('menu-open');
    closeMobileSessionActionMenu();
    if (!isOpen) {
      const actions = item.querySelector<HTMLElement>('.session-actions');
      if (!actions) return;

      item.classList.add('menu-open');
      menuBtn.setAttribute('aria-expanded', 'true');
      // Escape the sidebar's stacking context and clipping without moving the keyed DOM node.
      actions.popover = 'manual';
      actions.showPopover();
      showSessionActionBackdrop();
      queueSessionActionMenuPosition(item);
    }
  });
  return menuBtn;
}

function createSessionNotesPane(entry: SidebarSessionRef): HTMLDivElement {
  const pane = document.createElement('div');
  pane.className = 'session-notes-pane';
  const textarea = document.createElement('textarea');
  textarea.className = 'session-notes-input';
  textarea.rows = 1;
  textarea.spellcheck = true;
  textarea.placeholder = t('session.notesPlaceholder');
  textarea.setAttribute('aria-label', t('session.notes'));
  const stopRowInteraction = (event: Event) => {
    event.stopPropagation();
  };
  textarea.addEventListener('pointerdown', stopRowInteraction);
  textarea.addEventListener('mousedown', stopRowInteraction);
  textarea.addEventListener('touchstart', stopRowInteraction);
  textarea.addEventListener('click', stopRowInteraction);
  textarea.addEventListener('dblclick', stopRowInteraction);
  textarea.addEventListener('pointerdown', (event) => {
    if (event.isTrusted && event.button === 0) {
      callbacks?.onSelect(entry.id, {
        closeSettingsPanel: false,
        focusTerminal: false,
        userInitiated: true,
      });
    }
  });
  textarea.addEventListener('focus', () => {
    callbacks?.onSelect(entry.id, { closeSettingsPanel: false, focusTerminal: false });
  });
  textarea.addEventListener('keydown', (event) => {
    event.stopPropagation();
  });
  textarea.addEventListener('input', () => {
    const draft = constrainSessionNotesDraft(textarea.value);
    if (textarea.value !== draft) {
      textarea.value = draft;
    }
    resizeSessionNotesInput(textarea);
    updateSessionNotes(entry.id, normalizeSessionNotes(draft));
  });
  pane.appendChild(textarea);
  syncSessionNotesPane(pane, entry);
  return pane;
}

function syncSessionNotesPane(pane: HTMLDivElement, entry: SidebarSessionRef): void {
  const expanded = isSessionNotesExpanded(entry.id);
  const notes = normalizeSessionNotes(entry.session.notes);
  pane.hidden = !expanded;
  pane.classList.toggle('open', expanded);
  pane.dataset.sessionId = entry.id;

  const textarea = pane.querySelector<HTMLTextAreaElement>('.session-notes-input');
  if (!textarea) {
    return;
  }

  textarea.placeholder = t('session.notesPlaceholder');
  textarea.setAttribute('aria-label', t('session.notes'));
  if (document.activeElement !== textarea && textarea.value !== (notes ?? '')) {
    textarea.value = notes ?? '';
  }
  resizeSessionNotesInput(textarea);
}

function isSessionNotesExpanded(sessionId: string): boolean {
  return expandedNotesSessionIds.has(sessionId);
}

function updateSessionNotes(sessionId: string, notes: string | null): void {
  const session = getSession(sessionId);
  if (!session) {
    return;
  }

  if ((session.notes ?? null) !== notes) {
    setSession({ ...session, notes });
  }

  const existingTimer = pendingNoteSaveTimers.get(sessionId);
  if (existingTimer !== undefined) {
    window.clearTimeout(existingTimer);
  }

  const timer = window.setTimeout(() => {
    pendingNoteSaveTimers.delete(sessionId);
    apiSetSessionNotes(sessionId, notes)
      .then((updatedSession) => {
        const currentSession = getSession(sessionId);
        if (currentSession) {
          setSession({ ...currentSession, notes: updatedSession.notes ?? null });
          if (currentSession.bookmarkId) {
            const peerNodeId = currentSession.originPeerNodeId?.trim() || null;
            const notesPatch = { notes: updatedSession.notes ?? '' };
            if (peerNodeId) {
              patchPeerHistoryEntry(peerNodeId, currentSession.bookmarkId, notesPatch).catch(
                () => {},
              );
            } else {
              patchHistoryEntry(currentSession.bookmarkId, notesPatch).catch(() => {});
            }
          }
        }
      })
      .catch(() => {
        // Keep the local note visible; a later edit or state refresh can retry/resolve it.
      });
  }, SESSION_NOTES_SAVE_DELAY_MS);
  pendingNoteSaveTimers.set(sessionId, timer);
}

function normalizeSessionNotes(value: string | null | undefined): string | null {
  if (!value) {
    return null;
  }

  const normalized = constrainSessionNotesDraft(value).trim();
  if (!normalized) {
    return null;
  }

  return normalized;
}

function constrainSessionNotesDraft(value: string): string {
  return value
    .replace(/\r\n/g, '\n')
    .replace(/\r/g, '\n')
    .split('\n')
    .slice(0, SESSION_NOTES_MAX_LINES)
    .join('\n')
    .slice(0, SESSION_NOTES_MAX_CHARS);
}

function resizeSessionNotesInput(textarea: HTMLTextAreaElement): void {
  textarea.style.height = 'auto';
  textarea.style.height = `${String(textarea.scrollHeight)}px`;
}

let localSessionsExpanded = true;

function createAdHocSection(): HTMLElement {
  const section = document.createElement('section');
  section.className = 'spaces-tree-target spaces-tree-adhoc session-group session-group-flat';

  const header = createServerHeader(section);
  header.classList.add('sidebar-local-header');
  header.setAttribute('aria-haspopup', 'menu');
  bindPeerMenu(header, '');
  header.querySelector('.sidebar-peer-dot')?.classList.add('online');
  header.addEventListener('click', () => {
    if (tryActivatePeerDesktop('')) {
      callbacks?.onCloseSidebar();
      return;
    }
    localSessionsExpanded = !localSessionsExpanded;
    renderSessionList();
  });

  const list = document.createElement('div');
  list.className = 'spaces-tree-adhoc-list session-group-items';
  section.appendChild(list);
  return section;
}

function patchAdHocSection(section: HTMLElement, sessions: SidebarSessionRef[]): void {
  const hasRemotePeers = getSidebarRemotePeers().length > 0;
  const hasLocalDesktop = getActiveDesktopForPeer('') !== null;
  const hasAutomations = sessions.some((entry) => entry.session.automation);
  const showList = (!hasRemotePeers && !hasAutomations) || localSessionsExpanded;
  const regular = patchAutomations(section, '', sessions, showList);
  section.className = 'spaces-tree-target spaces-tree-adhoc session-group session-group-flat';
  section.classList.toggle('expanded', localSessionsExpanded);

  const header = section.querySelector<HTMLButtonElement>('.sidebar-local-header');
  if (header) {
    header.hidden = !hasRemotePeers && !hasLocalDesktop && !hasAutomations;
    header.setAttribute('aria-expanded', localSessionsExpanded ? 'true' : 'false');
    patchPeerHeaderDesktopBadge(header, '');
    const local = getSidebarLocalServer();
    const label = local.name
      ? `${local.name} (ui connected here)`
      : t('sessionLauncher.localTargetTitle');
    setElementTextIfChanged(header.querySelector<HTMLElement>('.sidebar-peer-name'), label);
    setElementTextIfChanged(header.querySelector<HTMLElement>('.sidebar-peer-meta'), local.os);
    header.title = hasLocalDesktop ? `${label} · Click to focus desktop session` : label;
  }

  const list = section.querySelector<HTMLElement>('.spaces-tree-adhoc-list');
  if (list) {
    list.hidden = !showList;
    reconcileSidebarSessions(list, showList ? regular : [], { reorderScope: 'adhoc' });
  }
}

function matchesSidebarSessionSearch(entry: SidebarSessionRef): boolean {
  const foreground = getForegroundInfo(entry.id);
  return matchesSearchTokens([
    getSessionDisplayName(entry.session),
    entry.session.name,
    entry.session.topic,
    entry.session.terminalTitle,
    entry.session.currentDirectory,
    entry.session.workspacePath,
    entry.session.shellType,
    foreground.cwd,
    foreground.name,
    foreground.displayName,
    foreground.commandLine,
  ]);
}

function matchesSearchTokens(values: Array<string | null | undefined>): boolean {
  const searchValue = getSearchValue();
  if (!searchValue) {
    return true;
  }

  return values.some((value) => value?.toLowerCase().includes(searchValue));
}

function getSearchValue(): string {
  return sessionFilterController.getFilterValue().trim().toLowerCase();
}

function syncSearchControls(): void {
  if (dom.sessionFilterInput) {
    dom.sessionFilterInput.placeholder = t('sidebar.filterTerminals');
    dom.sessionFilterInput.setAttribute('aria-label', t('sidebar.filterTerminals'));
  }
  if (dom.sessionFilterClear) {
    dom.sessionFilterClear.title = t('sidebar.clearTerminalFilter');
    dom.sessionFilterClear.setAttribute('aria-label', t('sidebar.clearTerminalFilter'));
  }
}

function flushQueuedSidebarSessionProcessInfoUpdates(): void {
  const sessionIds = Array.from(queuedProcessInfoSessionIds);
  queuedProcessInfoSessionIds.clear();
  if (isSessionFilterActive()) {
    renderSessionList();
    updateEmptyState();
    updateMobileTitle();
    return;
  }
  for (const sessionId of sessionIds) {
    if (!syncSidebarSessionProcessInfo(sessionId)) {
      renderSessionList();
      updateEmptyState();
      updateMobileTitle();
      return;
    }
  }
  updateMobileTitle();
}

function queueSidebarSessionProcessInfoUpdate(sessionId: string): void {
  queuedProcessInfoSessionIds.add(sessionId);
  if (queuedRenderFrameId !== null) return;
  queuedRenderFrameId = window.requestAnimationFrame(() => {
    queuedRenderFrameId = null;
    flushQueuedSidebarSessionProcessInfoUpdates();
  });
}

const HTML_ESCAPE: Record<string, string> = {
  '&': '&amp;',
  '<': '&lt;',
  '>': '&gt;',
  '"': '&quot;',
};
function escapeHtml(value: string): string {
  return value.replace(/[&<>"]/g, (ch) => HTML_ESCAPE[ch] ?? ch);
}
