import { syncRequestInteractionState } from './historyRequestDom';
import { dismissBtwCard } from './btwOverlay';
import { requireNativeAgentConsent } from '../appServerControl/nativeAiConsent';
import { isRemoteSessionUnavailable } from '../sidebar/remotePeersState';
import {
  applyHistoryWheelStep,
  cancelDiscreteHistoryWheelAnimation,
  classifyHistoryWheelInput,
  hasScrollableVerticalAncestor,
  queueDiscreteHistoryWheelDelta,
  resolveDiscreteHistoryWheelDeltaPx,
  retainHistoryWheelOverflow,
} from './historyWheel';
import { syncAppServerControlGoal } from '../appServerControl/goals';
/* eslint-disable max-lines -- AppServerControl activation/runtime orchestration remains consolidated here until the active path is split into smaller modules. */
import { createLogger } from '../logging';
import {
  buildAppServerControlDebugScenario,
  type AppServerControlDebugScenarioName,
} from './debugScenario';
import {
  currentStreamReader,
  failLiveActivation,
  planActivation,
  runActivationFlight,
  appendActivationTrace,
  classifyAppServerControlActivationIssue,
  describeError,
  ensureAppServerControlActivationIsCurrent,
  isStaleAppServerControlActivationError,
  resumeAppServerControlActivationAfterTransport,
  setActivationState,
  shouldShowAppServerControlDevErrorDialog,
} from './activationHelpers';
import type {
  HistoryMarkdownCacheEntry,
  HistoryRenderedNode,
  AppServerControlHistoryEntry,
  PendingAppServerControlTurn,
  SessionAppServerControlViewState,
} from './types';
import {
  applyOptimisticAppServerControlTurns,
  buildActivationHistoryEntries,
  buildAppServerControlHistoryEntries,
  buildAppServerControlRuntimeStats,
  cloneHistoryAttachments,
  preservePersistentCommandEntries,
  syncBusyIndicatorTicker,
  withActivationIssueNotice,
  withInlineAppServerControlStatus,
  withLiveAssistantState,
  withTrailingBusyIndicator,
  withTurnDurationNotes,
} from './historyProcessing';
import {
  applyAppServerControlHistoryWindowState,
  collapseSnapshotToLatestWindow,
  filterHiddenBackgroundDelta,
  mergeHistorySlice,
  missingHistorySlice,
  previousHistorySlice,
  stripHeavyToolPayloadsFromSnapshot,
  type HistoryRange,
} from './snapshotState';
import {
  hasActiveAppServerControlSelectionInPanel,
  isScrollContainerNearBottom,
  resolveHistoryScrollMode,
  setHistoryScrollMode,
  stabilizeHistoryEntryOrder,
} from './historyViewport';
import { clearHistoryLayout, resolveHistoryWindowViewportWidth } from './historyMeasurements';
import { createAgentHistoryDom } from './historyDom';
import {
  syncAgentSessionTools,
  removeAgentSessionTools,
  releaseHiddenAgentSessionToolSnapshot,
} from './sessionTools';
import { filterReadingHistory, showAgentTechnicalDetails } from './historyVisibility';
import {
  createAgentHistoryRender,
  prepareHistoryViewportResize,
  suspendHistoryViewport,
  recordHistoryReaderScroll,
  readHistoryNavigatorMapping,
  resolveHistoryNavigatorTarget,
} from './historyRender';
import {
  resolveCanonicalHistoryCount,
  shouldRefreshHistoryNavigatorFromScroll,
} from './historyNavigator';
import { HISTORY_FETCH_AHEAD_SCREENS } from './historyWindowSizing';
import { resolveAppServerControlHistoryWindowTargetCount } from './historyVirtualizer';
import {
  beginHiddenHistoryRefresh,
  applyFetchedAppServerControlHistoryWindow,
  applyLiveAppServerControlHistoryDelta,
  hasRenderableAppServerControlHistory,
} from './historyWindowState';
import {
  resetAppServerControlHistoryTrace,
  traceAppServerControlHistoryCompact,
  traceAppServerControlHistoryFetch,
  traceAppServerControlHistoryPush,
  traceAppServerControlHistoryScroll,
} from './historyTrace';
import {
  prepareAppServerControlForForeground,
  syncAgentViewPresentation,
} from './viewPresentation';
import {
  ensureAgentViewSkeleton,
  APP_SERVER_CONTROL_DEBUG_SCENARIO_NAMES,
  normalizeAppServerControlDebugScenarioName,
} from './viewShell';
import {
  ensureSessionWrapper,
  getActiveTab,
  getTabPanel,
  onTabActivated,
  onTabDeactivated,
  setSessionAppServerControlAvailability,
  switchTab,
} from '../sessionTabs';
import {
  clearAppServerControlTurnSessionState,
  handleAppServerControlEscape,
  APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT,
  APP_SERVER_CONTROL_TURN_FAILED_EVENT,
  APP_SERVER_CONTROL_TURN_SUBMITTED_EVENT,
  syncAppServerControlTurnExecutionState,
  type AppServerControlTurnAcceptedEventDetail,
  type AppServerControlTurnFailedEventDetail,
  type AppServerControlTurnSubmittedEventDetail,
} from '../appServerControl/input';
import {
  removeAppServerControlQuickSettingsSessionState,
  syncAppServerControlQuickSettingsFromHistory,
  setAppServerControlResuming,
  setAppServerControlStartupFailed,
  syncAppServerControlQuickSettingsFromSnapshot,
  disconnectAppServerControlQuickSettingsRuntime,
} from '../appServerControl/quickSettings';
import { showDevErrorDialog } from '../../utils/devErrorDialog';
import { captureViewportAnchor } from '../../utils/virtualizer';
import { failPendingAcpLaunch, markAcpSessionReady } from '../appServerControl/optimisticLaunch';
import {
  cancelHistoryNavigation,
  clearHistoryNavigatorHydrateTimer,
  clearHistoryNavigatorPreviewTimer,
  clearQueuedHistoryNavigatorRequest,
  historyDragReleaseTarget,
  settleHistoryNavigation,
  isHistoryNavigationActive,
  setHistoryJumpTarget,
} from './historyJump';
import {
  attachSessionAppServerControl,
  detachSessionAppServerControl,
  type AppServerControlHistoryDelta,
  getAppServerControlHistoryWindow,
  openAppServerControlHistoryStream,
  recoverAppServerControlConnection,
  suspendAppServerControlConnectionForBrowserBackground,
  switchAgentSessionHarness,
  updateAppServerControlHistoryStreamWindow,
  type AppServerControlHistorySnapshot,
} from '../../api/client';
import type { AgentHarnessHandoffResponse } from '../../api/types';
import { invalidateHarnessCatalogCache } from '../smartInput/harnessModelPicker';
import { showDropToast } from '../terminal/fileDrop';
import { t } from '../i18n';
import type { LayoutNode, Session } from '../../types';
import {
  $activeSessionId,
  $focusedSessionId,
  $layout,
  $sessionList,
  getSession,
  setSession,
} from '../../stores';
import { clearAgentTileComposerDraft, syncAgentTileComposer } from './tileComposer';

const log = createLogger('agentView');
const viewStates = new Map<string, SessionAppServerControlViewState>();
const MAX_HIDDEN_RENDERED_SESSIONS = 1;
const HIDDEN_ACP_TOOL_TRIM_IDLE_MS = 10_000;
/** Oldest first. */
const hiddenRenderedSessions = new Set<string>();
const hiddenToolTrimTimers = new Map<string, number>();
const activationFlights = new Map<string, Promise<void>>();

function cancelHiddenToolTrim(sessionId: string): void {
  const timer = hiddenToolTrimTimers.get(sessionId);
  if (timer !== undefined) {
    window.clearTimeout(timer);
    hiddenToolTrimTimers.delete(sessionId);
  }
}

function scheduleHiddenToolTrim(sessionId: string, state: SessionAppServerControlViewState): void {
  if (hiddenToolTrimTimers.has(sessionId)) return;
  const timer = window.setTimeout(() => {
    hiddenToolTrimTimers.delete(sessionId);
    const current = viewStates.get(sessionId);
    if (current !== state || isAppServerControlViewVisible(sessionId)) return;
    // Keep the live stream and conversation messages warm for instant 0ms switching,
    // while shedding heavy tool/diff/reasoning payloads and cached session-tool snapshots.
    if (current.snapshot && stripHeavyToolPayloadsFromSnapshot(current.snapshot)) {
      current.needsForegroundRefresh = true;
      current.renderDirty = true;
    }
    releaseHiddenAgentSessionToolSnapshot(sessionId);
  }, HIDDEN_ACP_TOOL_TRIM_IDLE_MS);
  hiddenToolTrimTimers.set(sessionId, timer);
}

interface AgentHistoryWheelMetrics {
  scrollTop: number;
  scrollHeight: number;
  clientHeight: number;
  atTop: boolean;
  atBottom: boolean;
  progress: number;
  navigatorValue: number;
  navigatorMaximum: number;
  anchorKey: string | null;
  anchorAbsoluteIndex: number | null;
  anchorTopOffsetPx: number | null;
  anchorResidualPx: number | null;
}

export interface AgentHistoryWheelResult {
  requestId: string;
  success: boolean;
  error?: string;
  sessionId: string;
  cancelledSteps: number;
  before?: AgentHistoryWheelMetrics;
  after?: AgentHistoryWheelMetrics;
  samples: AgentHistoryWheelMetrics[];
}

function readAgentHistoryWheelMetrics(
  viewport: HTMLDivElement,
  navigator: HTMLDivElement | null,
  state: SessionAppServerControlViewState,
): AgentHistoryWheelMetrics {
  const maxScrollTop = Math.max(0, viewport.scrollHeight - viewport.clientHeight);
  const anchor = captureViewportAnchor({
    viewport,
    renderedNodes: Array.from(state.historyRenderedNodes, ([entryId, rendered]) => ({
      key: entryId,
      node: rendered.node,
      absoluteIndex: Math.max(0, Math.round(rendered.entry.order) - 1),
    })),
  });
  return {
    scrollTop: viewport.scrollTop,
    scrollHeight: viewport.scrollHeight,
    clientHeight: viewport.clientHeight,
    atTop: viewport.scrollTop <= 1,
    atBottom: maxScrollTop - viewport.scrollTop <= 1,
    progress: maxScrollTop > 0 ? viewport.scrollTop / maxScrollTop : 1,
    navigatorValue: Number(navigator?.getAttribute('aria-valuenow') ?? 1),
    navigatorMaximum: Number(navigator?.getAttribute('aria-valuemax') ?? 1),
    anchorKey: anchor?.key ?? null,
    anchorAbsoluteIndex: anchor?.absoluteIndex ?? null,
    anchorTopOffsetPx: anchor?.topOffsetPx ?? null,
    anchorResidualPx: null,
  };
}

function resolveAgentHistoryAnchorResidual(
  before: AgentHistoryWheelMetrics,
  after: AgentHistoryWheelMetrics,
  requestedDeltaY: number,
  viewport: HTMLDivElement,
  state: SessionAppServerControlViewState,
): number | null {
  if (before.anchorKey === null || before.anchorTopOffsetPx === null) {
    return null;
  }

  let afterAnchorTopOffsetPx =
    before.anchorKey === after.anchorKey ? after.anchorTopOffsetPx : null;
  if (afterAnchorTopOffsetPx === null) {
    const previousNode = state.historyRenderedNodes.get(before.anchorKey)?.node;
    if (
      previousNode &&
      previousNode.isConnected &&
      typeof previousNode.getBoundingClientRect === 'function' &&
      typeof viewport.getBoundingClientRect === 'function'
    ) {
      afterAnchorTopOffsetPx =
        previousNode.getBoundingClientRect().top - viewport.getBoundingClientRect().top;
    }
  }
  if (afterAnchorTopOffsetPx === null) {
    return null;
  }

  // The retained pixel corridor is deliberately rebased as the global history
  // window moves. Compare the concrete row's visual motion with the requested
  // wheel motion; local scrollTop deltas are an implementation detail and may
  // legitimately jump by thousands of pixels during that rebase.
  return afterAnchorTopOffsetPx - before.anchorTopOffsetPx + requestedDeltaY;
}

function waitForAgentHistoryWheelFrame(): Promise<void> {
  return new Promise((resolve) => {
    requestAnimationFrame(() => {
      requestAnimationFrame(() => {
        resolve();
      });
    });
  });
}

export async function wheelAgentHistory(args: {
  requestId: string;
  sessionId: string;
  deltaY: number;
  steps: number;
}): Promise<AgentHistoryWheelResult> {
  const state = viewStates.get(args.sessionId);
  const viewport = state?.historyViewport;
  if (!state || !viewport || viewport.clientHeight <= 0) {
    return {
      requestId: args.requestId,
      success: false,
      error: 'The requested ACP history is not visible in this tlbx browser UI.',
      sessionId: args.sessionId,
      cancelledSteps: 0,
      samples: [],
    };
  }

  const navigator = state.historyProgressNav;
  const before = readAgentHistoryWheelMetrics(viewport, navigator, state);
  const samples: AgentHistoryWheelMetrics[] = [];
  let cancelledSteps = 0;
  const steps = Math.max(1, Math.min(100, Math.trunc(args.steps)));
  for (let step = 0; step < steps; step += 1) {
    const stepBefore = readAgentHistoryWheelMetrics(viewport, navigator, state);
    const accepted = viewport.dispatchEvent(
      new WheelEvent('wheel', {
        bubbles: true,
        cancelable: true,
        composed: true,
        deltaY: args.deltaY,
        deltaMode: WheelEvent.DOM_DELTA_PIXEL,
      }),
    );
    if (accepted) {
      viewport.scrollBy({ top: args.deltaY, behavior: 'instant' });
    } else {
      cancelledSteps += 1;
    }
    await waitForAgentHistoryWheelFrame();
    const sample = readAgentHistoryWheelMetrics(viewport, navigator, state);
    sample.anchorResidualPx = resolveAgentHistoryAnchorResidual(
      stepBefore,
      sample,
      args.deltaY,
      viewport,
      state,
    );
    samples.push(sample);
  }

  return {
    requestId: args.requestId,
    success: true,
    sessionId: args.sessionId,
    cancelledSteps,
    before,
    after: readAgentHistoryWheelMetrics(viewport, navigator, state),
    samples,
  };
}
const APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE = 80;
const LIVE_HISTORY_RENDER_BATCH_MS = 250;
const USER_HISTORY_SCROLL_INTENT_WINDOW_MS = 900;
const HISTORY_FAST_WHEEL_DELTA_MIN_PX = 480;
const HISTORY_WHEEL_LINE_DELTA_PX = 40;
const HISTORY_NAVIGATOR_PREVIEW_COUNT = 5;
const HISTORY_NAVIGATOR_PREVIEW_THROTTLE_MS = 16;
const HISTORY_NAVIGATOR_HYDRATE_IDLE_MS = 32;
let appServerControlTurnLifecycleBound = false;
let appServerControlActiveSessionBound = false;
let appServerControlSelectionGuardBound = false;
let appServerControlVisualViewportRecoveryBound = false;
let appServerControlVisualViewportRecoveryHandle: number | null = null;
let appServerControlSettingsRenderBound = false;
let appServerControlExistingPanelRecoveryBound = false;
let appServerControlBrowserRecoveryGeneration = 0;

function createHistoryWindowRevision(sessionId: string): string {
  return `${sessionId}:${Date.now().toString(36)}:${Math.random().toString(36).slice(2, 10)}`;
}

function issueHistoryWindowRevision(
  sessionId: string,
  state: SessionAppServerControlViewState,
): string {
  const revision = createHistoryWindowRevision(sessionId);
  state.historyWindowRevision = revision;
  return revision;
}

function resolveRequestedHistoryViewportWidth(
  state: Pick<SessionAppServerControlViewState, 'historyViewport'> | null | undefined,
): number | undefined {
  return resolveHistoryWindowViewportWidth(state?.historyViewport);
}

function syncLiveHistoryWindowViewport(
  sessionId: string,
  state: SessionAppServerControlViewState,
): void {
  if (!state.disconnectStream) {
    return;
  }

  const viewportWidth = resolveRequestedHistoryViewportWidth(state);
  state.historyWindowViewportWidth = viewportWidth ?? state.historyWindowViewportWidth;
  if (state.historyWindowViewportWidth === null) {
    updateAppServerControlHistoryStreamWindow(
      sessionId,
      state.historyWindowStart,
      state.historyWindowCount,
      state.historyWindowRevision ?? undefined,
    );
    return;
  }

  updateAppServerControlHistoryStreamWindow(
    sessionId,
    state.historyWindowStart,
    state.historyWindowCount,
    state.historyWindowRevision ?? undefined,
    state.historyWindowViewportWidth,
  );
}

function requestAppServerControlHistoryWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
  startIndex: number | undefined,
  count: number | undefined,
  windowRevision: string,
): Promise<AppServerControlHistorySnapshot> {
  const viewportWidth = resolveRequestedHistoryViewportWidth(state);
  state.historyWindowViewportWidth = viewportWidth ?? state.historyWindowViewportWidth;
  return state.historyWindowViewportWidth === null
    ? getAppServerControlHistoryWindow(sessionId, startIndex, count, windowRevision)
    : getAppServerControlHistoryWindow(
        sessionId,
        startIndex,
        count,
        windowRevision,
        state.historyWindowViewportWidth,
      );
}

async function requestAdjacentHistoryWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
  target: HistoryRange,
  revision: string,
  refresh = false,
): Promise<AppServerControlHistorySnapshot | null> {
  const read = async (range: HistoryRange) => {
    const snapshot = await requestAppServerControlHistoryWindow(
      sessionId,
      state,
      range.startIndex,
      range.count,
      revision,
    );
    traceAppServerControlHistoryFetch(sessionId, snapshot, 'scroll');
    return snapshot;
  };
  const base = state.snapshot;
  const width = state.historyWindowViewportWidth;
  if (!base || refresh || width !== (resolveRequestedHistoryViewportWidth(state) ?? null)) {
    return read(target);
  }
  const slice = missingHistorySlice(base, target);
  if (!slice) return read(target);

  const cacheWidth = state.streamConnected ? width : null;
  const cached =
    cacheWidth === null ? null : previousHistorySlice(base, slice, cacheWidth, revision);
  const incoming = cached ?? (await read(slice));
  if (
    viewStates.get(sessionId) !== state ||
    state.historyWindowRevision !== revision ||
    !isAppServerControlViewVisible(sessionId)
  )
    return null;
  if (base !== state.snapshot) return read(target);
  return mergeHistorySlice(base, incoming, target, cacheWidth) ?? read(target);
}

function connectAppServerControlHistoryStream(
  sessionId: string,
  state: SessionAppServerControlViewState,
  afterSequence: number,
  callbacks: Parameters<typeof openAppServerControlHistoryStream>[5],
): () => void {
  state.historyWindowViewportWidth =
    resolveRequestedHistoryViewportWidth(state) ?? state.historyWindowViewportWidth;
  return state.historyWindowViewportWidth === null
    ? openAppServerControlHistoryStream(
        sessionId,
        afterSequence,
        state.historyWindowStart,
        state.historyWindowCount,
        state.historyWindowRevision ?? issueHistoryWindowRevision(sessionId, state),
        callbacks,
      )
    : openAppServerControlHistoryStream(
        sessionId,
        afterSequence,
        state.historyWindowStart,
        state.historyWindowCount,
        state.historyWindowRevision ?? issueHistoryWindowRevision(sessionId, state),
        callbacks,
        state.historyWindowViewportWidth,
      );
}

const historyDom = createAgentHistoryDom({
  getState: (sessionId) => viewStates.get(sessionId),
  refreshAppServerControlSnapshot,
  renderCurrentAgentView: (sessionId) => {
    renderCurrentAgentView(sessionId);
  },
  retryAppServerControlActivation,
  logWarn: log.warn.bind(log),
});
const historyRender = createAgentHistoryRender({
  getState: (sessionId) => viewStates.get(sessionId),
  scheduleHistoryRender,
  syncAgentViewPresentation,
  createHistoryEntry: historyDom.createHistoryEntry,
  syncHistoryEntry: historyDom.syncHistoryEntry,
  createHistoryPlaceholderBlock: historyDom.createHistoryPlaceholderBlock,
  syncBusyIndicatorEntry: historyDom.syncBusyIndicatorEntry,
  createRequestActionBlock: historyDom.createRequestActionBlock,
  pruneHistoryMarkdownCache: historyDom.pruneHistoryMarkdownCache,
  renderRuntimeStats: historyDom.renderRuntimeStats,
  syncViewportHistoryWindow: (sessionId) => {
    const state = viewStates.get(sessionId);
    if (!state || state.historyAutoScrollPinned) {
      return;
    }

    queueUrgentHistoryWindowViewportSync(sessionId, state);
  },
});

function appServerControlText(key: string, fallback: string): string {
  const translated = t(key);
  if (!translated || translated === key) {
    return fallback;
  }

  return translated;
}

function appServerControlFormat(
  key: string,
  fallback: string,
  replacements: Record<string, string | number>,
): string {
  return Object.entries(replacements).reduce(
    (text, [name, value]) => text.split(`{${name}}`).join(String(value)),
    appServerControlText(key, fallback),
  );
}

/**
 * Wires AppServerControl into the session-tab shell so supported agent sessions can open a
 * conversation-first surface without changing tlbx's terminal-owned runtime
 * model underneath.
 */
export function initAgentView(): void {
  bindAppServerControlTurnLifecycle();
  bindActiveAppServerControlSessionRendering();
  bindAppServerControlSelectionGuard();
  bindAppServerControlSettingsRendering();
  bindAppServerControlVisualViewportRecovery();

  const activateAgentPanel = (sessionId: string, panel: HTMLDivElement): void => {
    ensureAgentViewSkeleton(sessionId, panel, (targetSessionId) => {
      void handleAppServerControlEscape(targetSessionId);
    });
    const state = getOrCreateViewState(sessionId, panel);
    state.panel = panel;
    bindHistoryViewport(sessionId, state);
    prepareAppServerControlForForeground(state);
    syncAgentTileComposer(
      panel,
      sessionId,
      state.snapshot,
      isSessionVisibleInTilingLayout(sessionId),
      (id) => {
        $focusedSessionId.set(id);
      },
    );
    if (sessionId.startsWith('pending-')) {
      renderCurrentAgentView(sessionId, { immediate: true });
      return;
    }
    void activateAgentView(sessionId).catch((error: unknown) => {
      if (!isStaleAppServerControlActivationError(error)) {
        throw error;
      }
    });
  };

  onTabActivated('agent', activateAgentPanel);

  const activateExistingAgentPanels = (): void => {
    if (typeof document === 'undefined' || typeof document.getElementsByClassName !== 'function') {
      return;
    }

    Array.from(document.getElementsByClassName('session-wrapper')).forEach((candidate) => {
      if (!(candidate instanceof HTMLElement) || candidate.dataset.activeTab !== 'agent') {
        return;
      }

      const sessionId = candidate.dataset.sessionId;
      const panel = candidate.querySelector<HTMLDivElement>(
        '.agent-tab-panel.active, [data-panel="agent"].active',
      );
      if (sessionId && panel) {
        const existing = viewStates.get(sessionId);
        if (existing?.activationState === 'failed') {
          return;
        }
        activateAgentPanel(sessionId, panel);
      }
    });
  };

  $activeSessionId.subscribe((sessionId) => {
    if (!sessionId || getActiveTab(sessionId) !== 'agent') {
      return;
    }

    const panel = getTabPanel(sessionId, 'agent');
    if (panel) {
      activateAgentPanel(sessionId, panel);
    }
  });

  if (
    !appServerControlExistingPanelRecoveryBound &&
    typeof document !== 'undefined' &&
    typeof document.addEventListener === 'function'
  ) {
    document.addEventListener('click', () => {
      window.requestAnimationFrame(activateExistingAgentPanels);
    });
    appServerControlExistingPanelRecoveryBound = true;
  }

  window.requestAnimationFrame(() => {
    const sessionId = $activeSessionId.get();
    if (!sessionId || getActiveTab(sessionId) !== 'agent') {
      activateExistingAgentPanels();
      return;
    }

    const panel = getTabPanel(sessionId, 'agent');
    if (panel) {
      activateAgentPanel(sessionId, panel);
    }
    activateExistingAgentPanels();
  });

  onTabDeactivated('agent', (sessionId) => {
    const state = viewStates.get(sessionId);
    if (!state) {
      return;
    }

    closeAppServerControlStream(sessionId);
    hiddenRenderedSessions.delete(sessionId);
    releaseHiddenAppServerControlRenderState(state);
    void compactHiddenAppServerControlSessionHistory(sessionId, state);
  });

  log.info(() => 'Agent view initialized');
}

/**
 * Tears down per-session AppServerControl state when a session closes or loses the AppServerControl
 * surface so stale streams, timers, and attach state do not leak across turns.
 */
export function destroyAgentView(sessionId: string, detachRuntime = true): void {
  cancelHiddenToolTrim(sessionId);
  dismissBtwCard(sessionId);
  closeAppServerControlStream(sessionId);
  if (detachRuntime)
    void detachSessionAppServerControl(sessionId).catch((error: unknown) => {
      log.warn(() => `Failed to detach AppServerControl for ${sessionId}: ${String(error)}`);
    });
  const state = viewStates.get(sessionId);
  if (state) {
    state.activationRunId += 1;
    cancelDiscreteHistoryWheelAnimation(state);
    cancelHistoryNavigation(state);
    state.historyWindowRevision = null;
    clearPendingHistoryRenderBatch(state);
    clearPendingHistoryViewportRender(state);
    if (state.historyRenderScheduled !== null)
      window.cancelAnimationFrame(state.historyRenderScheduled);
    if (state.busyIndicatorTickHandle !== null) window.clearTimeout(state.busyIndicatorTickHandle);
    state.historyMeasurementObserver?.disconnect();
    state.historyObservedNodes?.clear();
    state.historyViewportResizeObserver?.disconnect();
    state.historyRenderedNodes.clear();
    state.historyRetainedNodes?.clear();
    state.historyCanvas = null;
    state.historyObservedHeights.clear();
    state.historyLeadingPlaceholders = [];
    state.historyTrailingPlaceholders = [];
    state.historyLastVoidSyncScrollTop = null;
    state.historyExpandedEntries.clear();
  }

  removeAgentSessionTools(sessionId);
  viewStates.delete(sessionId);
  hiddenRenderedSessions.delete(sessionId);
  activationFlights.delete(sessionId);
  resetAppServerControlHistoryTrace(sessionId);
  clearAgentTileComposerDraft(sessionId);
  clearAppServerControlTurnSessionState(sessionId);
  removeAppServerControlQuickSettingsSessionState(sessionId);
}

const resumingSessions = new Set<string>();

function attachAgentViewResumingBanner(panel: HTMLDivElement | null): void {
  if (!panel) return;
  panel.classList.add('agent-view-resuming');
  panel.setAttribute('aria-busy', 'true');
  if (panel.querySelector('.agent-view-resuming-banner')) return;
  const banner = document.createElement('div');
  banner.className = 'agent-view-resuming-banner';
  banner.setAttribute('role', 'status');
  banner.setAttribute('aria-live', 'polite');
  const label = document.createElement('span');
  label.className = 'agent-view-resuming-label';
  label.textContent = appServerControlText('smartInput.agentResuming', 'Resuming conversation…');
  banner.appendChild(label);
  panel.appendChild(banner);
}

function clearAgentViewResumingBanner(panel: HTMLDivElement | null): void {
  if (!panel) return;
  panel.classList.remove('agent-view-resuming');
  panel.removeAttribute('aria-busy');
  panel.querySelector('.agent-view-resuming-banner')?.remove();
}

export async function resumeAgentConversation(
  sessionId: string,
  threadId: string,
  workingDirectory: string,
): Promise<void> {
  if (resumingSessions.has(sessionId)) return;
  resumingSessions.add(sessionId);
  let resumed = false;
  setAppServerControlResuming(sessionId, true);
  attachAgentViewResumingBanner(getTabPanel(sessionId, 'agent'));
  closeAppServerControlStream(sessionId);
  try {
    await requireNativeAgentConsent(sessionId);
    const response = await fetch(
      `/api/sessions/${encodeURIComponent(sessionId)}/agent-control/resume`,
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ resumeThreadId: threadId, workingDirectory }),
      },
    );
    if (!response.ok) throw new Error(await response.text());
    const session = (await response.json()) as Session;
    setSession(session);
    resumed = session.id === sessionId;
  } finally {
    // Both rejection and a lost acknowledgement reload the server's actual conversation.
    // Never replay the resume mutation or detach a replacement host during cleanup.
    destroyAgentView(sessionId, false);
    setAppServerControlResuming(sessionId, true);
    const panel = getTabPanel(sessionId, 'agent');
    try {
      if (panel) {
        ensureAgentViewSkeleton(sessionId, panel, (id) => {
          void handleAppServerControlEscape(id);
        });
        panel.querySelector<HTMLDivElement>('[data-agent-field="history"]')?.replaceChildren();
        attachAgentViewResumingBanner(panel);
        const state = getOrCreateViewState(sessionId, panel);
        bindHistoryViewport(sessionId, state);
        prepareAppServerControlForForeground(state);
        syncAgentTileComposer(
          panel,
          sessionId,
          state.snapshot,
          isSessionVisibleInTilingLayout(sessionId),
          (id) => {
            $focusedSessionId.set(id);
          },
        );
        await activateAgentView(sessionId, resumed);
      }
    } finally {
      clearAgentViewResumingBanner(getTabPanel(sessionId, 'agent'));
      resumingSessions.delete(sessionId);
      setAppServerControlResuming(sessionId, false);
    }
  }
}

export function getAppServerControlActiveProvider(sessionId: string): string | null {
  const session = getSession(sessionId);
  return session?.profileHint ?? null;
}

export async function switchAppServerControlSessionHarness(
  sessionId: string,
  targetProvider: string,
  targetModel: string | null,
): Promise<AgentHarnessHandoffResponse | null> {
  if (resumingSessions.has(sessionId)) return null;
  resumingSessions.add(sessionId);
  let switched = false;
  let result: AgentHarnessHandoffResponse | null = null;
  setAppServerControlResuming(sessionId, true);
  attachAgentViewResumingBanner(getTabPanel(sessionId, 'agent'));
  closeAppServerControlStream(sessionId);
  try {
    result = await switchAgentSessionHarness(sessionId, {
      targetProvider,
      targetModel: targetModel || null,
    });
    const current = getSession(sessionId);
    if (current) {
      setSession({
        ...current,
        profileHint: result.toProvider,
      });
    }
    invalidateHarnessCatalogCache();
    switched = true;
    const targetLabel = result.toModel
      ? `${result.toProvider} (${result.toModel})`
      : result.toProvider;
    const stats =
      result.includedTurns > 0
        ? t('smartInput.harnessHandoffToastStats')
            .replace('{target}', targetLabel)
            .replace('{turns}', String(result.includedTurns))
            .replace('{skipped}', String(result.skippedToolCalls))
        : t('smartInput.harnessHandoffToastSimple').replace('{target}', targetLabel);
    showDropToast(stats);
  } catch (error) {
    const message = error instanceof Error ? error.message : t('smartInput.harnessHandoffError');
    showDropToast(message);
  } finally {
    destroyAgentView(sessionId, false);
    setAppServerControlResuming(sessionId, true);
    const panel = getTabPanel(sessionId, 'agent');
    try {
      if (panel) {
        ensureAgentViewSkeleton(sessionId, panel, (id) => {
          void handleAppServerControlEscape(id);
        });
        attachAgentViewResumingBanner(panel);
        const state = getOrCreateViewState(sessionId, panel);
        bindHistoryViewport(sessionId, state);
        prepareAppServerControlForForeground(state);
        syncAgentTileComposer(
          panel,
          sessionId,
          state.snapshot,
          isSessionVisibleInTilingLayout(sessionId),
          (id) => {
            $focusedSessionId.set(id);
          },
        );
        await activateAgentView(sessionId, switched);
      }
    } finally {
      clearAgentViewResumingBanner(getTabPanel(sessionId, 'agent'));
      resumingSessions.delete(sessionId);
      setAppServerControlResuming(sessionId, false);
    }
  }
  return result;
}

export function resetAgentViewRuntimeForTests(): void {
  for (const [sessionId, state] of viewStates) {
    cancelDiscreteHistoryWheelAnimation(state);
    clearPendingHistoryRenderBatch(state);
    clearPendingHistoryViewportRender(state);
    if (state.historyRenderScheduled !== null) {
      window.cancelAnimationFrame(state.historyRenderScheduled);
    }
    if (state.busyIndicatorTickHandle !== null) {
      window.clearTimeout(state.busyIndicatorTickHandle);
    }
    if (state.historyNavigatorPreviewHandle !== null) {
      window.clearTimeout(state.historyNavigatorPreviewHandle);
    }
    if (state.historyNavigatorHydrateHandle !== null) {
      window.clearTimeout(state.historyNavigatorHydrateHandle);
    }
    dismissBtwCard(sessionId);
    state.disconnectStream?.();
    state.historyMeasurementObserver?.disconnect();
    state.historyObservedNodes?.clear();
    state.historyViewportResizeObserver?.disconnect();
    clearAgentTileComposerDraft(sessionId);
    clearAppServerControlTurnSessionState(sessionId);
    removeAgentSessionTools(sessionId);
    removeAppServerControlQuickSettingsSessionState(sessionId);
  }

  viewStates.clear();
  activationFlights.clear();
  resetAppServerControlHistoryTrace();
  appServerControlTurnLifecycleBound = false;
  document.removeEventListener('visibilitychange', handleAgentVisibilityChange);
  appServerControlActiveSessionBound = false;
  appServerControlSelectionGuardBound = false;
  appServerControlVisualViewportRecoveryBound = false;
  if (appServerControlVisualViewportRecoveryHandle !== null) {
    window.cancelAnimationFrame(appServerControlVisualViewportRecoveryHandle);
    appServerControlVisualViewportRecoveryHandle = null;
  }
  appServerControlSettingsRenderBound = false;
  appServerControlExistingPanelRecoveryBound = false;
}

/**
 * Exposes deterministic history fixtures so AppServerControl UI work can be iterated
 * and regression-tested without depending on a live agent runtime.
 */
export function inspectAppServerControlHistory(sessionId: string): Record<string, unknown> | null {
  const state = viewStates.get(sessionId);
  if (!state) return null;
  const pending = state.historyPendingJumpTargetIndex;
  return {
    active: $activeSessionId.get(),
    visible: isAppServerControlViewVisible(sessionId),
    canonicalCount: state.snapshot?.historyCount,
    windowStart: state.snapshot?.historyWindowStart,
    windowEnd: state.snapshot?.historyWindowEnd,
    requestedCount: state.historyWindowCount,
    retainedCount: state.historyEntries.length,
    summaryCounts: {
      items: state.snapshot?.items.length,
      requests: state.snapshot?.requests.length,
    },
    renderedCount: state.historyRenderedNodes.size,
    detachedNodeCount: state.historyRetainedNodes?.size ?? 0,
    observedNodeCount: state.historyObservedNodes?.size ?? 0,
    scrollRenderer: 'positioned-observer',

    renderedIds: [...state.historyRenderedNodes.keys()],
    nearbyTarget:
      pending === null
        ? []
        : state.historyEntries
            .filter((e) => Math.abs(e.order - 1 - pending) <= 2)
            .map((e) => ({ id: e.id, order: e.order })),
    pendingJump: pending,
    pendingAlign: state.historyPendingJumpAlign,
    navigatorAnchor: state.historyNavigatorAnchorIndex,
    mode: state.historyNavigatorMode,
    debug: state.debugScenarioActive,
    refreshInFlight: state.refreshInFlight,
    pendingWheelDeltaPx: state.historyPendingWheelDeltaPx,
    renderDirty: state.renderDirty,
    scheduled: state.historyRenderScheduled,
    batch: state.historyRenderBatchHandle,
  };
}
export function getAppServerControlDebugScenarioNames(): readonly AppServerControlDebugScenarioName[] {
  return APP_SERVER_CONTROL_DEBUG_SCENARIO_NAMES;
}

/**
 * Loads representative AppServerControl history into an existing session panel to
 * speed up conversation UX and CSS tuning without depending on a live agent runtime.
 */
export function showAppServerControlDebugScenario(sessionId: string, scenario = 'mixed'): boolean {
  ensureSessionWrapper(sessionId);
  setSessionAppServerControlAvailability(sessionId, true);
  const panel = getTabPanel(sessionId, 'agent');
  if (!panel) {
    return false;
  }

  ensureAgentViewSkeleton(sessionId, panel, (targetSessionId) => {
    void handleAppServerControlEscape(targetSessionId);
  });
  const state = getOrCreateViewState(sessionId, panel);
  state.panel = panel;
  bindHistoryViewport(sessionId, state);

  const debugScenario = buildAppServerControlDebugScenario(
    sessionId,
    normalizeAppServerControlDebugScenarioName(scenario),
    window.location.origin,
  );
  state.snapshot = debugScenario.snapshot;
  syncAppServerControlQuickSettingsFromHistory(state.snapshot, true);
  syncAppServerControlTurnExecutionState(sessionId, state.snapshot.currentTurn);
  state.historyWindowStart = debugScenario.snapshot.historyWindowStart;
  state.historyWindowCount =
    debugScenario.snapshot.historyWindowEnd - debugScenario.snapshot.historyWindowStart;
  state.historyWindowTargetCount = state.historyWindowCount;
  state.historyNavigatorAnchorIndex = debugScenario.snapshot.historyWindowStart;
  state.historyNavigatorVisibleCount = null;
  cancelHistoryNavigation(state);
  state.pendingHistoryPrependAnchor = null;
  state.pendingHistoryLayoutAnchor = null;
  state.historyReaderAnchor = null;
  state.historyReaderResizeMeasurementPending = false;
  state.debugScenarioActive = true;
  state.activationRunId += 1;
  state.streamConnected = true;
  state.refreshInFlight = false;
  state.historyViewportSyncPending = false;
  state.historyViewportSyncForcePending = false;
  state.activationState = 'ready';
  state.activationDetail = 'AppServerControl debug scenario loaded.';
  state.activationTrace = [];
  state.activationError = null;
  state.activationIssue = null;
  state.activationActionBusy = false;
  state.requestBusyIds.clear();
  state.historyWindowRevision = null;
  setHistoryScrollMode(state, 'browse');
  state.historyNavigatorMode = 'browse';
  state.historyNavigatorDragTargetIndex = null;
  switchTab(sessionId, 'agent');
  renderCurrentAgentView(sessionId, { immediate: true, force: true });
  return true;
}

async function activateAgentView(sessionId: string, alreadyAttached = false): Promise<void> {
  const state = viewStates.get(sessionId);
  if (!state || sessionId.startsWith('pending-')) return;
  const plan = planActivation(state, document.visibilityState === 'hidden', alreadyAttached);
  if (plan === 'defer') return;
  await runActivationFlight(activationFlights, sessionId, () =>
    activateAgentViewCore(sessionId, plan === 'already-attached'),
  );
}

function tryRestoreExistingAppServerControlHistory(
  sessionId: string,
  state: SessionAppServerControlViewState,
  activationRunId: number,
): Promise<boolean> {
  const session = getSession(sessionId);
  if (!session?.hasAppServerControlHistory && !session?.appServerControlResumeThreadId) {
    return Promise.resolve(false);
  }
  return tryLoadReadonlyAppServerControlHistory(sessionId, state, activationRunId);
}

function doesAgentViewLookBusy(state: {
  optimisticTurns: readonly unknown[];
  snapshot: { currentTurn: { state?: string | null } } | null;
}): boolean {
  if (state.optimisticTurns.length > 0) return true;
  const turnState = (state.snapshot?.currentTurn.state || '').toLowerCase();
  return (
    turnState === 'running' ||
    turnState === 'in_progress' ||
    turnState === 'starting' ||
    turnState === 'submitted'
  );
}

async function activateAgentViewCore(sessionId: string, alreadyAttached: boolean): Promise<void> {
  const state = viewStates.get(sessionId);
  if (!state) {
    return;
  }

  if (state.debugScenarioActive) {
    renderCurrentAgentView(sessionId);
    return;
  }

  if (state.snapshot && state.disconnectStream) {
    // Keep the composer intact while the existing Link subscription resumes.
    if (isRemoteSessionUnavailable(getSession(sessionId))) return;
    if (state.streamConnected && !state.needsForegroundRefresh) {
      renderCurrentAgentView(sessionId, { immediate: true });
      if (
        (state.historyAutoScrollPinned && state.snapshot.hasNewerHistory) ||
        doesAgentViewLookBusy(state)
      ) {
        void refreshAppServerControlSnapshot(sessionId, { latestWindow: true });
      }
      return;
    }
  }
  state.needsForegroundRefresh = false;

  state.activationRunId += 1;
  const activationRunId = state.activationRunId;
  setAppServerControlStartupFailed(sessionId, false);

  const hasExistingHistory = state.snapshot !== null;
  if (hasExistingHistory) {
    await resumeAppServerControlFromHistory(sessionId, state, activationRunId);
    return;
  }

  state.snapshot = null;
  state.streamConnected = false;
  disconnectAppServerControlQuickSettingsRuntime(sessionId);
  state.activationTrace = [];
  state.activationError = null;
  state.activationIssue = null;
  setActivationState(
    state,
    'opening',
    appServerControlText(
      'appServerControl.activation.opening.detail',
      'AppServerControl pane opened. Preparing AppServerControl runtime attach.',
    ),
    appServerControlText(
      'appServerControl.activation.opening.summary',
      'AppServerControl pane opened.',
    ),
    appServerControlText(
      'appServerControl.activation.opening.body',
      'tlbx is opening the AppServerControl conversation surface for this session.',
    ),
  );
  setActivationState(
    state,
    'attaching',
    appServerControlText(
      'appServerControl.activation.attaching.detail',
      'Requesting AppServerControl runtime attach.',
    ),
    appServerControlText(
      'appServerControl.activation.attaching.summary',
      'Attaching AppServerControl runtime.',
    ),
    appServerControlText(
      'appServerControl.activation.attaching.body',
      'Starting or reconnecting the backend-owned AppServerControl runtime for this session.',
    ),
  );
  renderCurrentAgentView(sessionId);

  if (
    !alreadyAttached &&
    (await tryActivateWithExistingHistory(sessionId, state, activationRunId))
  ) {
    return;
  }

  await connectAppServerControlHistory(sessionId, state, activationRunId, alreadyAttached);
}

async function tryActivateWithExistingHistory(
  sessionId: string,
  state: SessionAppServerControlViewState,
  activationRunId: number,
): Promise<boolean> {
  const session = getSession(sessionId);
  if (!session?.hasAppServerControlHistory && !session?.appServerControlResumeThreadId) {
    return false;
  }
  // Overlap backend attach with the initial readonly history window fetch
  // so messages render immediately and live stream opens without a second full fetch.
  const attachPromise = attachSessionAppServerControl(sessionId).then(
    () => ({ ok: true as const }),
    (error: unknown) => ({ ok: false as const, error }),
  );
  const restoredReadonlyHistory = await tryRestoreExistingAppServerControlHistory(
    sessionId,
    state,
    activationRunId,
  );
  ensureAppServerControlActivationIsCurrent(state, activationRunId);
  if (restoredReadonlyHistory) {
    renderCurrentAgentView(sessionId, { immediate: true });
    await resumeAppServerControlFromHistory(sessionId, state, activationRunId, attachPromise);
    return true;
  }
  const attachOutcome = await attachPromise;
  ensureAppServerControlActivationIsCurrent(state, activationRunId);
  if (attachOutcome.ok) {
    await connectAppServerControlHistory(sessionId, state, activationRunId, true);
    return true;
  }
  return false;
}

async function connectAppServerControlHistory(
  sessionId: string,
  state: SessionAppServerControlViewState,
  activationRunId: number,
  alreadyAttached: boolean,
): Promise<void> {
  try {
    if (!alreadyAttached) {
      await attachSessionAppServerControl(sessionId);
      ensureAppServerControlActivationIsCurrent(state, activationRunId);
    }
    setActivationState(
      state,
      'waiting-history-window',
      appServerControlText(
        'appServerControl.activation.waitingSnapshot.detail',
        'AppServerControl runtime accepted the attach request.',
      ),
      appServerControlText(
        'appServerControl.activation.waitingSnapshot.summary',
        'AppServerControl runtime attached.',
      ),
      appServerControlText(
        'appServerControl.activation.waitingSnapshot.body',
        'Waiting for the first canonical AppServerControl history window from tlbx.',
      ),
    );
    renderCurrentAgentView(sessionId);

    const snapshot = await waitForInitialAppServerControlSnapshot(
      sessionId,
      state,
      activationRunId,
    );
    ensureAppServerControlActivationIsCurrent(state, activationRunId);

    state.snapshot = snapshot;
    syncAppServerControlTurnExecutionState(sessionId, snapshot.currentTurn);
    state.streamConnected = false;
    disconnectAppServerControlQuickSettingsRuntime(sessionId);
    syncAppServerControlQuickSettingsFromHistory(snapshot, false);
    markAcpSessionReady(sessionId);
    renderCurrentAgentView(sessionId, { immediate: true });
    openLiveAppServerControlStream(sessionId, snapshot.latestSequence);
  } catch (error) {
    if (state.activationRunId !== activationRunId || isStaleAppServerControlActivationError(error))
      return;
    if (document.hidden) {
      planActivation(state, true, alreadyAttached);
      return;
    }
    failPendingAcpLaunch(sessionId, error);
    log.warn(() => `Failed to activate AppServerControl for ${sessionId}: ${String(error)}`);
    const restoredFallbackHistory = await tryLoadReadonlyAppServerControlHistory(
      sessionId,
      state,
      activationRunId,
    );
    ensureAppServerControlActivationIsCurrent(state, activationRunId);
    if (restoredFallbackHistory) {
      log.warn(
        () =>
          `AppServerControl attach failed for ${sessionId}, but canonical history was restored.`,
      );
      appendActivationTrace(
        state,
        'warning',
        'history-restored',
        appServerControlText(
          'appServerControl.activation.historyRestored.summary',
          'Canonical AppServerControl history restored.',
        ),
        appServerControlText(
          'appServerControl.activation.historyRestored.body',
          'tlbx recovered canonical AppServerControl history after the initial attach failed, so it is retrying the live attach automatically.',
        ),
      );
      await resumeAppServerControlFromHistory(sessionId, state, activationRunId);
      return;
    }

    state.activationError = describeError(error);
    state.activationIssue = classifyAppServerControlActivationIssue(error, Boolean(state.snapshot));
    setAppServerControlStartupFailed(sessionId, true);
    setActivationState(
      state,
      'failed',
      appServerControlText(
        'appServerControl.activation.startupFailed.detail',
        'AppServerControl startup failed before the first stable history window became available.',
      ),
      appServerControlText(
        'appServerControl.activation.startupFailed.summary',
        'AppServerControl startup failed.',
      ),
      state.activationError,
      'attention',
    );
    if (shouldShowAppServerControlDevErrorDialog(state.activationIssue)) {
      showDevErrorDialog({
        title: appServerControlText(
          'appServerControl.error.openTitle',
          'AppServerControl failed to open',
        ),
        context: `AppServerControl activation failed for session ${sessionId}`,
        error,
      });
    }
    renderCurrentAgentView(sessionId);
  }
}

async function resumeAppServerControlFromHistory(
  sessionId: string,
  state: SessionAppServerControlViewState,
  activationRunId: number,
  inFlightAttach?: Promise<{ ok: true } | { ok: false; error: unknown }>,
): Promise<void> {
  ensureAppServerControlActivationIsCurrent(state, activationRunId);
  closeAppServerControlStream(sessionId);
  state.activationIssue = null;
  state.activationError = null;
  setActivationState(
    state,
    'attaching',
    'Reconnecting live history.',
    'Reconnecting live history.',
    '',
  );
  renderCurrentAgentView(sessionId);

  try {
    if (inFlightAttach) {
      const outcome = await inFlightAttach;
      if (!outcome.ok) throw outcome.error;
    } else {
      await attachSessionAppServerControl(sessionId);
    }
    ensureAppServerControlActivationIsCurrent(state, activationRunId);
    if (!inFlightAttach || !state.snapshot) {
      await refreshAppServerControlSnapshot(sessionId, {
        latestWindow: state.historyAutoScrollPinned,
      });
      ensureAppServerControlActivationIsCurrent(state, activationRunId);
    }
    openLiveAppServerControlStream(sessionId, state.snapshot?.latestSequence ?? 0);
  } catch (error) {
    if (isStaleAppServerControlActivationError(error)) {
      return;
    }

    if (state.activationRunId !== activationRunId) return;
    if (document.hidden) {
      planActivation(state, true, false);
      return;
    }
    log.warn(() => `Failed to resume AppServerControl for ${sessionId}: ${String(error)}`);
    failLiveActivation(state, error);
    setAppServerControlStartupFailed(sessionId, true);
    renderCurrentAgentView(sessionId);
  }
}

async function tryLoadReadonlyAppServerControlHistory(
  sessionId: string,
  state: SessionAppServerControlViewState,
  activationRunId: number,
): Promise<boolean> {
  try {
    state.historyWindowTargetCount = resolveAppServerControlHistoryWindowTargetCount(
      state.historyViewport,
      APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE,
      state.historyObservedHeights.values(),
    );
    const windowRevision = issueHistoryWindowRevision(sessionId, state);
    const snapshot = await requestAppServerControlHistoryWindow(
      sessionId,
      state,
      undefined,
      state.historyWindowTargetCount,
      windowRevision,
    );
    ensureAppServerControlActivationIsCurrent(state, activationRunId);
    const hasSnapshotHistory = hasRenderableAppServerControlHistory(snapshot);
    if (!hasSnapshotHistory) {
      return false;
    }

    if (!applyFetchedAppServerControlHistoryWindow(sessionId, state, snapshot)) return false;
    state.streamConnected = false;
    disconnectAppServerControlQuickSettingsRuntime(sessionId);
    state.activationTrace = [];
    return true;
  } catch (error) {
    log.warn(
      () => `Failed to load AppServerControl history fallback for ${sessionId}: ${String(error)}`,
    );
    return false;
  }
}

function getOrCreateViewState(
  sessionId: string,
  panel: HTMLDivElement,
): SessionAppServerControlViewState {
  const existing = viewStates.get(sessionId);
  if (existing) {
    return existing;
  }

  const initialHistoryWindowCount = resolveAppServerControlHistoryWindowTargetCount(
    panel.querySelector<HTMLDivElement>('[data-agent-field="history"]'),
    APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE,
  );

  const created: SessionAppServerControlViewState = {
    panel,
    snapshot: null,
    debugScenarioActive: false,
    activationRunId: 0,
    streamGeneration: 0,
    historyViewport: null,
    historyProgressNav: null,
    historyProgressThumb: null,
    historyEntries: [],
    historyWindowStart: 0,
    historyWindowCount: initialHistoryWindowCount,
    historyWindowTargetCount: initialHistoryWindowCount,
    historyViewportSyncPending: false,
    historyViewportSyncForcePending: false,
    historyViewportSyncQueuedDuringRefresh: false,
    historyViewportSyncSuppressUntil: 0,
    disconnectStream: null,
    streamConnected: false,
    refreshInFlight: false,
    requestBusyIds: new Set<string>(),
    requestDraftAnswersById: {},
    requestQuestionIndexById: {},
    historyScrollMode: 'follow',
    historyAutoScrollPinned: true,
    historyLastScrollMetrics: null,
    historyLastUserScrollIntentAt: 0,
    historyLastUserScrollDirection: 0,
    historyPendingWheelDeltaPx: 0,
    historyLastVoidSyncScrollTop: null,
    historyWindowRevision: null,
    historyWindowViewportWidth: null,
    historyNavigatorMode: 'follow-live',
    historyNavigatorGeneration: 0,
    historyNavigatorAnchorIndex: null,
    historyNavigatorVisibleCount: null,
    historyNavigatorDragTargetIndex: null,
    historyNavigatorDragMapping: null,
    historyNavigatorQueuedTargetIndex: null,
    historyNavigatorQueuedRequestKind: null,
    historyNavigatorPreviewHandle: null,
    historyNavigatorHydrateHandle: null,
    historyNavigatorLastPreviewRequestAt: 0,
    historyPendingJumpTargetIndex: null,
    historyPendingJumpAlign: null,
    historyJumpTargetEntryId: null,
    historyRenderScheduled: null,
    historyRenderBatchHandle: null,
    activationState: 'idle',
    activationDetail: '',
    activationTrace: [],
    activationError: null,
    activationIssue: null,
    activationActionBusy: false,
    optimisticTurns: consumeTransferredOptimisticTurns(sessionId),
    renderDirty: false,
    historyMarkdownCache: new Map<string, HistoryMarkdownCacheEntry>(),
    historyRenderedNodes: new Map<string, HistoryRenderedNode>(),
    historyMeasuredHeights: new Map<string, number>(),
    historyObservedHeights: new Map<string, number>(),
    historyMeasuredHeightsByBucket: new Map<number, Map<string, number>>(),
    historyObservedHeightsByBucket: new Map<number, Map<string, number>>(),
    historyObservedHeightSamplesByBucket: new Map<number, Map<string, number[]>>(),
    historyMeasuredWidthBucket: 0,
    historyMeasurementObserver: null,
    historyViewportResizeObserver: null,
    historyViewportSize: null,
    historyReaderAnchor: null,
    historyReaderResizeMeasurementPending: false,
    historyLeadingPlaceholders: [],
    historyTrailingPlaceholders: [],
    pendingHistoryPrependAnchor: null,
    pendingHistoryLayoutAnchor: null,
    historyLastVirtualWindowKey: null,
    historyExpandedEntries: new Set<string>(),
    runtimeStats: null,
    busyIndicatorTickHandle: null,
    lastLiveUpdateAtMs: Date.now(),
    lastStaleWatchdogProbeAtMs: 0,
    completedTurnDurationEntries: new Map<string, AppServerControlHistoryEntry>(),
  };

  viewStates.set(sessionId, created);
  return created;
}

function syncHistoryProgressNavigator(
  sessionId: string,
  options: { refreshAnchorFromViewport?: boolean; refreshVisibleRange?: boolean } = {},
): void {
  historyRender.syncViewportOffset(sessionId, options);
}

function resolveHistoryWheelDeltaYPx(event: WheelEvent, viewport: HTMLDivElement): number {
  if (event.deltaMode === 1) {
    return event.deltaY * HISTORY_WHEEL_LINE_DELTA_PX;
  }

  if (event.deltaMode === 2) {
    return event.deltaY * Math.max(1, viewport.clientHeight);
  }

  return event.deltaY;
}

function prefersReducedHistoryWheelMotion(): boolean {
  return (
    typeof window !== 'undefined' &&
    typeof window.matchMedia === 'function' &&
    window.matchMedia('(prefers-reduced-motion: reduce)').matches
  );
}

function scheduleDiscreteHistoryWheelAnimation(
  sessionId: string,
  viewport: HTMLDivElement,
  onScrollStep: () => void,
): void {
  const current = viewStates.get(sessionId);
  if (!current || current.historyViewport !== viewport || current.historyWheelAnimFrame != null) {
    return;
  }

  const stepFrame = (timestampMs: number) => {
    const active = viewStates.get(sessionId);
    if (!active || active.historyViewport !== viewport) return;
    active.historyWheelAnimFrame = null;
    const remaining = active.historyWheelRemainingPx ?? 0;
    if (remaining === 0) {
      active.historyWheelLastFrameAt = 0;
      return;
    }

    const lastAt = active.historyWheelLastFrameAt ?? 0;
    const dtMs = lastAt > 0 ? timestampMs - lastAt : 16.67;
    active.historyWheelLastFrameAt = timestampMs;
    active.historyLastUserScrollIntentAt = Date.now();

    const step = applyHistoryWheelStep({
      viewport,
      remainingPx: remaining,
      dtMs,
      reducedMotion: prefersReducedHistoryWheelMotion(),
      hasOlderHistory: active.snapshot?.hasOlderHistory === true,
      hasNewerHistory: active.snapshot?.hasNewerHistory === true,
    });
    active.historyWheelRemainingPx = step.nextRemainingPx;
    if (step.overflowDeltaPx !== 0) {
      active.historyPendingWheelDeltaPx = step.overflowDeltaPx;
    }
    if (step.appliedPx !== 0 || step.overflowDeltaPx !== 0) {
      onScrollStep();
    }
    if (!step.done && (active.historyWheelRemainingPx ?? 0) !== 0) {
      active.historyWheelAnimFrame = window.requestAnimationFrame(stepFrame);
    } else {
      active.historyWheelLastFrameAt = 0;
    }
  };

  current.historyWheelLastFrameAt = 0;
  current.historyWheelAnimFrame = window.requestAnimationFrame(stepFrame);
}

function resolveHistoryWheelAction(
  event: WheelEvent,
  viewport: HTMLDivElement,
  current: SessionAppServerControlViewState | undefined,
): { useDiscretePixelWheel: boolean; deltaYPx: number } | null {
  if (
    event.shiftKey ||
    event.ctrlKey ||
    event.metaKey ||
    event.defaultPrevented ||
    event.deltaY === 0
  ) {
    return null;
  }
  const classification = classifyHistoryWheelInput(
    event,
    Date.now(),
    current?.historyWheelLastTrackpadAt ?? 0,
  );
  if (current) {
    current.historyWheelLastTrackpadAt = classification.nextLastTrackpadAtMs;
  }
  const useDiscretePixelWheel =
    classification.mode === 'discrete' &&
    current !== undefined &&
    !hasScrollableVerticalAncestor(event.target, viewport, event.deltaY);
  const deltaYPx = useDiscretePixelWheel
    ? resolveDiscreteHistoryWheelDeltaPx(event, viewport.clientHeight)
    : resolveHistoryWheelDeltaYPx(event, viewport);
  return deltaYPx === 0 ? null : { useDiscretePixelWheel, deltaYPx };
}

function traceFastHistoryWheel(
  sessionId: string,
  viewport: HTMLDivElement,
  deltaYPx: number,
): void {
  const fastWheelThresholdPx = Math.max(
    HISTORY_FAST_WHEEL_DELTA_MIN_PX,
    Math.round(Math.max(1, viewport.clientHeight) * 0.75),
  );
  if (Math.abs(deltaYPx) < fastWheelThresholdPx) return;
  const snapshot = viewStates.get(sessionId)?.snapshot;
  traceAppServerControlHistoryScroll({
    sessionId,
    reason: 'fast-wheel',
    scrollTop: viewport.scrollTop,
    clientHeight: viewport.clientHeight,
    scrollHeight: viewport.scrollHeight,
    deltaYPx,
    historyWindowStart: snapshot?.historyWindowStart,
    historyWindowEnd: snapshot?.historyWindowEnd,
    historyCount: snapshot?.historyCount,
  });
}

function resolveHistoryJumpAlign(
  state: SessionAppServerControlViewState,
  absoluteIndex: number,
): 'top' | 'center' | 'bottom' {
  const historyCount = resolveCanonicalHistoryCount(state.snapshot);
  if (absoluteIndex <= 0) {
    return 'top';
  }

  if (historyCount > 0 && absoluteIndex >= historyCount - 1) {
    return 'bottom';
  }

  return 'center';
}

function isHistoryIndexInsideCurrentWindow(
  state: SessionAppServerControlViewState,
  absoluteIndex: number,
): boolean {
  const snapshot = state.snapshot;
  if (!snapshot) {
    return false;
  }

  return absoluteIndex >= snapshot.historyWindowStart && absoluteIndex < snapshot.historyWindowEnd;
}

function queueHistoryNavigatorRequest(
  state: SessionAppServerControlViewState,
  targetIndex: number,
  kind: 'preview' | 'hydrate',
): void {
  state.historyNavigatorQueuedTargetIndex = targetIndex;
  state.historyNavigatorQueuedRequestKind =
    kind === 'hydrate' || state.historyNavigatorQueuedRequestKind === 'hydrate'
      ? 'hydrate'
      : 'preview';
}

function resolveCenteredHistoryWindowStart(
  historyCount: number,
  targetIndex: number,
  count: number,
): number {
  if (historyCount <= 0 || count <= 0) {
    return 0;
  }

  const clampedCount = Math.max(1, Math.min(historyCount, count));
  return Math.max(
    0,
    Math.min(targetIndex - Math.floor(clampedCount / 2), historyCount - clampedCount),
  );
}

async function requestHistoryNavigatorWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
  targetIndex: number,
  kind: 'preview' | 'hydrate',
): Promise<void> {
  const historyCount = resolveCanonicalHistoryCount(state.snapshot);
  if (!state.snapshot || historyCount <= 0) {
    cancelHistoryNavigation(state);
    return;
  }
  const generation = state.historyNavigatorGeneration;
  const clampedTargetIndex = Math.max(0, Math.min(historyCount - 1, targetIndex));
  const desiredCount =
    kind === 'preview'
      ? Math.min(historyCount, HISTORY_NAVIGATOR_PREVIEW_COUNT)
      : resolveAppServerControlHistoryWindowTargetCount(
          state.historyViewport,
          Math.max(APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE, state.historyWindowCount),
          state.historyObservedHeights.values(),
        );
  const requestCount = Math.max(1, Math.min(historyCount, desiredCount));
  const requestStart = resolveCenteredHistoryWindowStart(
    historyCount,
    clampedTargetIndex,
    requestCount,
  );
  const alreadyMaterialized =
    isHistoryIndexInsideCurrentWindow(state, clampedTargetIndex) &&
    state.historyWindowCount >= requestCount;

  state.historyPendingWheelDeltaPx = 0;
  setHistoryJumpTarget(
    state,
    clampedTargetIndex,
    resolveHistoryJumpAlign(state, clampedTargetIndex),
  );
  if (kind === 'hydrate') {
    state.historyWindowTargetCount = requestCount;
  }

  if (alreadyMaterialized) {
    clearQueuedHistoryNavigatorRequest(state);
    if (kind === 'hydrate') {
      settleHistoryNavigation(state, generation, clampedTargetIndex, true);
    }
    renderHistoryViewportNow(sessionId, state);
    return;
  }

  if (
    state.refreshInFlight ||
    state.historyPendingViewportSnapshot ||
    state.historyViewportCommitPending
  ) {
    queueHistoryNavigatorRequest(state, clampedTargetIndex, kind);
    return;
  }

  await fetchNavigatorWindow(
    sessionId,
    state,
    generation,
    clampedTargetIndex,
    kind,
    requestStart,
    requestCount,
  );
}

async function fetchNavigatorWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
  generation: number,
  clampedTargetIndex: number,
  kind: 'preview' | 'hydrate',
  requestStart: number,
  requestCount: number,
): Promise<void> {
  let applied = false;
  if (kind === 'preview') {
    state.historyNavigatorLastPreviewRequestAt = Date.now();
  }
  state.refreshInFlight = true;
  try {
    const windowRevision = issueHistoryWindowRevision(sessionId, state);
    const nextSnapshot = await requestAppServerControlHistoryWindow(
      sessionId,
      state,
      requestStart,
      requestCount,
      windowRevision,
    );
    traceAppServerControlHistoryFetch(
      sessionId,
      nextSnapshot,
      kind === 'preview' ? 'drag-preview' : 'jump',
    );
    if (
      viewStates.get(sessionId) !== state ||
      generation !== state.historyNavigatorGeneration ||
      state.historyPendingJumpTargetIndex !== clampedTargetIndex
    )
      return;
    applied = applyFetchedAppServerControlHistoryWindow(sessionId, state, nextSnapshot);
  } catch (error) {
    log.warn(
      () =>
        `Failed to ${kind === 'preview' ? 'preview' : 'jump'} AppServerControl history for ${sessionId}: ${String(error)}`,
    );
  } finally {
    if (kind === 'hydrate') settleHistoryNavigation(state, generation, clampedTargetIndex, applied);
    if (applied) {
      state.historyViewportSyncPending = false;
      state.historyViewportSyncQueuedDuringRefresh = false;
      renderCurrentAgentView(sessionId, { immediate: kind === 'preview' });
    }
    finishHistoryRefresh(sessionId, state);
  }
}

function finishHistoryRefresh(sessionId: string, state: SessionAppServerControlViewState): void {
  state.refreshInFlight = false;
  if (
    viewStates.get(sessionId) !== state ||
    state.historyPendingViewportSnapshot ||
    state.historyViewportCommitPending
  )
    return;
  flushHistoryRequests(sessionId, state);
}

function flushHistoryRequests(sessionId: string, state: SessionAppServerControlViewState): void {
  if (
    state.refreshInFlight ||
    document.hidden ||
    !isAppServerControlViewVisible(sessionId) ||
    state.historyViewport?.clientHeight === 0
  )
    return;
  if (
    !flushQueuedHistoryNavigatorRequest(sessionId, state) &&
    !flushQueuedRefreshViewportSync(sessionId, state)
  ) {
    flushPendingHistoryWindowViewportSync(sessionId, state);
  }
}

function flushQueuedHistoryNavigatorRequest(
  sessionId: string,
  state: SessionAppServerControlViewState,
): boolean {
  const targetIndex = state.historyNavigatorQueuedTargetIndex;
  const requestKind = state.historyNavigatorQueuedRequestKind;
  if (targetIndex === null || requestKind === null) {
    return false;
  }

  clearQueuedHistoryNavigatorRequest(state);
  void requestHistoryNavigatorWindow(sessionId, state, targetIndex, requestKind);
  return true;
}

function primeHistoryNavigatorPreview(
  sessionId: string,
  state: SessionAppServerControlViewState,
  targetIndex: number,
  flushNow = false,
): void {
  clearHistoryNavigatorHydrateTimer(state);
  setHistoryJumpTarget(state, targetIndex, resolveHistoryJumpAlign(state, targetIndex));

  if (flushNow || isHistoryIndexInsideCurrentWindow(state, targetIndex)) {
    clearHistoryNavigatorPreviewTimer(state);
    void requestHistoryNavigatorWindow(sessionId, state, targetIndex, 'preview');
    return;
  }

  const now = Date.now();
  const remainingMs = Math.max(
    0,
    HISTORY_NAVIGATOR_PREVIEW_THROTTLE_MS - (now - state.historyNavigatorLastPreviewRequestAt),
  );
  if (remainingMs === 0 && state.historyNavigatorPreviewHandle === null) {
    state.historyNavigatorLastPreviewRequestAt = now;
    void requestHistoryNavigatorWindow(sessionId, state, targetIndex, 'preview');
    return;
  }

  if (state.historyNavigatorPreviewHandle !== null) {
    return;
  }

  state.historyNavigatorPreviewHandle = window.setTimeout(() => {
    const current = viewStates.get(sessionId);
    if (!current) {
      return;
    }

    current.historyNavigatorPreviewHandle = null;
    current.historyNavigatorLastPreviewRequestAt = Date.now();
    const latestTargetIndex =
      current.historyNavigatorDragTargetIndex ?? current.historyNavigatorAnchorIndex ?? targetIndex;
    void requestHistoryNavigatorWindow(sessionId, current, latestTargetIndex, 'preview');
  }, remainingMs);
}

function scheduleHistoryNavigatorHydration(
  sessionId: string,
  state: SessionAppServerControlViewState,
  targetIndex: number,
): void {
  clearHistoryNavigatorHydrateTimer(state);
  state.historyNavigatorHydrateHandle = window.setTimeout(() => {
    const current = viewStates.get(sessionId);
    if (current !== state || current.historyNavigatorMode !== 'settling') return;
    current.historyNavigatorHydrateHandle = null;
    void requestHistoryNavigatorWindow(sessionId, current, targetIndex, 'hydrate');
  }, HISTORY_NAVIGATOR_HYDRATE_IDLE_MS);
}

function enterHistoryFollowLive(sessionId: string, state: SessionAppServerControlViewState): void {
  cancelDiscreteHistoryWheelAnimation(state);
  state.historyPendingWheelDeltaPx = 0;
  cancelHistoryNavigation(state);
  state.historyViewportSyncPending = false;
  state.historyViewportSyncForcePending = false;
  state.historyViewportSyncQueuedDuringRefresh = false;
  state.historyViewportSyncSuppressUntil = 0;
  state.historyNavigatorMode = 'follow-live';
  state.historyNavigatorDragTargetIndex = null;
  setHistoryScrollMode(state, 'follow');
  syncHistoryProgressNavigator(sessionId);
  if (state.snapshot?.hasNewerHistory) {
    void loadLatestAppServerControlHistoryWindow(sessionId, state);
    return;
  }

  const reduceMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  historyRender.scrollHistoryToBottom(sessionId, reduceMotion ? 'instant' : 'smooth');
  void fillHistoryViewportIfNeeded(sessionId, state);
}

function bindHistoryViewport(sessionId: string, state: SessionAppServerControlViewState): void {
  const viewport = state.panel.querySelector<HTMLDivElement>('[data-agent-field="history"]');
  state.historyViewport = viewport;
  state.historyProgressNav = state.panel.querySelector<HTMLDivElement>(
    '[data-agent-field="history-progress-nav"]',
  );
  state.historyProgressThumb = state.panel.querySelector<HTMLDivElement>(
    '[data-agent-field="history-progress-thumb"]',
  );
  if (state.historyProgressNav) {
    if (typeof state.historyProgressNav.removeAttribute === 'function') {
      state.historyProgressNav.removeAttribute('hidden');
    }
    state.historyProgressNav.hidden = false;
  }
  if (!viewport) {
    return;
  }

  viewport.style.overflow = 'hidden auto';
  syncHistoryProgressNavigator(sessionId);

  state.historyViewportSize ??= {
    width: viewport.clientWidth,
    height: viewport.clientHeight,
  };
  if (typeof ResizeObserver === 'function') {
    state.historyViewportResizeObserver ??= new ResizeObserver(() => {
      const current = viewStates.get(sessionId);
      const currentViewport = current?.historyViewport;
      if (!current || !currentViewport) {
        return;
      }

      if (!prepareHistoryViewportResize(current)) return;

      current.historyLastScrollMetrics = historyRender.readHistoryScrollMetrics(
        currentViewport,
        current,
      );
      current.historyWindowTargetCount = resolveAppServerControlHistoryWindowTargetCount(
        currentViewport,
        Math.max(APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE, current.historyWindowCount),
        current.historyObservedHeights.values(),
      );
      syncHistoryProgressNavigator(sessionId, { refreshVisibleRange: true });
      syncLiveHistoryWindowViewport(sessionId, current);
      if (current.renderDirty) {
        renderHistoryViewportNow(sessionId, current);
      } else {
        scheduleHistoryRender(sessionId);
      }
    });
    state.historyViewportResizeObserver.observe(viewport);
  }

  if (viewport.dataset.appServerControlScrollBound === 'true') {
    return;
  }

  viewport.dataset.appServerControlScrollBound = 'true';
  let lastTouchClientY: number | null = null;
  // Use one frame for the wheel input and the resulting native scroll.
  // A clamped edge or a throttled iframe may never emit the scroll event.
  let scrollFrame: number | null = null;
  const queueViewportFrame = () => {
    if (scrollFrame !== null) return;
    scrollFrame = window.requestAnimationFrame(() => {
      scrollFrame = null;
      if (viewStates.get(sessionId)?.historyViewport === viewport) handleViewportScroll();
    });
  };
  const markUserScrollIntent = (direction: -1 | 0 | 1 = 0, releaseJump = true, wheel = false) => {
    const current = viewStates.get(sessionId);
    if (!current) {
      return;
    }

    const now = Date.now();
    if (
      !wheel ||
      now - current.historyLastUserScrollIntentAt > USER_HISTORY_SCROLL_INTENT_WINDOW_MS
    )
      current.historyPendingWheelDeltaPx = 0;
    current.historyLastUserScrollIntentAt = now;
    if (releaseJump) cancelHistoryNavigation(current);
    if (direction !== 0) {
      current.historyLastUserScrollDirection = direction;
      current.pendingHistoryPrependAnchor = null;
      current.pendingHistoryLayoutAnchor = null;
    }
    current.historyViewportSyncSuppressUntil = 0;
    // At a clamped edge there may be no further scroll event. A fresh downward
    // input at the real live end is still an explicit request to follow.
    if (
      direction > 0 &&
      current.snapshot?.hasNewerHistory === false &&
      current.historyViewport &&
      isScrollContainerNearBottom(current.historyViewport)
    ) {
      setHistoryScrollMode(current, 'follow');
      current.historyNavigatorMode = 'follow-live';
      historyRender.renderScrollToBottomControl(current.panel, current);
    }
  };
  const detachFollowForExplicitBrowseIntent = () => {
    const current = viewStates.get(sessionId);
    if (
      !current ||
      !current.historyAutoScrollPinned ||
      current.pendingHistoryPrependAnchor !== null ||
      current.pendingHistoryLayoutAnchor !== null
    ) {
      return;
    }

    setHistoryScrollMode(current, 'browse');
    // Stop an in-flight "back to bottom" animation before native browsing.
    // Merely changing the mode leaves the browser's animator moving the reader.
    const currentViewport = current.historyViewport;
    if (currentViewport) {
      currentViewport.scrollTo({ top: currentViewport.scrollTop, behavior: 'instant' });
      current.historyLastScrollMetrics = historyRender.readHistoryScrollMetrics(
        currentViewport,
        current,
      );
    }
    current.historyNavigatorMode = 'browse';
    current.historyNavigatorDragTargetIndex = null;
    historyRender.renderScrollToBottomControl(current.panel, current);
  };
  const stepViewportScroll = (deltaPx: number) => {
    const current = viewStates.get(sessionId);
    const currentViewport = current?.historyViewport;
    if (!current || !currentViewport) {
      return;
    }

    currentViewport.scrollTop = Math.max(
      0,
      Math.min(
        currentViewport.scrollHeight - currentViewport.clientHeight,
        currentViewport.scrollTop + deltaPx,
      ),
    );
    queueViewportFrame();
  };
  viewport.addEventListener(
    'wheel',
    (event) => {
      // Shift+wheel pans wide code and tables horizontally in the browser.
      const current = viewStates.get(sessionId);
      const action = resolveHistoryWheelAction(event, viewport, current);
      if (!action) return;
      const { useDiscretePixelWheel, deltaYPx } = action;
      if (useDiscretePixelWheel) event.preventDefault();
      else cancelDiscreteHistoryWheelAnimation(current);
      markUserScrollIntent(deltaYPx < 0 ? -1 : 1, true, true);
      if (current && !useDiscretePixelWheel) retainHistoryWheelOverflow(current, deltaYPx);
      traceFastHistoryWheel(sessionId, viewport, deltaYPx);
      if (deltaYPx < 0) detachFollowForExplicitBrowseIntent();
      if (useDiscretePixelWheel && current) {
        current.historyWheelRemainingPx = queueDiscreteHistoryWheelDelta(
          current.historyWheelRemainingPx ?? 0,
          deltaYPx,
          viewport.clientHeight,
        );
        scheduleDiscreteHistoryWheelAnimation(sessionId, viewport, handleViewportScroll);
        return;
      }
      queueViewportFrame();
    },
    { passive: false },
  );
  viewport.addEventListener(
    'touchstart',
    (event) => {
      cancelDiscreteHistoryWheelAnimation(viewStates.get(sessionId));
      markUserScrollIntent();
      lastTouchClientY = event.touches[0]?.clientY ?? null;
    },
    { passive: true },
  );
  viewport.addEventListener(
    'touchmove',
    (event) => {
      const nextTouchClientY = event.touches[0]?.clientY ?? null;
      const touchDirection =
        typeof nextTouchClientY === 'number' && typeof lastTouchClientY === 'number'
          ? nextTouchClientY > lastTouchClientY + 1
            ? -1
            : nextTouchClientY < lastTouchClientY - 1
              ? 1
              : 0
          : 0;
      markUserScrollIntent(touchDirection);
      if (
        typeof nextTouchClientY === 'number' &&
        typeof lastTouchClientY === 'number' &&
        nextTouchClientY > lastTouchClientY + 1
      ) {
        detachFollowForExplicitBrowseIntent();
      }
      lastTouchClientY = nextTouchClientY;
    },
    { passive: true },
  );
  viewport.addEventListener(
    'touchend',
    () => {
      lastTouchClientY = null;
    },
    { passive: true },
  );
  viewport.addEventListener(
    'touchcancel',
    () => {
      lastTouchClientY = null;
    },
    { passive: true },
  );
  viewport.addEventListener(
    'pointerdown',
    () => {
      cancelDiscreteHistoryWheelAnimation(viewStates.get(sessionId));
      markUserScrollIntent();
    },
    { passive: true },
  );
  /* eslint-disable complexity -- key-driven index scrolling intentionally handles the compact browse command set in one place. */
  viewport.addEventListener('keydown', (event) => {
    if (
      event.defaultPrevented ||
      (event.target instanceof HTMLElement &&
        (event.target.isContentEditable || event.target.closest('input, textarea, select')))
    ) {
      return;
    }
    const navigationDirection =
      event.key === 'ArrowUp' || event.key === 'PageUp' || event.key === 'Home'
        ? -1
        : event.key === 'ArrowDown' || event.key === 'PageDown' || event.key === 'End'
          ? 1
          : 0;
    if (navigationDirection === 0) return;
    cancelDiscreteHistoryWheelAnimation(viewStates.get(sessionId));
    markUserScrollIntent(navigationDirection);
    event.preventDefault();
    const style = getComputedStyle(viewport);
    const lineHeight = parseFloat(style.lineHeight) || parseFloat(style.fontSize) * 1.2;
    const keyboardStepPx = Math.max(1, Math.round(lineHeight * 2));
    const pageHeight = viewport.clientHeight;
    const pageStepPx = Math.max(1, pageHeight - Math.min(keyboardStepPx, pageHeight / 4));
    if (event.key === 'ArrowUp' || event.key === 'PageUp' || event.key === 'Home') {
      detachFollowForExplicitBrowseIntent();
    }
    if (event.key === 'ArrowUp') {
      stepViewportScroll(-keyboardStepPx);
    } else if (event.key === 'ArrowDown') {
      stepViewportScroll(keyboardStepPx);
    } else if (event.key === 'PageUp') {
      stepViewportScroll(-pageStepPx);
    } else if (event.key === 'PageDown') {
      stepViewportScroll(pageStepPx);
    } else if (event.key === 'Home') {
      stepViewportScroll(-viewport.scrollHeight);
    } else if (event.key === 'End') {
      stepViewportScroll(viewport.scrollHeight);
    }
  });
  /* eslint-enable complexity */
  let activeHistoryNavigatorPointerId: number | null = null;
  let activeHistoryNavigatorThumbOffsetPx: number | null = null;
  const recordScrollMode = (
    current: SessionAppServerControlViewState,
    currentViewport: HTMLDivElement,
  ) => {
    const scrollMetrics = historyRender.readHistoryScrollMetrics(currentViewport, current);
    const userInitiated =
      current.historyPendingJumpTargetIndex == null &&
      shouldRefreshHistoryNavigatorFromScroll({
        now: Date.now(),
        lastUserIntentAt: current.historyLastUserScrollIntentAt,
        intentWindowMs: USER_HISTORY_SCROLL_INTENT_WINDOW_MS,
        previous: current.historyLastScrollMetrics,
        current: scrollMetrics,
      });
    const viewportSyncSuppressed =
      !userInitiated && Date.now() < current.historyViewportSyncSuppressUntil;
    if (!viewportSyncSuppressed) {
      setHistoryScrollMode(
        current,
        resolveHistoryScrollMode({
          previousMode: current.historyScrollMode,
          previous: current.historyLastScrollMetrics,
          current: scrollMetrics,
          userInitiated,
          pendingAnchorRestore:
            current.pendingHistoryPrependAnchor !== null ||
            current.pendingHistoryLayoutAnchor !== null,
          hasNewerHistory: current.snapshot?.hasNewerHistory ?? false,
        }),
      );
    }
    if (current.historyAutoScrollPinned) {
      current.historyNavigatorMode = 'follow-live';
      current.historyNavigatorDragTargetIndex = null;
    } else if (
      userInitiated &&
      (!isHistoryNavigationActive(current) || activeHistoryNavigatorPointerId === null)
    ) {
      current.historyNavigatorMode = 'browse';
      current.historyNavigatorDragTargetIndex = null;
    }
    current.historyLastScrollMetrics = scrollMetrics;
    return { userInitiated, viewportSyncSuppressed };
  };

  const pageNearViewportEdge = (
    current: SessionAppServerControlViewState,
    currentViewport: HTMLDivElement,
    viewportSyncSuppressed: boolean,
  ) => {
    if (current.refreshInFlight && !current.historyAutoScrollPinned && !viewportSyncSuppressed) {
      current.historyViewportSyncPending = true;
      current.historyViewportSyncQueuedDuringRefresh = true;
    }
    const distanceFromBottom =
      currentViewport.scrollHeight - currentViewport.clientHeight - currentViewport.scrollTop;

    // Start the independent read while concrete rows still cover several screens.
    // Waiting for the hard edge couples wheel motion to IPC and rich row creation.
    const fetchMarginPx = currentViewport.clientHeight * HISTORY_FETCH_AHEAD_SCREENS;
    const reachedEarlierKernelEdge =
      currentViewport.scrollTop <= fetchMarginPx && current.snapshot?.hasOlderHistory;
    const reachedLaterKernelEdge =
      distanceFromBottom <= fetchMarginPx && current.snapshot?.hasNewerHistory;
    if (reachedLaterKernelEdge) {
      if (current.historyAutoScrollPinned) {
        void loadLatestAppServerControlHistoryWindow(sessionId, current);
      } else if (!viewportSyncSuppressed) {
        queueHistoryWindowViewportSync(sessionId, current);
      }
    } else if (
      reachedEarlierKernelEdge &&
      !current.historyAutoScrollPinned &&
      !viewportSyncSuppressed
    ) {
      queueHistoryWindowViewportSync(sessionId, current);
    }
  };

  const handleViewportScroll = () => {
    const current = viewStates.get(sessionId);
    const currentViewport = current?.historyViewport;
    if (!current || !currentViewport) {
      return;
    }

    const { userInitiated, viewportSyncSuppressed } = recordScrollMode(current, currentViewport);
    if (recordHistoryReaderScroll(current, userInitiated)) scheduleHistoryRender(sessionId);
    historyRender.syncViewportOffset(sessionId, { refreshAnchorFromViewport: userInitiated });
    historyRender.renderScrollToBottomControl(current.panel, current);
    if (!isHistoryNavigationActive(current))
      pageNearViewportEdge(current, currentViewport, viewportSyncSuppressed);
    if (historyRender.shouldRenderForViewportScroll(current)) {
      renderHistoryViewportNow(sessionId, current);
    }
  };

  viewport.addEventListener('scroll', queueViewportFrame, { passive: true });

  const progressNav = state.historyProgressNav;
  if (progressNav && progressNav.dataset.appServerControlProgressBound !== 'true') {
    progressNav.dataset.appServerControlProgressBound = 'true';
    let navigatorFrame: number | null = null;
    let navigatorClientY: number | null = null;
    const clearNavigatorFrame = () => {
      if (navigatorFrame !== null) window.cancelAnimationFrame(navigatorFrame);
      navigatorFrame = null;
      navigatorClientY = null;
    };
    const updateNavigatorTarget = (clientY: number, finalize = false) => {
      const current = viewStates.get(sessionId);
      if (!current) {
        return;
      }

      markUserScrollIntent(0, false);
      const target = resolveHistoryNavigatorTarget({
        state: current,
        clientY,
        thumbDragOffsetPx: activeHistoryNavigatorThumbOffsetPx,
      });
      if (!target) {
        if (finalize) cancelHistoryNavigation(current);
        return;
      }

      if (finalize && target.atLiveEdge) {
        enterHistoryFollowLive(sessionId, current);
        return;
      }

      setHistoryScrollMode(current, 'browse');
      current.historyNavigatorMode = finalize ? 'settling' : 'drag-preview';
      current.historyNavigatorDragTargetIndex = target.targetIndex;
      syncHistoryProgressNavigator(sessionId);
      primeHistoryNavigatorPreview(sessionId, current, target.targetIndex, finalize);
      if (finalize) {
        scheduleHistoryNavigatorHydration(sessionId, current, target.targetIndex);
      }
    };

    progressNav.addEventListener('pointerdown', (event) => {
      if (!event.isPrimary || event.button !== 0 || activeHistoryNavigatorPointerId !== null)
        return;
      clearNavigatorFrame();
      navigatorClientY = event.clientY;
      activeHistoryNavigatorPointerId = event.pointerId;
      const current = viewStates.get(sessionId);
      if (current) {
        cancelDiscreteHistoryWheelAnimation(current);
        cancelHistoryNavigation(current);
        current.historyNavigatorDragMapping = readHistoryNavigatorMapping(current);
      }
      const thumbRect = current?.historyProgressThumb?.getBoundingClientRect();
      activeHistoryNavigatorThumbOffsetPx =
        thumbRect && event.clientY >= thumbRect.top && event.clientY <= thumbRect.bottom
          ? event.clientY - thumbRect.top
          : null;
      progressNav.dataset.dragging = 'true';
      progressNav.setPointerCapture(event.pointerId);
      event.preventDefault();
      updateNavigatorTarget(event.clientY);
    });

    progressNav.addEventListener('pointermove', (event) => {
      if (activeHistoryNavigatorPointerId !== event.pointerId) {
        return;
      }

      event.preventDefault();
      navigatorClientY = event.clientY;
      if (navigatorFrame !== null) return;
      const pointerId = event.pointerId;
      navigatorFrame = window.requestAnimationFrame(() => {
        navigatorFrame = null;
        const clientY = navigatorClientY;
        if (
          clientY !== null &&
          activeHistoryNavigatorPointerId === pointerId &&
          viewStates.get(sessionId) === state
        )
          updateNavigatorTarget(clientY);
      });
    });

    const finishNavigatorDrag = (event: PointerEvent) => {
      if (activeHistoryNavigatorPointerId !== event.pointerId) {
        return;
      }

      const finalY = historyDragReleaseTarget(event);
      activeHistoryNavigatorPointerId = null;
      clearNavigatorFrame();
      Reflect.deleteProperty(progressNav.dataset, 'dragging');
      if (progressNav.hasPointerCapture(event.pointerId))
        progressNav.releasePointerCapture(event.pointerId);
      const current = viewStates.get(sessionId);
      try {
        if (finalY !== null) updateNavigatorTarget(finalY, true);
        else if (current) {
          cancelHistoryNavigation(current);
          syncHistoryProgressNavigator(sessionId, { refreshVisibleRange: true });
        }
      } finally {
        if (current) current.historyNavigatorDragMapping = null;
        activeHistoryNavigatorThumbOffsetPx = null;
      }
    };

    progressNav.addEventListener('pointerup', finishNavigatorDrag);
    progressNav.addEventListener('pointercancel', finishNavigatorDrag);
    progressNav.addEventListener('lostpointercapture', finishNavigatorDrag);
  }

  const scrollButton = state.panel.querySelector<HTMLButtonElement>(
    '[data-agent-field="scroll-to-bottom"]',
  );
  if (scrollButton && scrollButton.dataset.appServerControlScrollBound !== 'true') {
    scrollButton.dataset.appServerControlScrollBound = 'true';
    scrollButton.addEventListener('click', () => {
      enterHistoryFollowLive(sessionId, state);
    });
  }
}

export function recoverAppServerControlAfterBrowserResume(): void {
  const generation = ++appServerControlBrowserRecoveryGeneration;
  const activeSessionId = $activeSessionId.get();
  viewStates.forEach((state) => {
    state.needsForegroundRefresh = true;
  });
  const visibleStates = [...viewStates].filter(
    ([sessionId, state]) =>
      getActiveTab(sessionId) === 'agent' &&
      (state.panel.getClientRects().length > 0 || sessionId === activeSessionId),
  );
  const recovery = recoverAppServerControlConnection();
  if (!visibleStates.length) {
    void recovery.catch((error: unknown) => {
      log.warn(() => `Failed to recover AppServerControl transport: ${String(error)}`);
    });
  }
  for (const [sessionId, state] of visibleStates) {
    const activationRunId = state.activationRunId;
    const pendingActivation = activationFlights.get(sessionId);
    const isCurrent = (): boolean =>
      generation === appServerControlBrowserRecoveryGeneration &&
      getActiveTab(sessionId) === 'agent' &&
      (state.panel.getClientRects().length > 0 || sessionId === $activeSessionId.get()) &&
      viewStates.get(sessionId) === state &&
      state.activationRunId === activationRunId;
    state.streamConnected = false;
    disconnectAppServerControlQuickSettingsRuntime(sessionId);
    prepareAppServerControlForForeground(state);
    renderCurrentAgentView(sessionId, { immediate: true });

    void resumeAppServerControlActivationAfterTransport(
      () => recovery,
      pendingActivation,
      isCurrent,
      () => activateAgentView(sessionId),
    ).catch((error: unknown) => {
      log.warn(() => `Failed to recover AppServerControl after browser resume: ${String(error)}`);
      if (!isCurrent()) return;

      failLiveActivation(state, error);
      setAppServerControlStartupFailed(sessionId, true);
      disconnectAppServerControlQuickSettingsRuntime(sessionId);
      renderCurrentAgentView(sessionId);
    });
  }
}

export function suspendAppServerControlForBrowserBackground(): void {
  appServerControlBrowserRecoveryGeneration += 1;
  viewStates.forEach((state, sessionId) => {
    state.streamConnected = false;
    state.needsForegroundRefresh = true;
    disconnectAppServerControlQuickSettingsRuntime(sessionId);
  });
  suspendAppServerControlConnectionForBrowserBackground();
}

function bindAppServerControlVisualViewportRecovery(): void {
  if (
    appServerControlVisualViewportRecoveryBound ||
    typeof window === 'undefined' ||
    typeof window.addEventListener !== 'function'
  ) {
    return;
  }

  const recoverActiveAppServerControlViewport = () => {
    if (appServerControlVisualViewportRecoveryHandle !== null) {
      return;
    }

    appServerControlVisualViewportRecoveryHandle = window.requestAnimationFrame(() => {
      appServerControlVisualViewportRecoveryHandle = null;
      applyActiveAppServerControlViewportRecovery();
    });
  };

  const applyActiveAppServerControlViewportRecovery = () => {
    const sessionId = $activeSessionId.get();
    if (!sessionId || getActiveTab(sessionId) !== 'agent') {
      return;
    }

    const state = viewStates.get(sessionId);
    const viewport = state?.historyViewport;
    if (!state || !viewport) {
      return;
    }

    state.historyViewportSyncSuppressUntil = 0;
    state.historyLastVoidSyncScrollTop = null;
    state.historyWindowTargetCount = resolveAppServerControlHistoryWindowTargetCount(
      viewport,
      Math.max(APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE, state.historyWindowCount),
      state.historyObservedHeights.values(),
    );
    syncHistoryProgressNavigator(sessionId, { refreshVisibleRange: true });
    queueUrgentHistoryWindowViewportSync(sessionId, state);
    renderCurrentAgentView(sessionId, { immediate: true });
  };

  window.addEventListener('midterm:visual-viewport-changed', recoverActiveAppServerControlViewport);
  window.addEventListener('resize', recoverActiveAppServerControlViewport);
  appServerControlVisualViewportRecoveryBound = true;
}

function scheduleHistoryRender(sessionId: string): void {
  const state = viewStates.get(sessionId);
  if (!state || state.historyViewportRenderScheduled != null) return;
  state.historyViewportRenderScheduled = window.requestAnimationFrame(() => {
    state.historyViewportRenderScheduled = null;
    if (viewStates.get(sessionId) !== state || state.historyRenderScheduled !== null) return;
    renderHistoryViewportNow(sessionId, state);
  });
}

/** Called inside the scroll/input frame, without adding another frame of blank content. */
function renderHistoryViewportNow(
  sessionId: string,
  state: SessionAppServerControlViewState,
): void {
  clearPendingHistoryViewportRender(state);
  if (
    document.hidden ||
    !isAppServerControlViewVisible(sessionId) ||
    state.historyViewport?.clientHeight === 0
  ) {
    suspendHistoryViewport(state);
    return;
  }
  if (hasActiveAppServerControlSelectionInPanel(state.panel)) {
    state.renderDirty = true;
    historyRender.renderHistory(state.panel, state.historyEntries, sessionId, true);
    return;
  }
  if (state.renderDirty || state.historyRenderScheduled !== null) {
    renderCurrentAgentView(sessionId, { immediate: true });
    return;
  }
  // A changed scroll position does not change provider projection or composer controls.
  historyRender.renderHistory(state.panel, state.historyEntries, sessionId, true);
}

function clearPendingHistoryViewportRender(
  state: SessionAppServerControlViewState | undefined,
): void {
  if (state?.historyViewportRenderScheduled == null) return;
  window.cancelAnimationFrame(state.historyViewportRenderScheduled);
  state.historyViewportRenderScheduled = null;
}

function clearPendingHistoryRenderBatch(state: SessionAppServerControlViewState | undefined): void {
  if (!state || state.historyRenderBatchHandle === null) {
    return;
  }

  window.clearTimeout(state.historyRenderBatchHandle);
  state.historyRenderBatchHandle = null;
}

function shouldBatchLiveHistoryRender(delta: AppServerControlHistoryDelta): boolean {
  if (delta.requestUpserts.length > 0 || delta.requestRemovals.length > 0) {
    return false;
  }

  const currentTurnState = (delta.currentTurn.state || '').toLowerCase();
  if (
    currentTurnState !== 'running' &&
    currentTurnState !== 'in_progress' &&
    currentTurnState !== 'starting' &&
    currentTurnState !== 'working'
  ) {
    return false;
  }

  return (
    delta.historyUpserts.length > 0 ||
    delta.historyRemovals.length > 0 ||
    delta.itemUpserts.length > 0 ||
    delta.itemRemovals.length > 0 ||
    delta.noticeUpserts.length > 0
  );
}

function scheduleLiveHistoryRender(sessionId: string): void {
  const state = viewStates.get(sessionId);
  if (!state) {
    return;
  }

  state.renderDirty = true;
  if (!isAppServerControlViewVisible(sessionId) || state.historyRenderBatchHandle !== null) {
    return;
  }

  state.historyRenderBatchHandle = window.setTimeout(() => {
    const current = viewStates.get(sessionId);
    if (!current) {
      return;
    }

    current.historyRenderBatchHandle = null;
    renderCurrentAgentView(sessionId);
  }, LIVE_HISTORY_RENDER_BATCH_MS);
}

function openLiveAppServerControlStream(sessionId: string, afterSequence: number): void {
  const state = viewStates.get(sessionId);
  if (!state) {
    return;
  }

  cancelHiddenToolTrim(sessionId);
  closeAppServerControlStream(sessionId);
  setActivationState(
    state,
    'connecting-stream',
    appServerControlText(
      'appServerControl.activation.connectingStream.detail',
      'AppServerControl history window is ready. Connecting the live stream.',
    ),
    appServerControlText(
      'appServerControl.activation.connectingStream.summary',
      'AppServerControl history window ready.',
    ),
    appServerControlText(
      'appServerControl.activation.connectingStream.body',
      'Opening the live AppServerControl stream so the history updates in real time.',
    ),
  );

  const readStream = currentStreamReader(state, () => viewStates.get(sessionId));
  state.disconnectStream = connectAppServerControlHistoryStream(sessionId, state, afterSequence, {
    onResubscribe: () => {
      if (!readStream() || !getSession(sessionId)?.originPeerNodeId) return;
      // A pinned viewport follows the newest turns, including those received
      // while offline. A reader looking back keeps their original window.
      const pinned = state.historyAutoScrollPinned;
      updateAppServerControlHistoryStreamWindow(
        sessionId,
        pinned ? undefined : state.historyWindowStart,
        pinned
          ? Math.max(APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE, state.historyWindowTargetCount)
          : state.historyWindowCount,
        issueHistoryWindowRevision(sessionId, state),
        state.historyWindowViewportWidth ?? undefined,
      );
    },
    onOpen: () => {
      const current = readStream();
      if (!current) {
        return;
      }

      current.streamConnected = true;
      if (current.snapshot) syncAppServerControlQuickSettingsFromHistory(current.snapshot, true);
      current.activationIssue = null;
      setAppServerControlStartupFailed(sessionId, false);
      current.activationError = null;
      setActivationState(
        current,
        'ready',
        appServerControlText(
          'appServerControl.activation.ready.detail',
          'AppServerControl live stream connected.',
        ),
        appServerControlText(
          'appServerControl.activation.ready.summary',
          'Live AppServerControl stream connected.',
        ),
        appServerControlText(
          'appServerControl.activation.ready.body',
          'Realtime canonical AppServerControl history patches are now flowing into the timeline.',
        ),
        'positive',
      );
      renderCurrentAgentView(sessionId);
    },
    onHistoryWindow: (snapshot) => {
      const current = readStream();
      if (!current) {
        return false;
      }

      current.lastLiveUpdateAtMs = Date.now();
      const shouldPreserveBrowseAnchor =
        !current.historyAutoScrollPinned &&
        current.historyPendingJumpTargetIndex === null &&
        isAppServerControlViewVisible(sessionId);
      if (shouldPreserveBrowseAnchor) {
        historyRender.captureHistoryViewportAnchor(current);
      }
      const isNewerSequence = snapshot.latestSequence > (current.snapshot?.latestSequence ?? -1);
      const applied = applyFetchedAppServerControlHistoryWindow(sessionId, current, snapshot, {
        requireRevisionMatch: !isNewerSequence,
      });
      if (applied) {
        current.needsForegroundRefresh = false;
        if (shouldPreserveBrowseAnchor && current.pendingHistoryPrependAnchor) {
          setHistoryScrollMode(current, 'restore-anchor');
          current.historyNavigatorMode = 'browse';
        }
        syncAppServerControlTurnExecutionState(sessionId, snapshot.currentTurn);
        traceAppServerControlHistoryFetch(sessionId, snapshot, 'stream-window');
        renderCurrentAgentView(sessionId);
      } else if (shouldPreserveBrowseAnchor) {
        current.pendingHistoryPrependAnchor = null;
      }
      return applied;
    },
    onPatch: (delta) => {
      const current = readStream();
      if (!current || !current.snapshot) {
        return;
      }

      if (!isAppServerControlViewVisible(sessionId)) {
        const filtered = filterHiddenBackgroundDelta(delta);
        const requiresWindowRefresh = applyLiveAppServerControlHistoryDelta(
          current,
          filtered.delta,
        );
        current.lastLiveUpdateAtMs = Date.now();
        current.renderDirty = true;
        if (filtered.strippedToolData || requiresWindowRefresh) {
          current.needsForegroundRefresh = true;
        }
        return;
      }

      current.lastLiveUpdateAtMs = Date.now();
      traceAppServerControlHistoryPush(sessionId, delta, current.snapshot);
      const requiresWindowRefresh = applyLiveAppServerControlHistoryDelta(current, delta);
      if (requiresWindowRefresh) {
        if (!current.historyAutoScrollPinned && !isHistoryNavigationActive(current)) {
          queueUrgentHistoryWindowViewportSync(sessionId, current);
        } else {
          void refreshAppServerControlSnapshot(sessionId);
        }
      }
      if (shouldBatchLiveHistoryRender(delta)) {
        scheduleLiveHistoryRender(sessionId);
      } else {
        renderCurrentAgentView(sessionId);
      }
    },
    onError: () => {
      const current = readStream();
      if (!current) {
        return;
      }

      current.streamConnected = false;
      if (current.activationState === 'connecting-stream' && !document.hidden) {
        failLiveActivation(current, new Error('AppServerControl WebSocket disconnected'));
        setAppServerControlStartupFailed(sessionId, true);
      }
      disconnectAppServerControlQuickSettingsRuntime(sessionId);
      renderCurrentAgentView(sessionId);
    },
  });
}

function closeAppServerControlStream(sessionId: string): void {
  const state = viewStates.get(sessionId);
  if (!state) {
    return;
  }

  state.streamGeneration++;
  state.disconnectStream?.();
  state.disconnectStream = null;
  state.streamConnected = false;
  disconnectAppServerControlQuickSettingsRuntime(sessionId);
}

/**
 * Recently left sessions keep their rendered rows, so switching back shows them as they were
 * instead of rebuilding the history from estimated heights. Older ones are released.
 */
function suspendHiddenAppServerControlRenderState(
  sessionId: string,
  state: SessionAppServerControlViewState,
): void {
  scheduleHiddenToolTrim(sessionId, state);
  if (!state.historyCanvas) {
    pauseAppServerControlRendering(state);
    return;
  }
  if (hiddenRenderedSessions.has(sessionId)) return;
  hiddenRenderedSessions.add(sessionId);
  pauseAppServerControlRendering(state);
  while (hiddenRenderedSessions.size > MAX_HIDDEN_RENDERED_SESSIONS) {
    const oldest = hiddenRenderedSessions.values().next().value;
    if (oldest === undefined) break;
    hiddenRenderedSessions.delete(oldest);
    const oldestState = viewStates.get(oldest);
    if (oldestState) releaseHiddenAppServerControlRenderState(oldestState);
  }
}

function pauseAppServerControlRendering(state: SessionAppServerControlViewState): void {
  cancelDiscreteHistoryWheelAnimation(state);
  state.historyPendingWheelDeltaPx = 0;
  clearPendingHistoryRenderBatch(state);
  clearPendingHistoryViewportRender(state);
  cancelHistoryNavigation(state);
  suspendHistoryViewport(state);
  state.historyWindowOnlyRenderPending = false;
  // A hidden panel reports zero-height rows. The next render observes them again.
  state.historyMeasurementObserver?.disconnect();
  state.historyObservedNodes?.clear();
  state.renderDirty = true;
}

function releaseHiddenAppServerControlRenderState(state: SessionAppServerControlViewState): void {
  const preservedAnchor = !state.historyAutoScrollPinned
    ? (state.pendingHistoryLayoutAnchor ??
      state.pendingHistoryPrependAnchor ??
      (state.historyReaderAnchor
        ? {
            entryId: state.historyReaderAnchor.entryId,
            topOffsetPx: state.historyReaderAnchor.topOffsetPx,
            absoluteIndex: state.historyReaderAnchor.absoluteIndex,
          }
        : historyRender.readHistoryReaderAnchor(state)))
    : null;
  pauseAppServerControlRendering(state);
  delete state.historyLastRenderedSequence;
  state.historyViewportSize = null;
  clearHistoryLayout(state);
  state.historyEntries = [];
  state.historyRenderedNodes.clear();
  state.historyRetainedNodes?.clear();
  state.historyCanvas = null;
  state.historyMarkdownCache.clear();
  state.historyObservedHeights.clear();
  state.historyMeasuredHeights.clear();
  state.historyMeasuredHeightsByBucket.clear();
  state.historyObservedHeightsByBucket.clear();
  state.historyObservedHeightSamplesByBucket.clear();
  state.completedTurnDurationEntries.clear();
  state.historyLeadingPlaceholders = [];
  state.historyTrailingPlaceholders = [];
  state.historyLastVoidSyncScrollTop = null;
  state.pendingHistoryPrependAnchor = null;
  state.pendingHistoryLayoutAnchor = preservedAnchor;
  state.historyReaderAnchor = null;
  state.historyReaderResizeMeasurementPending = false;
  state.historyNavigatorDragMapping = null;
  state.historyNavigatorDragTargetIndex = null;
  state.historyNavigatorMode = state.historyAutoScrollPinned ? 'follow-live' : 'browse';
  state.historyLastVirtualWindowKey = null;
  state.historyViewportSyncPending = false;
  state.historyViewportSyncForcePending = false;
  state.historyViewportSyncSuppressUntil = 0;

  const historyHost = state.panel.querySelector<HTMLElement>('[data-agent-field="history"]');
  historyHost?.replaceChildren();
}

async function compactHiddenAppServerControlSessionHistory(
  sessionId: string,
  state: SessionAppServerControlViewState,
): Promise<void> {
  const snapshot = state.snapshot;
  if (!snapshot || !beginHiddenHistoryRefresh(state)) return;
  try {
    await compactOwnedHistoryWindow(sessionId, state, snapshot);
  } finally {
    finishHistoryRefresh(sessionId, state);
  }
}

async function compactOwnedHistoryWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
  snapshot: AppServerControlHistorySnapshot,
): Promise<void> {
  const shouldRefreshLatestWindow =
    snapshot.hasNewerHistory ||
    snapshot.historyWindowStart > 0 ||
    state.historyWindowCount > APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE ||
    snapshot.history.length > APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE;

  if (shouldRefreshLatestWindow) {
    try {
      const latestSnapshot = await getAppServerControlHistoryWindow(
        sessionId,
        undefined,
        resolveAppServerControlHistoryWindowTargetCount(
          state.historyViewport,
          APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE,
          state.historyObservedHeights.values(),
        ),
        issueHistoryWindowRevision(sessionId, state),
      );
      traceAppServerControlHistoryFetch(sessionId, latestSnapshot, 'latest');
      const current = viewStates.get(sessionId);
      if (current !== state || !current.historyAutoScrollPinned) return;

      if (applyFetchedAppServerControlHistoryWindow(sessionId, current, latestSnapshot)) {
        if (isAppServerControlViewVisible(sessionId)) {
          renderCurrentAgentView(sessionId, { immediate: true });
        }
      }
      return;
    } catch (error) {
      log.warn(
        () =>
          `Failed to compact hidden AppServerControl history for ${sessionId}: ${String(error)}`,
      );
    }
  }

  if (
    viewStates.get(sessionId) !== state ||
    state.snapshot !== snapshot ||
    !state.historyAutoScrollPinned
  )
    return;
  const previousStart = snapshot.historyWindowStart;
  const previousEnd = snapshot.historyWindowEnd;
  const historyCount = snapshot.historyCount;
  collapseSnapshotToLatestWindow(state, APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE);
  traceAppServerControlHistoryCompact(
    sessionId,
    previousStart,
    previousEnd,
    state.historyWindowStart,
    state.historyWindowStart + state.historyWindowCount,
    historyCount,
  );
}

const BUSY_STREAM_STALE_WATCHDOG_MS = 20_000;

function handleBusyStreamStale(sessionId: string): void {
  if (isRemoteSessionUnavailable(getSession(sessionId))) return;
  const state = viewStates.get(sessionId);
  if (!state || state.refreshInFlight || (typeof document !== 'undefined' && document.hidden)) {
    return;
  }

  const now = Date.now();
  if (
    now - state.lastLiveUpdateAtMs < BUSY_STREAM_STALE_WATCHDOG_MS ||
    now - state.lastStaleWatchdogProbeAtMs < BUSY_STREAM_STALE_WATCHDOG_MS
  ) {
    return;
  }

  state.lastStaleWatchdogProbeAtMs = now;
  const prevSequence = state.snapshot?.latestSequence ?? -1;
  void refreshAppServerControlSnapshot(sessionId, { latestWindow: true })
    .then(() => {
      const current = viewStates.get(sessionId);
      if (!current) {
        return;
      }

      const nextSequence = current.snapshot?.latestSequence ?? -1;
      if (nextSequence > prevSequence || !current.streamConnected) {
        // Live patches were missed while WORKING — replace the stale WebSocket transport.
        recoverAppServerControlAfterBrowserResume();
      }
    })
    .catch(() => {
      // Snapshot fetch over the stalled WebSocket failed or timed out — force reconnect.
      recoverAppServerControlAfterBrowserResume();
    });
}

function applyRefreshedAppServerControlSnapshot(
  sessionId: string,
  state: SessionAppServerControlViewState,
  nextSnapshot: AppServerControlHistorySnapshot,
  fetchLatestWindow: boolean,
): void {
  if (!state.historyAutoScrollPinned) {
    if (state.historyPendingJumpTargetIndex === null) {
      historyRender.captureHistoryViewportAnchor(state);
    }
    const anchorIndex = state.pendingHistoryPrependAnchor?.absoluteIndex;
    if (fetchLatestWindow && !windowKeepsReader(state, nextSnapshot, anchorIndex)) {
      state.pendingHistoryPrependAnchor = null;
      state.historyViewportSyncPending = true;
      return;
    }
  }
  if (applyFetchedAppServerControlHistoryWindow(sessionId, state, nextSnapshot)) {
    state.lastLiveUpdateAtMs = Date.now();
    state.needsForegroundRefresh = false;
    if (!state.historyAutoScrollPinned && state.pendingHistoryPrependAnchor) {
      setHistoryScrollMode(state, 'restore-anchor');
      state.historyNavigatorMode = 'browse';
    }
    renderCurrentAgentView(sessionId);
  } else if (!state.historyAutoScrollPinned) {
    state.pendingHistoryPrependAnchor = null;
  }
}

async function refreshAppServerControlSnapshot(
  sessionId: string,
  options: { latestWindow?: boolean } = {},
): Promise<void> {
  if (isRemoteSessionUnavailable(getSession(sessionId))) return;
  const state = viewStates.get(sessionId);
  if (!state || state.refreshInFlight) {
    return;
  }

  state.refreshInFlight = true;
  const windowRevision = issueHistoryWindowRevision(sessionId, state);
  const fetchLatestWindow = options.latestWindow === true && state.historyAutoScrollPinned;
  try {
    const desiredLatestWindowCount = resolveAppServerControlHistoryWindowTargetCount(
      state.historyViewport,
      Math.max(APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE, state.historyWindowCount),
      state.historyObservedHeights.values(),
    );
    if (fetchLatestWindow) {
      state.historyWindowTargetCount = desiredLatestWindowCount;
    }
    const nextSnapshot = fetchLatestWindow
      ? await requestAppServerControlHistoryWindow(
          sessionId,
          state,
          undefined,
          desiredLatestWindowCount,
          windowRevision,
        )
      : await requestAppServerControlHistoryWindow(
          sessionId,
          state,
          state.historyWindowStart,
          state.historyWindowCount,
          windowRevision,
        );
    traceAppServerControlHistoryFetch(
      sessionId,
      nextSnapshot,
      fetchLatestWindow ? 'latest' : 'refresh',
    );
    if (viewStates.get(sessionId) !== state) return;
    applyRefreshedAppServerControlSnapshot(sessionId, state, nextSnapshot, fetchLatestWindow);
  } catch (error) {
    if (state.historyWindowRevision !== windowRevision) return;
    log.warn(
      () => `Failed to refresh AppServerControl history window for ${sessionId}: ${String(error)}`,
    );
    if (state.snapshot) {
      state.streamConnected = false;
      disconnectAppServerControlQuickSettingsRuntime(sessionId);
      renderCurrentAgentView(sessionId);
      return;
    }

    state.activationError = describeError(error);
    setActivationState(
      state,
      'failed',
      'AppServerControl history window refresh failed.',
      'AppServerControl refresh failed.',
      state.activationError,
      'attention',
    );
    showDevErrorDialog({
      title: appServerControlText(
        'appServerControl.error.refreshTitle',
        'AppServerControl refresh failed',
      ),
      context: `AppServerControl history window refresh failed for session ${sessionId}`,
      error,
    });
    renderCurrentAgentView(sessionId);
  } finally {
    finishHistoryRefresh(sessionId, state);
  }
}

async function loadLatestAppServerControlHistoryWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
): Promise<void> {
  if (!state.snapshot?.hasNewerHistory) {
    return;
  }
  if (state.refreshInFlight) {
    state.historyViewportSyncPending = true;
    return;
  }

  state.refreshInFlight = true;
  try {
    state.historyWindowTargetCount = resolveAppServerControlHistoryWindowTargetCount(
      state.historyViewport,
      Math.max(APP_SERVER_CONTROL_HISTORY_WINDOW_SIZE, state.historyWindowCount),
      state.historyObservedHeights.values(),
    );
    const windowRevision = issueHistoryWindowRevision(sessionId, state);
    const nextSnapshot = await requestAppServerControlHistoryWindow(
      sessionId,
      state,
      undefined,
      state.historyWindowTargetCount,
      windowRevision,
    );
    traceAppServerControlHistoryFetch(sessionId, nextSnapshot, 'latest');
    if (
      state.historyAutoScrollPinned &&
      applyFetchedAppServerControlHistoryWindow(sessionId, state, nextSnapshot)
    ) {
      renderCurrentAgentView(sessionId, { immediate: true });
    }
  } catch (error) {
    log.warn(
      () => `Failed to load latest AppServerControl history for ${sessionId}: ${String(error)}`,
    );
  } finally {
    finishHistoryRefresh(sessionId, state);
  }
}

function queueHistoryWindowViewportSync(
  sessionId: string,
  state: SessionAppServerControlViewState,
): void {
  queueHistoryWindowViewportSyncInternal(sessionId, state, false);
}

function queueUrgentHistoryWindowViewportSync(
  sessionId: string,
  state: SessionAppServerControlViewState,
): void {
  queueHistoryWindowViewportSyncInternal(sessionId, state, true);
}

function queueHistoryWindowViewportSyncInternal(
  sessionId: string,
  state: SessionAppServerControlViewState,
  forceRequest: boolean,
): void {
  if (isHistoryNavigationActive(state)) {
    return;
  }

  state.historyViewportSyncForcePending ||= forceRequest;

  if (state.historyViewportSyncPending) {
    if (!state.refreshInFlight) {
      flushPendingHistoryWindowViewportSync(sessionId, state);
    }
    return;
  }

  state.historyViewportSyncPending = true;
  if (state.refreshInFlight) {
    return;
  }

  flushPendingHistoryWindowViewportSync(sessionId, state);
}

function flushQueuedRefreshViewportSync(
  sessionId: string,
  state: SessionAppServerControlViewState,
): boolean {
  if (
    state.historyViewportSyncQueuedDuringRefresh &&
    !state.historyAutoScrollPinned &&
    !isHistoryNavigationActive(state)
  ) {
    state.historyViewportSyncQueuedDuringRefresh = false;
    const forceRequest = state.historyViewportSyncForcePending;
    state.historyViewportSyncForcePending = false;
    void syncHistoryWindowToViewport(sessionId, state, forceRequest);
    return true;
  }

  return false;
}

function flushPendingHistoryWindowViewportSync(
  sessionId: string,
  state: SessionAppServerControlViewState,
): void {
  if (
    !state.historyViewportSyncPending ||
    state.refreshInFlight ||
    isHistoryNavigationActive(state)
  ) {
    return;
  }

  state.historyViewportSyncPending = false;
  const forceRequest = state.historyViewportSyncForcePending;
  state.historyViewportSyncForcePending = false;
  if (!state.historyAutoScrollPinned) {
    void syncHistoryWindowToViewport(sessionId, state, forceRequest);
  } else if (state.snapshot?.hasNewerHistory) {
    void loadLatestAppServerControlHistoryWindow(sessionId, state);
  }
}

// A whole retained window can collapse into a single tool group. Only
// explicit motion beyond its physical edge may evict the last visible row.
function blockedHistoryWheelDirection(state: SessionAppServerControlViewState): -1 | 0 | 1 {
  const view = state.historyViewport;
  const delta = state.historyPendingWheelDeltaPx;
  if (!view || !delta) return 0;
  if (delta < 0 && view.scrollTop <= 1) return -1;
  if (delta > 0 && isScrollContainerNearBottom(view)) return 1;
  return 0;
}

function recentHistoryDirection(
  state: SessionAppServerControlViewState,
): 'earlier' | 'later' | null {
  if (Date.now() - state.historyLastUserScrollIntentAt > USER_HISTORY_SCROLL_INTENT_WINDOW_MS)
    return null;
  if (state.historyLastUserScrollDirection < 0) return 'earlier';
  return state.historyLastUserScrollDirection > 0 ? 'later' : null;
}

async function syncHistoryWindowToViewport(
  sessionId: string,
  state: SessionAppServerControlViewState,
  forceRequest = false,
): Promise<void> {
  if (
    state.refreshInFlight ||
    state.historyPendingViewportSnapshot ||
    state.historyViewportCommitPending ||
    !state.snapshot
  ) {
    state.historyViewportSyncPending = true;
    state.historyViewportSyncForcePending ||= forceRequest;
    return;
  }

  // Planning a fetch must not lock the reader while native scrolling continues.
  const anchorAbsoluteIndex = blockedHistoryWheelDirection(state)
    ? null
    : (historyRender.readHistoryReaderAnchor(state)?.absoluteIndex ?? null);
  const navigationDirection = recentHistoryDirection(state);
  const requestedWindow = historyRender.getViewportCenteredHistoryWindowRequest(state, {
    anchorAbsoluteIndex,
    navigationDirection,
  });
  if (!requestedWindow) {
    if (forceRequest) {
      state.refreshInFlight = true;
      try {
        const windowRevision = issueHistoryWindowRevision(sessionId, state);
        const nextSnapshot = await requestAppServerControlHistoryWindow(
          sessionId,
          state,
          state.historyWindowStart,
          state.historyWindowCount,
          windowRevision,
        );
        traceAppServerControlHistoryFetch(sessionId, nextSnapshot, 'scroll');
        if (applyFetchedAppServerControlHistoryWindow(sessionId, state, nextSnapshot)) {
          state.lastLiveUpdateAtMs = Date.now();
          renderCurrentAgentView(sessionId, { immediate: true });
        }
      } catch (error) {
        log.warn(
          () =>
            `Failed to force-refresh viewport-centered AppServerControl history for ${sessionId}: ${String(error)}`,
        );
      } finally {
        finishHistoryRefresh(sessionId, state);
      }
      return;
    }

    state.pendingHistoryPrependAnchor = null;
    return;
  }

  await loadAdjacentHistoryWindow(sessionId, state, requestedWindow, forceRequest);
}

async function fillHistoryViewportIfNeeded(
  sessionId: string,
  state: SessionAppServerControlViewState,
): Promise<void> {
  if (
    viewStates.get(sessionId) !== state ||
    state.refreshInFlight ||
    state.historyPendingViewportSnapshot ||
    state.historyViewportCommitPending ||
    state.debugScenarioActive ||
    !isAppServerControlViewVisible(sessionId)
  ) {
    return;
  }
  const request = historyRender.getUnderfilledHistoryWindowRequest(state);
  if (request) await loadAdjacentHistoryWindow(sessionId, state, request);
}

async function loadAdjacentHistoryWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
  target: HistoryRange,
  forceRequest = false,
): Promise<void> {
  state.refreshInFlight = true;
  try {
    const revision = issueHistoryWindowRevision(sessionId, state);
    const snapshot = await requestAdjacentHistoryWindow(
      sessionId,
      state,
      target,
      revision,
      forceRequest,
    );
    if (
      !snapshot ||
      viewStates.get(sessionId) !== state ||
      !isAppServerControlViewVisible(sessionId)
    )
      return;
    // The user can scroll while a background fill or an edge read is in
    // flight. Capture their latest anchor at the same frame as the swap.
    state.historyPendingViewportSnapshot = snapshot;
    renderCurrentAgentView(sessionId, { historyWindowOnly: true });
  } catch (error) {
    log.warn(
      () => `Failed to load adjacent AppServerControl history for ${sessionId}: ${String(error)}`,
    );
  } finally {
    finishHistoryRefresh(sessionId, state);
  }
}

function renderCurrentAgentView(
  sessionId: string,
  options: { immediate?: boolean; force?: boolean; historyWindowOnly?: boolean } = {},
): void {
  const state = viewStates.get(sessionId);
  if (!state) {
    return;
  }

  state.historyWindowOnlyRenderPending =
    state.historyRenderScheduled !== null
      ? state.historyWindowOnlyRenderPending === true && options.historyWindowOnly === true
      : options.historyWindowOnly === true;
  clearPendingHistoryRenderBatch(state);
  clearPendingHistoryViewportRender(state);
  state.renderDirty = true;

  if (!options.force && (document.hidden || !isAppServerControlViewVisible(sessionId))) {
    suspendHistoryViewport(state);
    return;
  }

  if (!options.immediate) {
    if (state.historyRenderScheduled !== null) {
      return;
    }

    state.historyRenderScheduled = window.requestAnimationFrame(() => {
      const current = viewStates.get(sessionId);
      if (current !== state) return;

      current.historyRenderScheduled = null;
      commitAgentViewRender(sessionId, options.force === true);
    });
    return;
  }

  if (state.historyRenderScheduled !== null) {
    window.cancelAnimationFrame(state.historyRenderScheduled);
    state.historyRenderScheduled = null;
  }

  commitAgentViewRender(sessionId, options.force === true);
}

/**
 * A session switch renders before the panel is laid out. Without a height every retained row
 * would be swapped for placeholders, so keep them; the resize observer renders before paint.
 */
function commitAgentViewRender(sessionId: string, force = false): void {
  const state = viewStates.get(sessionId);
  if (!state) return;
  if (
    !force &&
    (document.hidden ||
      !isAppServerControlViewVisible(sessionId) ||
      state.historyViewport?.clientHeight === 0)
  ) {
    suspendHistoryViewport(state);
    return;
  }
  const hadPendingViewportSnapshot = Boolean(
    state.historyPendingViewportSnapshot || state.historyViewportCommitPending,
  );
  try {
    renderVisibleAgentView(sessionId, state, force);
  } finally {
    completePendingHistoryViewportCommit(sessionId, state, hadPendingViewportSnapshot);
  }
}

function renderVisibleAgentView(
  sessionId: string,
  state: SessionAppServerControlViewState,
  force: boolean,
): void {
  if (!force && hasActiveAppServerControlSelectionInPanel(state.panel)) {
    state.renderDirty = true;
    if (state.snapshot) {
      acceptPendingHistoryViewportSnapshot(sessionId, state);
      renderAgentView(state.panel, state.snapshot, state.streamConnected, state, true);
    }
    return;
  }

  state.renderDirty = false;

  if (!state.snapshot) {
    const baseEntries =
      state.activationState === 'failed' ? buildActivationHistoryEntries(state) : [];
    const preSnapshotEntries = withActivationIssueNotice(
      applyOptimisticAppServerControlTurns(null, baseEntries, state.optimisticTurns).entries,
      state.activationState === 'failed' ? state.activationIssue : null,
    );
    historyRender.renderActivationView(sessionId, state.panel, state, preSnapshotEntries);
    syncBusyIndicatorTicker({
      sessionId,
      snapshot: null,
      state,
      entries: preSnapshotEntries,
      renderCurrentAgentView,
      updateBusyIndicatorElapsed: historyRender.updateBusyIndicatorElapsed,
    });
    return;
  }

  acceptPendingHistoryViewportSnapshot(sessionId, state);
  const historyOnly =
    state.historyWindowOnlyRenderPending === true &&
    state.historyLastRenderedSequence === state.snapshot.latestSequence &&
    state.historyLastRenderedStreamConnected === state.streamConnected;
  state.historyWindowOnlyRenderPending = false;
  renderAgentView(state.panel, state.snapshot, state.streamConnected, state, historyOnly);
  state.historyLastRenderedSequence = state.snapshot.latestSequence;
  state.historyLastRenderedStreamConnected = state.streamConnected;
}

function windowKeepsReader(
  state: SessionAppServerControlViewState,
  next: AppServerControlHistorySnapshot,
  index: number | undefined,
): boolean {
  if (index == null) return true;
  if (index < next.historyWindowStart) return blockedHistoryWheelDirection(state) === 1;
  if (index >= next.historyWindowEnd) return blockedHistoryWheelDirection(state) === -1;
  return true;
}

function acceptPendingHistoryViewportSnapshot(
  sessionId: string,
  state: SessionAppServerControlViewState,
): void {
  const pendingWindow = state.historyPendingViewportSnapshot;
  if (!pendingWindow) return;
  state.historyPendingViewportSnapshot = null;
  state.historyViewportCommitPending = false;
  // A previous browse request can finish after the reader reached live.
  if (state.historyAutoScrollPinned && pendingWindow.hasNewerHistory) return;
  if (Date.now() - state.historyLastUserScrollIntentAt > USER_HISTORY_SCROLL_INTENT_WINDOW_MS)
    state.historyPendingWheelDeltaPx = 0;
  if (!state.historyAutoScrollPinned && state.historyPendingJumpTargetIndex === null) {
    historyRender.captureHistoryViewportAnchor(state);
  }
  const anchorIndex = state.pendingHistoryPrependAnchor?.absoluteIndex;
  if (!windowKeepsReader(state, pendingWindow, anchorIndex)) {
    state.pendingHistoryPrependAnchor = null;
    state.historyViewportSyncPending = true;
    return;
  }
  if (!applyFetchedAppServerControlHistoryWindow(sessionId, state, pendingWindow)) {
    state.pendingHistoryPrependAnchor = null;
    return;
  }
  state.historyViewportCommitPending = true;
  if (anchorIndex != null && !state.historyAutoScrollPinned) {
    setHistoryScrollMode(state, 'restore-anchor');
    state.historyNavigatorMode = 'browse';
  }
}

function completePendingHistoryViewportCommit(
  sessionId: string,
  state: SessionAppServerControlViewState,
  hadPendingViewportSnapshot: boolean,
): void {
  const committed = state.historyViewportCommitPending === true;
  state.historyViewportCommitPending = false;
  if (hadPendingViewportSnapshot || committed) {
    state.historyPendingViewportSnapshot = null;
    flushHistoryRequests(sessionId, state);
  }
}

function handleAgentVisibilityChange(): void {
  if (document.hidden) {
    for (const state of viewStates.values()) {
      cancelDiscreteHistoryWheelAnimation(state);
      state.historyPendingWheelDeltaPx = 0;
      cancelHistoryNavigation(state);
      suspendHistoryViewport(state);
    }
    return;
  }
  for (const [id, state] of viewStates) {
    if (!isAppServerControlViewVisible(id)) continue;
    if (state.deferredActivation)
      void activateAgentView(id).catch((error: unknown) => {
        if (!isStaleAppServerControlActivationError(error)) log.warn(() => describeError(error));
      });
    else if (state.renderDirty) renderCurrentAgentView(id);
  }
}

function collectTilingLayoutSessionIds(node: LayoutNode | null, target: Set<string>): void {
  if (!node) {
    return;
  }

  if (node.type === 'leaf') {
    target.add(node.sessionId);
    return;
  }

  for (const child of node.children) {
    collectTilingLayoutSessionIds(child, target);
  }
}

function getTilingLayoutSessionIdSet(): Set<string> {
  const ids = new Set<string>();
  collectTilingLayoutSessionIds($layout.get().root, ids);
  return ids;
}

function isSessionVisibleInTilingLayout(sessionId: string): boolean {
  if (!sessionId) {
    return false;
  }

  return getTilingLayoutSessionIdSet().has(sessionId);
}

function bindActiveAppServerControlSessionRendering(): void {
  if (appServerControlActiveSessionBound) {
    return;
  }

  $activeSessionId.subscribe((sessionId) => {
    const tiledIds = getTilingLayoutSessionIdSet();
    for (const [candidateSessionId, candidateState] of viewStates) {
      if (candidateSessionId === sessionId || tiledIds.has(candidateSessionId)) {
        cancelHiddenToolTrim(candidateSessionId);
        hiddenRenderedSessions.delete(candidateSessionId);
        continue;
      }

      suspendHiddenAppServerControlRenderState(candidateSessionId, candidateState);
      void compactHiddenAppServerControlSessionHistory(candidateSessionId, candidateState);
    }

    if (!sessionId) {
      return;
    }

    const state = viewStates.get(sessionId);
    if (!state) {
      return;
    }

    cancelHiddenToolTrim(sessionId);
    if (state.deferredActivation && !document.hidden) {
      void activateAgentView(sessionId);
    } else if (state.needsForegroundRefresh || doesAgentViewLookBusy(state)) {
      void refreshAppServerControlSnapshot(sessionId, { latestWindow: true });
    }

    if (!state.renderDirty) {
      return;
    }

    renderCurrentAgentView(sessionId, { immediate: true });
  });

  // Reconcile stuck "working" agent views whenever StateWS reports the session is no longer busy-turn.
  $sessionList.subscribe((sessions) => {
    const now = Date.now();
    for (const session of sessions) {
      const state = viewStates.get(session.id);
      if (!state || state.refreshInFlight) continue;
      if (session.supervisor?.state === 'busy-turn') continue;
      if (!doesAgentViewLookBusy(state)) continue;
      if (now - state.lastLiveUpdateAtMs < 2000) continue;
      void refreshAppServerControlSnapshot(session.id, { latestWindow: true });
    }
  });

  const activateAllTiledAgentPanels = (): void => {
    const currentTiledIds = getTilingLayoutSessionIdSet();
    for (const tiledSessionId of currentTiledIds) {
      if (getActiveTab(tiledSessionId) !== 'agent') {
        continue;
      }

      const panel = getTabPanel(tiledSessionId, 'agent');
      if (!panel) {
        continue;
      }

      const existing = viewStates.get(tiledSessionId);
      if (existing?.activationState === 'failed') {
        continue;
      }
      if (!existing || !existing.streamConnected || !existing.snapshot) {
        ensureAgentViewSkeleton(tiledSessionId, panel, (targetSessionId) => {
          void handleAppServerControlEscape(targetSessionId);
        });
        const state = getOrCreateViewState(tiledSessionId, panel);
        state.panel = panel;
        bindHistoryViewport(tiledSessionId, state);
        prepareAppServerControlForForeground(state);
        syncAgentTileComposer(panel, tiledSessionId, state.snapshot, true, (id) => {
          $focusedSessionId.set(id);
        });
        void activateAgentView(tiledSessionId).catch((error: unknown) => {
          if (!isStaleAppServerControlActivationError(error)) {
            throw error;
          }
        });
      } else {
        syncAgentTileComposer(panel, tiledSessionId, existing.snapshot, true, (id) => {
          $focusedSessionId.set(id);
        });
        renderCurrentAgentView(tiledSessionId, { immediate: true });
      }
    }
  };

  $layout.subscribe(() => {
    const tiledIds = getTilingLayoutSessionIdSet();
    const activeId = $activeSessionId.get();

    for (const [candidateSessionId, candidateState] of viewStates) {
      const isVisible = tiledIds.has(candidateSessionId) || candidateSessionId === activeId;
      if (!isVisible) {
        suspendHiddenAppServerControlRenderState(candidateSessionId, candidateState);
        void compactHiddenAppServerControlSessionHistory(candidateSessionId, candidateState);
        continue;
      }
      cancelHiddenToolTrim(candidateSessionId);
      hiddenRenderedSessions.delete(candidateSessionId);
      if (getActiveTab(candidateSessionId) === 'agent') {
        syncAgentTileComposer(
          candidateState.panel,
          candidateSessionId,
          candidateState.snapshot,
          tiledIds.has(candidateSessionId),
          (id) => {
            $focusedSessionId.set(id);
          },
        );
        renderCurrentAgentView(candidateSessionId, { immediate: true });
      }
    }

    // Immediately activate and wake any ACP session newly placed in the tiling grid.
    window.requestAnimationFrame(activateAllTiledAgentPanels);
  });

  if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
    window.addEventListener('midterm:layout-rendered', activateAllTiledAgentPanels);
  }

  document.addEventListener('visibilitychange', handleAgentVisibilityChange);
  appServerControlActiveSessionBound = true;
}

function bindAppServerControlSelectionGuard(): void {
  if (
    appServerControlSelectionGuardBound ||
    typeof document === 'undefined' ||
    typeof document.addEventListener !== 'function'
  ) {
    return;
  }

  document.addEventListener('selectionchange', () => {
    for (const [sessionId, state] of viewStates) {
      if (!state.renderDirty || !isAppServerControlViewVisible(sessionId)) {
        continue;
      }

      if (hasActiveAppServerControlSelectionInPanel(state.panel)) {
        continue;
      }

      renderCurrentAgentView(sessionId, { immediate: true });
    }
  });
  appServerControlSelectionGuardBound = true;
}

function bindAppServerControlSettingsRendering(): void {
  if (
    appServerControlSettingsRenderBound ||
    typeof window === 'undefined' ||
    typeof window.addEventListener !== 'function'
  ) {
    return;
  }

  window.addEventListener('midterm:agent-view-settings-changed', () => {
    for (const [sessionId, state] of viewStates) {
      state.renderDirty = true;
      if (isAppServerControlViewVisible(sessionId)) {
        renderCurrentAgentView(sessionId, { immediate: true });
      }
    }
  });
  appServerControlSettingsRenderBound = true;
}

function isAppServerControlViewVisible(sessionId: string): boolean {
  if (getActiveTab(sessionId) !== 'agent') {
    return false;
  }

  if (isSessionVisibleInTilingLayout(sessionId)) {
    return true;
  }

  const activeSessionId = $activeSessionId.get();
  return !activeSessionId || activeSessionId === sessionId;
}

function renderAgentView(
  panel: HTMLDivElement,
  snapshot: AppServerControlHistorySnapshot,
  streamConnected: boolean,
  state: SessionAppServerControlViewState,
  historyOnly = false,
): void {
  if (!historyOnly) {
    syncAppServerControlQuickSettingsFromSnapshot(
      snapshot.sessionId,
      snapshot.provider,
      snapshot.quickSettings,
    );
    syncAppServerControlGoal(snapshot, streamConnected);
    syncAgentViewPresentation(panel, snapshot.provider);
    syncAgentSessionTools(snapshot, streamConnected);
    panel.dataset.agentTurnId = snapshot.currentTurn.turnId || '';
  }
  syncRequestInteractionState(state, snapshot.requests);
  const historyEntries = preservePersistentCommandEntries(
    buildAppServerControlHistoryEntries(snapshot),
    state.historyEntries,
    snapshot,
  );
  const runtimeStats = buildAppServerControlRuntimeStats(snapshot);
  state.runtimeStats = runtimeStats;
  const visibleHistoryEntries = historyRender.suppressActiveComposerRequestEntries(
    historyEntries,
    snapshot.requests,
  );
  const optimistic = applyOptimisticAppServerControlTurns(
    snapshot,
    visibleHistoryEntries,
    state.optimisticTurns,
  );
  state.optimisticTurns = optimistic.optimisticTurns;
  const enrichedEntries = withTurnDurationNotes(
    snapshot,
    withTrailingBusyIndicator(
      snapshot,
      withLiveAssistantState(
        snapshot,
        withActivationIssueNotice(
          withInlineAppServerControlStatus(snapshot, optimistic.entries, streamConnected),
          state.activationIssue,
        ),
      ),
      snapshot.requests,
    ),
    state,
  );
  const renderedEntries = stabilizeHistoryEntryOrder(
    filterReadingHistory(enrichedEntries, snapshot.requests, showAgentTechnicalDetails()),
  );
  syncBusyIndicatorTicker({
    snapshot,
    state,
    entries: renderedEntries,
    renderCurrentAgentView,
    updateBusyIndicatorElapsed: historyRender.updateBusyIndicatorElapsed,
    onBusyTick: handleBusyStreamStale,
  });
  if (!historyOnly) historyDom.renderRuntimeStats(panel, runtimeStats);
  historyRender.renderHistory(panel, renderedEntries, snapshot.sessionId);
  if (!historyOnly) {
    historyRender.renderComposerInterruption(panel, snapshot.sessionId, snapshot.requests, state);
    syncAgentTileComposer(
      panel,
      snapshot.sessionId,
      snapshot,
      isSessionVisibleInTilingLayout(snapshot.sessionId),
      (id) => {
        $focusedSessionId.set(id);
      },
    );
  }
  // Run after the caller's refresh finally block; each successful bounded page is measured before another request.
  queueMicrotask(() => {
    void fillHistoryViewportIfNeeded(snapshot.sessionId, state);
  });
}

function bindAppServerControlTurnLifecycle(): void {
  if (appServerControlTurnLifecycleBound || typeof window === 'undefined') {
    return;
  }

  window.addEventListener(
    APP_SERVER_CONTROL_TURN_SUBMITTED_EVENT,
    handleAppServerControlTurnSubmitted,
  );
  window.addEventListener(
    APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT,
    handleAppServerControlTurnAccepted,
  );
  window.addEventListener(APP_SERVER_CONTROL_TURN_FAILED_EVENT, handleAppServerControlTurnFailed);
  appServerControlTurnLifecycleBound = true;
}

function handleAppServerControlTurnSubmitted(event: Event): void {
  const detail = (event as CustomEvent<AppServerControlTurnSubmittedEventDetail>).detail;
  const state = viewStates.get(detail.sessionId);
  if (!state) {
    return;
  }

  state.optimisticTurns = [
    ...state.optimisticTurns.filter((turn) => turn.optimisticId !== detail.optimisticId),
    {
      optimisticId: detail.optimisticId,
      knownUserIds: (state.snapshot ? buildAppServerControlHistoryEntries(state.snapshot) : [])
        .filter((entry) => entry.kind === 'user')
        .map((entry) => entry.id),
      lastObservedEventAt: Date.parse(state.snapshot?.session.lastEventAt ?? '') || 0,
      turnId: null,
      text: (detail.request.text ?? '').trim(),
      attachments: cloneHistoryAttachments(detail.request.attachments),
      submittedAt: new Date().toISOString(),
      status: 'submitted',
    },
  ];
  enterHistoryFollowLive(detail.sessionId, state);
  renderCurrentAgentView(detail.sessionId, { immediate: true });
}

function handleAppServerControlTurnAccepted(event: Event): void {
  const detail = (event as CustomEvent<AppServerControlTurnAcceptedEventDetail>).detail;
  const state = viewStates.get(detail.sessionId);
  if (!state) {
    return;
  }

  state.optimisticTurns = state.optimisticTurns.map((turn) =>
    turn.optimisticId === detail.optimisticId
      ? {
          ...turn,
          turnId: detail.response?.turnId || turn.turnId,
          status: 'accepted',
        }
      : turn,
  );
  state.activationIssue = null;
  state.activationError = null;

  if (!state.streamConnected) {
    openLiveAppServerControlStream(detail.sessionId, state.snapshot?.latestSequence ?? 0);
  }

  renderCurrentAgentView(detail.sessionId);
}

function handleAppServerControlTurnFailed(event: Event): void {
  const detail = (event as CustomEvent<AppServerControlTurnFailedEventDetail>).detail;
  const state = viewStates.get(detail.sessionId);
  if (!state) {
    return;
  }

  state.optimisticTurns = state.optimisticTurns.filter(
    (turn) => turn.optimisticId !== detail.optimisticId,
  );
  renderCurrentAgentView(detail.sessionId);
}

const transferredOptimisticTurns = new Map<string, PendingAppServerControlTurn[]>();

function consumeTransferredOptimisticTurns(sessionId: string): PendingAppServerControlTurn[] {
  const turns = transferredOptimisticTurns.get(sessionId);
  if (!turns) return [];
  transferredOptimisticTurns.delete(sessionId);
  return turns;
}

export function transferOptimisticAgentViewState(fromSessionId: string, toSessionId: string): void {
  if (!fromSessionId || !toSessionId || fromSessionId === toSessionId) {
    return;
  }

  const source = viewStates.get(fromSessionId);
  if (!source || source.optimisticTurns.length === 0) {
    return;
  }

  const turns = [...source.optimisticTurns];
  source.optimisticTurns = [];
  const target = viewStates.get(toSessionId);
  if (target) {
    target.optimisticTurns = [...target.optimisticTurns, ...turns];
    renderCurrentAgentView(toSessionId, { immediate: true });
  } else {
    transferredOptimisticTurns.set(toSessionId, turns);
  }
}

export {
  classifyAppServerControlActivationIssue,
  resolveHistoryBadgeLabel,
} from './activationHelpers';
export {
  buildRenderedDiffLines,
  estimateHistoryEntryHeight,
  resolveHistoryBodyPresentation,
} from './historyContent';
export {
  applyOptimisticAppServerControlTurns,
  buildActivationHistoryEntries,
  buildAppServerControlHistoryEntries,
  buildAppServerControlRuntimeStats,
  formatHistoryMeta,
  formatAppServerControlTurnDuration,
  preservePersistentCommandEntries,
  shouldHideStatusInMeta,
  withActivationIssueNotice,
  withLiveAssistantState,
  withTrailingBusyIndicator,
} from './historyProcessing';
export {
  computeHistoryVirtualWindow,
  hasActiveAppServerControlSelectionInPanel,
  isScrollContainerNearBottom,
  resolveHistoryScrollMode,
} from './historyViewport';
export { createAgentHistoryDom, resolveToolCallOutputLineLimit } from './historyDom';
export { suppressActiveComposerRequestEntries } from './historyRender';
export { applyCanonicalAppServerControlDelta } from './snapshotState';

async function waitForInitialAppServerControlSnapshot(
  sessionId: string,
  state: SessionAppServerControlViewState,
  activationRunId: number,
): Promise<AppServerControlHistorySnapshot> {
  let lastError: unknown = null;
  for (let attempt = 1; attempt <= 12; attempt += 1) {
    ensureAppServerControlActivationIsCurrent(state, activationRunId);
    try {
      const desiredWindowCount = resolveAppServerControlHistoryWindowTargetCount(
        state.historyViewport,
        state.historyWindowCount,
        state.historyObservedHeights.values(),
      );
      state.historyWindowTargetCount = desiredWindowCount;
      const windowRevision = issueHistoryWindowRevision(sessionId, state);
      const snapshot = state.snapshot
        ? await requestAppServerControlHistoryWindow(
            sessionId,
            state,
            state.historyWindowStart,
            state.historyWindowCount,
            windowRevision,
          )
        : await requestAppServerControlHistoryWindow(
            sessionId,
            state,
            undefined,
            desiredWindowCount,
            windowRevision,
          );
      traceAppServerControlHistoryFetch(sessionId, snapshot, 'initial');
      applyAppServerControlHistoryWindowState(state, snapshot);
      ensureAppServerControlActivationIsCurrent(state, activationRunId);
      if (attempt > 1) {
        appendActivationTrace(
          state,
          'positive',
          `history window retry ${attempt}`,
          appServerControlText(
            'appServerControl.activation.snapshotReady.summary',
            'AppServerControl history window became available.',
          ),
          appServerControlFormat(
            'appServerControl.activation.snapshotReady.body',
            'tlbx produced the first canonical AppServerControl history window on retry {attempt}.',
            { attempt },
          ),
        );
      }
      return snapshot;
    } catch (error) {
      if (isStaleAppServerControlActivationError(error)) {
        throw error;
      }
      lastError = error;
      appendActivationTrace(
        state,
        attempt === 12 ? 'attention' : 'warning',
        `history window retry ${attempt}`,
        appServerControlText(
          'appServerControl.activation.snapshotPending',
          'AppServerControl history window not ready yet.',
        ),
        describeError(error),
      );
      renderCurrentAgentView(sessionId);
      if (attempt < 12) {
        const retryDelayMs = [50, 80, 120, 160, 200][Math.min(attempt - 1, 4)] ?? 200;
        await new Promise((resolve) => window.setTimeout(resolve, retryDelayMs));
      }
    }
  }

  throw lastError instanceof Error ? lastError : new Error(String(lastError));
}

async function retryAppServerControlActivation(sessionId: string): Promise<void> {
  const state = viewStates.get(sessionId);
  if (!state || state.activationActionBusy) {
    return;
  }

  state.activationActionBusy = true;
  state.activationIssue = null;
  state.activationError = null;
  appendActivationTrace(
    state,
    'info',
    'retry',
    appServerControlText(
      'appServerControl.activation.retry.summary',
      'Retrying AppServerControl attach.',
    ),
    appServerControlText(
      'appServerControl.activation.retry.detail',
      'tlbx is retrying the live AppServerControl attach for this session.',
    ),
  );
  renderCurrentAgentView(sessionId);

  try {
    await activateAgentView(sessionId);
  } finally {
    const current = viewStates.get(sessionId);
    if (current === state) {
      current.activationActionBusy = false;
      renderCurrentAgentView(sessionId);
    }
  }
}

/* eslint-enable max-lines */
