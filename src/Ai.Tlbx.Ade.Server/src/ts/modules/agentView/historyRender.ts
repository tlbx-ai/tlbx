import { resolveHistoryWheelMotion } from './historyWheel';
import { captureHistorySelection, restoreHistorySelection } from './historySelection';
import { syncQuestionAnswer } from '../smartInput/questionAnswer';
import { t } from '../i18n';
import { getHistoryImagePreviewToken } from './userHistoryReading';
import { showAgentTechnicalDetails } from './historyVisibility';
import {
  HISTORY_FETCH_AHEAD_SCREENS,
  MAX_HISTORY_FILL_ITEMS,
  resolveUnderfilledHistoryWindowRequest,
} from './historyWindowSizing';
import {
  alignHistoryJumpTarget,
  landHistoryJump,
  buildHistoryJumpVirtualWindow,
  clearHistoryJumpTarget,
  isHistoryNavigationActive,
  resolveHistoryJumpEntryIndex,
} from './historyJump';
import {
  HISTORY_PROGRESS_THUMB_INSET_PX,
  resolveCanonicalHistoryCount,
  measureHistoryNavigatorRange,
  measureHistoryNavigatorAnchor,
  resolveHistoryNavigatorGeometry,
  resolveHistoryNavigatorPointerIndex,
  type HistoryNavigatorMapping,
} from './historyNavigator';
import { resolveHistoryBadgeLabel } from './activationHelpers';
import { resolveTurnModelDisplayLabel } from './runtimeStatsFormatting';
import {
  historyLayout,
  historyPositions,
  retainHistoryMeasurementsAcrossWindowShift,
  recordHistoryMeasuredHeight,
  resolveHistoryMeasurementWidthBucket,
  resolveHistoryViewportEntryHeight,
} from './historyMeasurements';
import {
  rebindHistoryGroupAnchor,
  buildHistoryVirtualWindowKey,
  computeHistoryVirtualWindow,
  resolveHistoryRenderScrollTop,
  HISTORY_VIRTUALIZE_AFTER,
  APP_SERVER_CONTROL_HISTORY_OVERSCAN_ITEMS,
  setHistoryScrollMode,
} from './historyViewport';
import { isProposedPlanActionDisabled, resolveToolCallOutputLineLimit } from './historyDom';
import {
  traceAppServerControlHistoryScroll,
  traceRenderedAppServerControlHistoryWindow,
} from './historyTrace';
import type {
  AppServerControlHistoryRequestSummary,
  AppServerControlHistorySnapshot,
} from '../../api/client';
import {
  findFirstIntersectingIndex,
  captureViewportAnchor,
  resolveKernelWindowRequest,
  resolveResizeObserverBorderBoxSize,
  resolveScrollCompensationDelta,
  restoreViewportAnchor,
  syncViewportScrollPosition,
  type VirtualizerAnchor,
  type VirtualizerMeasuredItemChange,
} from '../../utils/virtualizer';
import type {
  ArtifactClusterInfo,
  HistoryPlaceholderBlock,
  HistoryRenderPlan,
  HistoryScrollMetrics,
  HistoryVirtualWindow,
  HistoryViewportMetrics,
  HistoryVisibleEntry,
  AppServerControlHistoryEntry,
  SessionAppServerControlViewState,
} from './types';
/* eslint-disable max-lines -- AppServerControl history rendering/virtualization remains intentionally consolidated while the browser-side virtualizer is being hardened. */

function appServerControlText(key: string, fallback: string): string {
  const translated = t(key);
  return !translated || translated === key ? fallback : translated;
}

const HISTORY_PROGRESS_TOP_ALIGN_THRESHOLD_PX = 1;

function setHistoryAttribute(element: HTMLElement, name: string, value: string): void {
  if (element.getAttribute(name) !== value) element.setAttribute(name, value);
}

function resolveHistoryEntryHeight(
  entry: AppServerControlHistoryEntry,
  state: SessionAppServerControlViewState | undefined,
  clientWidth: number,
): number {
  return resolveHistoryViewportEntryHeight(entry, state, clientWidth);
}

type HistoryRenderDeps = {
  getState: (sessionId: string) => SessionAppServerControlViewState | undefined;
  scheduleHistoryRender: (sessionId: string) => void;
  syncAgentViewPresentation: (
    panel: HTMLDivElement,
    provider: AppServerControlHistorySnapshot['provider'] | null | undefined,
  ) => void;
  createHistoryEntry: (
    entry: AppServerControlHistoryEntry,
    sessionId: string,
    options?: {
      artifactCluster?: ArtifactClusterInfo | null;
      showAssistantBadge?: boolean;
    },
  ) => HTMLElement;
  syncHistoryEntry?: (
    node: HTMLElement,
    entry: AppServerControlHistoryEntry,
    sessionId: string,
    options?: {
      artifactCluster?: ArtifactClusterInfo | null;
      showAssistantBadge?: boolean;
    },
  ) => void;
  syncBusyIndicatorEntry?: (node: HTMLElement, entry: AppServerControlHistoryEntry) => void;
  createHistoryPlaceholderBlock?: (args: {
    heightPx: number;
    itemCount: number;
    direction: 'earlier' | 'later';
    label: string;
    rangeLabel: string;
  }) => HTMLElement;
  createRequestActionBlock: (
    sessionId: string,
    request: AppServerControlHistoryRequestSummary,
    busy: boolean,
    state: SessionAppServerControlViewState,
    surface: 'composer' | 'history',
  ) => HTMLElement;
  pruneHistoryMarkdownCache: (
    state: SessionAppServerControlViewState,
    entries: readonly AppServerControlHistoryEntry[],
  ) => void;
  renderRuntimeStats: (
    panel: HTMLDivElement,
    stats: SessionAppServerControlViewState['runtimeStats'],
  ) => void;
  syncViewportHistoryWindow?: (sessionId: string) => void;
};

const HISTORY_PLACEHOLDER_TARGET_BLOCK_HEIGHT_PX = 960;
const HISTORY_PLACEHOLDER_MAX_BLOCKS = 10;
const PROGRAMMATIC_HISTORY_VIEWPORT_SYNC_SUPPRESS_MS = 200;
const USER_HISTORY_GAP_RECOVERY_GRACE_MS = 900;

export function resolveHistoryRetainedWindowDescriptor(
  _entries: readonly AppServerControlHistoryEntry[],
  state: SessionAppServerControlViewState | undefined,
): {
  windowStart: number;
  windowEnd: number;
  totalCount: number;
} {
  const snapshot = state?.snapshot;
  const totalCount = resolveCanonicalHistoryCount(snapshot);
  const windowStart = Math.max(0, Math.min(totalCount, snapshot?.historyWindowStart ?? 0));
  return {
    windowStart,
    windowEnd: Math.max(
      windowStart,
      Math.min(totalCount, snapshot?.historyWindowEnd ?? windowStart),
    ),
    totalCount,
  };
}

function toHistoryViewportAnchor(
  anchor: VirtualizerAnchor | null,
): SessionAppServerControlViewState['pendingHistoryLayoutAnchor'] {
  if (!anchor) {
    return null;
  }

  return {
    entryId: anchor.key,
    topOffsetPx: anchor.topOffsetPx,
    absoluteIndex: anchor.absoluteIndex,
  };
}

function hasMeasuredHeightAtWidth(
  state: SessionAppServerControlViewState,
  entryId: string,
  width: number,
): boolean {
  const activeBucket = resolveHistoryMeasurementWidthBucket(width);
  if (state.historyMeasuredWidthBucket !== activeBucket) {
    return false;
  }
  return state.historyMeasuredHeights.has(entryId) || state.historyObservedHeights.has(entryId);
}

function findMeasuredVisibleReader(
  state: SessionAppServerControlViewState,
  layout: ReturnType<typeof historyLayout>,
  startIndex: number,
  top: number,
  bottom: number,
  width: number,
) {
  for (let candidateIndex = startIndex; candidateIndex < layout.entries.length; candidateIndex++) {
    const candidateTop = layout.prefixSizes[candidateIndex] ?? 0;
    if (candidateTop >= bottom) break;
    const candidate = layout.entries[candidateIndex];
    if (
      candidate &&
      state.historyRenderedNodes.has(candidate.id) &&
      hasMeasuredHeightAtWidth(state, candidate.id, width)
    ) {
      return {
        entryId: candidate.id,
        absoluteIndex: Math.max(0, (layout.orders.get(candidate.id) ?? candidate.order) - 1),
        topOffsetPx: candidateTop - top,
      };
    }
  }
  return null;
}

// Before ResizeObserver commits a batch, newly expanded rows can overlap
// the reader. Locate the row using the last positioned layout, not its new box.
function positionedReader(
  state: SessionAppServerControlViewState,
  viewport: HTMLDivElement,
  preferMeasuredOnScrollUp = false,
) {
  if (!state.historyCanvas || !state.historyEntries.length) return null;
  const width = resolveHistoryLayoutWidth(viewport, state);
  const layout = historyLayout(state, width);
  const top = viewport.scrollTop - layout.paddingTop;
  const index = findFirstIntersectingIndex(layout.prefixSizes, top);
  const entry = layout.entries[index];
  if (!entry || !state.historyRenderedNodes.has(entry.id)) return null;
  if (
    preferMeasuredOnScrollUp &&
    state.historyLastUserScrollDirection < 0 &&
    !hasMeasuredHeightAtWidth(state, entry.id, width)
  ) {
    const measured = findMeasuredVisibleReader(
      state,
      layout,
      index + 1,
      top,
      top + viewport.clientHeight,
      width,
    );
    if (measured) return measured;
  }
  return {
    entryId: entry.id,
    absoluteIndex: Math.max(0, (layout.orders.get(entry.id) ?? entry.order) - 1),
    topOffsetPx: (layout.prefixSizes[index] ?? 0) - top,
  };
}

function readHistoryReaderAnchor(
  state: SessionAppServerControlViewState,
  preferMeasuredOnScrollUp = false,
) {
  const viewport = state.historyViewport;
  if (!viewport || viewport.clientWidth <= 0 || viewport.clientHeight <= 0) return null;
  const reader = positionedReader(state, viewport, preferMeasuredOnScrollUp);
  if (reader) return reader;
  return toHistoryViewportAnchor(
    captureViewportAnchor({
      viewport,
      renderedNodes: Array.from(state.historyRenderedNodes, ([entryId, rendered]) => ({
        key: entryId,
        node: rendered.node,
        absoluteIndex: resolveAnchorAbsoluteIndex(state, entryId),
      })),
    }),
  );
}

/** Call only after a settled render/restore or a scroll at the confirmed size. */
export function confirmHistoryReaderAnchor(state: SessionAppServerControlViewState): void {
  if (state.historyAutoScrollPinned || state.historyPendingJumpTargetIndex != null) {
    state.historyReaderAnchor = null;
    return;
  }
  if (state.pendingHistoryPrependAnchor || state.pendingHistoryLayoutAnchor) return;
  const viewport = state.historyViewport;
  const anchor = readHistoryReaderAnchor(state);
  if (!viewport || !anchor) return;
  state.historyReaderAnchor = {
    ...anchor,
    scrollTop: viewport.scrollTop,
    width: viewport.clientWidth,
    height: viewport.clientHeight,
  };
}

function historyReaderMatchesViewport(
  anchor: SessionAppServerControlViewState['historyReaderAnchor'],
  viewport: HTMLDivElement,
): boolean {
  return anchor?.width === viewport.clientWidth && anchor.height === viewport.clientHeight;
}

/** ResizeObserver is post-reflow: never capture its already shifted DOM. */
export function prepareHistoryReaderResize(state: SessionAppServerControlViewState): boolean {
  const viewport = state.historyViewport;
  const anchor = state.historyReaderAnchor;
  if (
    !viewport ||
    !anchor ||
    viewport.clientWidth <= 0 ||
    viewport.clientHeight <= 0 ||
    (historyReaderMatchesViewport(anchor, viewport) &&
      !state.historyReaderResizeMeasurementPending) ||
    state.historyAutoScrollPinned ||
    state.historyPendingJumpTargetIndex != null ||
    state.pendingHistoryPrependAnchor ||
    state.pendingHistoryLayoutAnchor
  )
    return false;
  state.pendingHistoryLayoutAnchor = {
    entryId: anchor.entryId,
    topOffsetPx: anchor.topOffsetPx,
    absoluteIndex: anchor.absoluteIndex,
  };
  return true;
}

export function prepareHistoryViewportResize(state: SessionAppServerControlViewState): boolean {
  const viewport = state.historyViewport;
  if (!viewport || viewport.clientHeight <= 0 || viewport.clientWidth <= 0) {
    suspendHistoryViewport(state);
    return false;
  }
  const next = { width: viewport.clientWidth, height: viewport.clientHeight };
  const previous = state.historyViewportSize;
  if (previous && previous.width === next.width && previous.height === next.height) return false;
  prepareHistoryReaderResize(state);
  restoreHistoryReaderBeforePaint(state);
  state.historyViewportSize = next;
  return true;
}

export function restoreHistoryReaderBeforePaint(state: SessionAppServerControlViewState): void {
  const viewport = state.historyViewport;
  const anchor = state.historyReaderAnchor;
  if (
    !viewport ||
    !anchor ||
    state.historyAutoScrollPinned ||
    state.historyPendingJumpTargetIndex != null ||
    state.pendingHistoryPrependAnchor ||
    !state.pendingHistoryLayoutAnchor ||
    (historyReaderMatchesViewport(anchor, viewport) && !state.historyReaderResizeMeasurementPending)
  )
    return;
  const node = state.historyRenderedNodes.get(state.pendingHistoryLayoutAnchor.entryId)?.node;
  if (!node || !node.isConnected) return;
  // The other RO can still carry old-width measurements. Keep recording them,
  // but do not sum a second scroll correction before the render remeasures all rows.
  state.historyReaderResizeMeasurementPending = true;
  restorePendingHistoryAnchor(viewport, state, 'pendingHistoryLayoutAnchor');
}

export function suspendHistoryViewport(state: SessionAppServerControlViewState): void {
  state.historyViewportSize = null;
  state.renderDirty = true;
  if (state.historyPendingViewportSnapshot) {
    state.historyPendingViewportSnapshot = null;
    state.historyViewportSyncPending = true;
    state.historyWindowOnlyRenderPending = false;
  }
  state.historyViewportCommitPending = false;
  state.historyReaderResizeMeasurementPending = false;
}

export function completeHistoryReaderMeasurements(
  state: SessionAppServerControlViewState,
  hasConcreteRows = true,
): void {
  state.historyReaderResizeMeasurementPending = false;
  if (hasConcreteRows) confirmHistoryReaderAnchor(state);
}

function recordPositionedScroll(
  state: SessionAppServerControlViewState,
  viewport: HTMLDivElement,
): boolean {
  const anchor = state.historyReaderAnchor;
  // At a stable viewport size the positioned layout already includes this
  // scroll. Avoid reading scrollHeight and applying the delta a second time.
  if (
    anchor &&
    !state.pendingHistoryLayoutAnchor &&
    !state.historyReaderResizeMeasurementPending &&
    historyReaderMatchesViewport(anchor, viewport)
  ) {
    const reader = positionedReader(state, viewport);
    if (reader) {
      state.historyReaderAnchor = {
        ...reader,
        width: anchor.width,
        height: anchor.height,
        scrollTop: viewport.scrollTop,
      };
      return true;
    }
  }
  return false;
}

export function recordHistoryReaderScroll(
  state: SessionAppServerControlViewState,
  userInitiated: boolean,
): boolean {
  const viewport = state.historyViewport;
  if (!viewport) return false;
  if (state.historyAutoScrollPinned || state.historyPendingJumpTargetIndex != null) {
    state.historyReaderAnchor = null;
    return false;
  }
  if (state.pendingHistoryPrependAnchor) return false;
  const anchor = state.historyReaderAnchor;
  if (recordPositionedScroll(state, viewport)) return false;
  if (anchor && userInitiated) {
    // Reflow may clamp scrollTop before its queued scroll event, even while a
    // recent input timestamp is still active. Only movement beyond that clamp
    // belongs to wheel/touch/key momentum.
    const baseline = Math.max(
      0,
      Math.min(anchor.scrollTop, viewport.scrollHeight - viewport.clientHeight),
    );
    const delta = viewport.scrollTop - baseline;
    anchor.topOffsetPx -= delta;
    anchor.scrollTop = viewport.scrollTop;
    if (state.pendingHistoryLayoutAnchor) state.pendingHistoryLayoutAnchor.topOffsetPx -= delta;
  }
  if (historyReaderMatchesViewport(anchor, viewport) && state.historyReaderResizeMeasurementPending)
    return false;
  if (prepareHistoryReaderResize(state)) return true;
  // Scroll can precede the viewport RO. Do not confirm post-reflow geometry.
  if (anchor && !historyReaderMatchesViewport(anchor, viewport)) return false;
  confirmHistoryReaderAnchor(state);
  return false;
}

function updateBusyIndicatorElapsedInState(
  state: SessionAppServerControlViewState | undefined,
  elapsedText: string,
): boolean {
  if (!state) {
    return false;
  }

  for (const rendered of state.historyRenderedNodes.values()) {
    if (!rendered.entry.busyIndicator) {
      continue;
    }

    const elapsed = rendered.node.querySelector<HTMLElement>('.agent-history-busy-elapsed');
    if (!elapsed) {
      return false;
    }

    elapsed.textContent = elapsedText;
    rendered.entry.busyElapsedText = elapsedText;
    return true;
  }

  return false;
}

export function restorePendingHistoryAnchor(
  viewport: HTMLDivElement,
  state: SessionAppServerControlViewState,
  key: 'pendingHistoryPrependAnchor' | 'pendingHistoryLayoutAnchor',
): boolean {
  const anchor = state[key];
  if (!anchor) {
    return false;
  }
  const node = state.historyRenderedNodes.get(anchor.entryId)?.node;
  if (!node || !node.isConnected || typeof node.getBoundingClientRect !== 'function') {
    if (!state.historyEntries.some((entry) => entry.id === anchor.entryId)) {
      state[key] = null;
      if (
        !state.pendingHistoryPrependAnchor &&
        !state.pendingHistoryLayoutAnchor &&
        !state.historyAutoScrollPinned
      ) {
        setHistoryScrollMode(state, 'browse');
      }
    }
    return false;
  }

  state[key] = null;
  if (key === 'pendingHistoryPrependAnchor') state.pendingHistoryLayoutAnchor = null;
  setHistoryScrollMode(state, 'browse');
  suppressViewportWindowSync(state);
  // Positioned rows already carry their canonical prefix coordinate. Restore
  // from that coordinate instead of forcing a fresh row layout after hydration.
  const positionedTop =
    state.historyCanvas && node.parentElement === state.historyCanvas
      ? Number.parseFloat(node.style.top)
      : Number.NaN;
  const adjusted = Number.isFinite(positionedTop)
    ? syncViewportScrollPosition(
        viewport,
        (Number.parseFloat(getComputedStyle(viewport).paddingTop) || 0) +
          positionedTop -
          anchor.topOffsetPx,
      )
    : restoreViewportAnchor({
        viewport,
        anchor: {
          key: anchor.entryId,
          topOffsetPx: anchor.topOffsetPx,
          absoluteIndex: anchor.absoluteIndex,
        },
        resolveNode: (entryId) => state.historyRenderedNodes.get(entryId)?.node,
      });
  state.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, state);
  confirmHistoryReaderAnchor(state);
  return adjusted;
}

export function resolveMeasurementBrowseAnchorIndex(
  state: SessionAppServerControlViewState,
  viewport: HTMLDivElement,
): number | null {
  if (
    state.historyAutoScrollPinned ||
    state.historyReaderResizeMeasurementPending ||
    state.pendingHistoryPrependAnchor !== null ||
    state.pendingHistoryLayoutAnchor !== null
  ) {
    return null;
  }

  // The navigator tracks the center. Only changes above the first visible
  // row should move scrollTop; growth inside the row must not move its top.
  const reader = positionedReader(state, viewport);
  if (reader) return reader.absoluteIndex;
  return (
    captureViewportAnchor({
      viewport,
      renderedNodes: Array.from(state.historyRenderedNodes, ([entryId, rendered]) => ({
        key: entryId,
        node: rendered.node,
        absoluteIndex: resolveAnchorAbsoluteIndex(state, entryId),
      })),
    })?.absoluteIndex ?? null
  );
}

function resolveHistoryLayoutWidth(
  viewport: Pick<HTMLDivElement, 'clientWidth'>,
  state?: SessionAppServerControlViewState,
): number {
  const canvasWidth = state?.historyCanvas?.clientWidth ?? 0;
  if (Number.isFinite(canvasWidth) && canvasWidth > 0) {
    return canvasWidth;
  }
  return viewport.clientWidth;
}

function syncPositionedHistoryRows(state: SessionAppServerControlViewState): void {
  const canvas = state.historyCanvas;
  const viewport = state.historyViewport;
  if (!canvas || !viewport) return;
  const width = resolveHistoryLayoutWidth(viewport, state);
  const layout = historyLayout(state, width);
  layout.entries.forEach((entry, index) => {
    const node = state.historyRenderedNodes.get(entry.id)?.node;
    if (!node) return;
    const value = `${layout.prefixSizes[index]}px`;
    if (node.style.top !== value) node.style.top = value;
  });
  const height = `${layout.totalSize}px`;
  if (canvas.style.height !== height) canvas.style.height = height;
}

function collectNewlyMeasuredIndicesAtOrAfter(
  changes: readonly VirtualizerMeasuredItemChange[],
  baseAnchorIndex: number,
): Set<number> {
  const indices = new Set<number>();
  for (const change of changes) {
    if (change.wasUnmeasured && change.absoluteIndex >= baseAnchorIndex) {
      indices.add(change.absoluteIndex);
    }
  }
  return indices;
}

function resolveLayoutEntryAbsoluteIndex(
  layout: ReturnType<typeof historyLayout>,
  entry: AppServerControlHistoryEntry,
): number {
  return Math.max(0, (layout.orders.get(entry.id) ?? entry.order) - 1);
}

function findStableVisibleAnchorIndex(args: {
  state: SessionAppServerControlViewState;
  layout: ReturnType<typeof historyLayout>;
  firstIndex: number;
  bottom: number;
  baseAnchorIndex: number;
  newlyMeasuredIndices: ReadonlySet<number>;
}): number {
  let lastVisibleAbsIndex = args.baseAnchorIndex;
  for (let index = args.firstIndex; index < args.layout.entries.length; index += 1) {
    if ((args.layout.prefixSizes[index] ?? 0) >= args.bottom) {
      break;
    }
    const entry = args.layout.entries[index];
    if (!entry) continue;
    const absIndex = resolveLayoutEntryAbsoluteIndex(args.layout, entry);
    lastVisibleAbsIndex = absIndex;
    if (!args.newlyMeasuredIndices.has(absIndex) && args.state.historyRenderedNodes.has(entry.id)) {
      return absIndex;
    }
  }
  return lastVisibleAbsIndex + 1;
}

function resolveEffectiveMeasurementAnchorIndex(args: {
  state: SessionAppServerControlViewState;
  viewport: HTMLDivElement;
  baseAnchorIndex: number | null;
  layout: ReturnType<typeof historyLayout>;
  changes: readonly VirtualizerMeasuredItemChange[];
}): number | null {
  const { state, viewport, baseAnchorIndex, layout, changes } = args;
  if (baseAnchorIndex === null || changes.length === 0 || !layout.entries.length) {
    return baseAnchorIndex;
  }

  const newlyMeasuredIndices = collectNewlyMeasuredIndicesAtOrAfter(changes, baseAnchorIndex);
  if (newlyMeasuredIndices.size === 0) {
    return baseAnchorIndex;
  }

  const top = viewport.scrollTop - layout.paddingTop;
  const firstIndex = findFirstIntersectingIndex(layout.prefixSizes, top);
  const firstEntry = layout.entries[firstIndex];
  const firstTopOffsetPx = (layout.prefixSizes[firstIndex] ?? 0) - top;
  const firstAbsIndex = firstEntry
    ? resolveLayoutEntryAbsoluteIndex(layout, firstEntry)
    : baseAnchorIndex;
  const topRowEnteredFromAbove = newlyMeasuredIndices.has(firstAbsIndex) && firstTopOffsetPx < 0;

  // When scrolling upward or revealing the bottom of a previously unmeasured row
  // whose top sits above the viewport, anchor to the first stable visible row below
  // it instead of the newly measured row's offscreen top edge. Otherwise one wheel
  // notch inherits the row's full estimate error as a downward jump.
  if (state.historyLastUserScrollDirection >= 0 && !topRowEnteredFromAbove) {
    return baseAnchorIndex;
  }

  return findStableVisibleAnchorIndex({
    state,
    layout,
    firstIndex,
    bottom: top + viewport.clientHeight,
    baseAnchorIndex,
    newlyMeasuredIndices,
  });
}

function collectHistoryMeasurementChanges(args: {
  state: SessionAppServerControlViewState;
  viewport: HTMLDivElement;
  records: readonly ResizeObserverEntry[];
  preMeasureLayout: ReturnType<typeof historyLayout>;
}): VirtualizerMeasuredItemChange[] {
  const { state, viewport, records, preMeasureLayout } = args;
  const changes: VirtualizerMeasuredItemChange[] = [];
  const layoutWidth = resolveHistoryLayoutWidth(viewport, state);

  const positions = preMeasureLayout.orders;
  for (const record of records) {
    const target = record.target as HTMLElement;
    const entryId = target.dataset.appServerControlEntryId;
    if (!entryId) {
      continue;
    }

    const rendered = state.historyRenderedNodes.get(entryId);
    if (!rendered || rendered.node !== target || !target.isConnected) continue;
    const entry = rendered.entry;
    const wasUnmeasured = !hasMeasuredHeightAtWidth(state, entryId, layoutWidth);
    const previousSize = resolveHistoryViewportEntryHeight(entry, state, layoutWidth);
    const sizeChanged = recordHistoryMeasuredHeight(
      state,
      entryId,
      resolveResizeObserverBorderBoxSize(record),
      layoutWidth,
    );
    rendered.lastMeasuredWidthBucket = state.historyMeasuredWidthBucket;
    if (!sizeChanged) {
      continue;
    }

    const nextSize = resolveHistoryViewportEntryHeight(entry, state, layoutWidth);
    changes.push({
      absoluteIndex: Math.max(0, (positions.get(entryId) ?? Math.round(entry.order)) - 1),
      previousSize,
      nextSize,
      wasUnmeasured,
    });
  }

  return changes;
}

function shouldReconcileMeasuredHistory(
  current: SessionAppServerControlViewState,
  bucketChanged: boolean,
): boolean {
  if (bucketChanged || current.historyReaderResizeMeasurementPending) return true;
  if (current.historyEntries.length > HISTORY_VIRTUALIZE_AFTER) return true;
  const leading = current.historyLeadingPlaceholders as readonly unknown[] | undefined;
  const trailing = current.historyTrailingPlaceholders as readonly unknown[] | undefined;
  return (leading?.length ?? 0) > 0 || (trailing?.length ?? 0) > 0;
}

function commitHistoryMeasurementChanges(args: {
  sessionId: string;
  current: SessionAppServerControlViewState;
  viewport: HTMLDivElement;
  measurementChanges: readonly VirtualizerMeasuredItemChange[];
  bucketChanged: boolean;
  browseAnchorIndex: number | null;
  preMeasureLayout: ReturnType<typeof historyLayout>;
  beforeScrollTop: number;
  scheduleHistoryRender: (sessionId: string) => void;
}): void {
  const {
    sessionId,
    current,
    viewport,
    measurementChanges,
    bucketChanged,
    browseAnchorIndex,
    preMeasureLayout,
    beforeScrollTop,
    scheduleHistoryRender,
  } = args;
  syncPositionedHistoryRows(current);

  if (current.historyPendingJumpTargetIndex != null) {
    suppressViewportWindowSync(current);
    alignHistoryJumpTarget(viewport, current);
    current.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, current);
    scheduleHistoryRender(sessionId);
    return;
  }

  const effectiveAnchorIndex = resolveEffectiveMeasurementAnchorIndex({
    state: current,
    viewport,
    baseAnchorIndex: browseAnchorIndex,
    layout: preMeasureLayout,
    changes: measurementChanges,
  });
  const compensationDelta = resolveScrollCompensationDelta({
    changes: measurementChanges,
    anchorAbsoluteIndex: effectiveAnchorIndex ?? undefined,
  });
  if (current.historyAutoScrollPinned) {
    suppressViewportWindowSync(current);
    syncViewportScrollPosition(viewport, viewport.scrollHeight - viewport.clientHeight);
    current.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, current);
  } else if (compensationDelta !== 0) {
    suppressViewportWindowSync(current);
    syncViewportScrollPosition(viewport, beforeScrollTop + compensationDelta);
    current.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, current);
    confirmHistoryReaderAnchor(current);
  }

  if (shouldReconcileMeasuredHistory(current, bucketChanged)) {
    scheduleHistoryRender(sessionId);
  }
}

function invalidateObservedHistoryNode(
  state: SessionAppServerControlViewState,
  node: HTMLElement,
): void {
  if (state.historyObservedNodes?.delete(node)) {
    state.historyMeasurementObserver?.unobserve(node);
  }
}

function resolveMeasuredHistoryRowTarget(
  current: SessionAppServerControlViewState | undefined,
  row: HTMLElement,
) {
  const viewport = current?.historyViewport;
  const entryId = row.dataset.appServerControlEntryId;
  if (
    !current ||
    !viewport ||
    !entryId ||
    viewport.clientHeight <= 0 ||
    viewport.clientWidth <= 0
  ) {
    return null;
  }
  const rendered = current.historyRenderedNodes.get(entryId);
  if (!rendered || rendered.node !== row || !row.isConnected) return null;
  const measuredHeight =
    typeof row.getBoundingClientRect === 'function' ? row.getBoundingClientRect().height : 0;
  if (!Number.isFinite(measuredHeight) || measuredHeight <= 0) return null;
  return { current, viewport, entryId, rendered, measuredHeight };
}

function reconcileMeasuredHistoryRowNode(args: {
  sessionId: string;
  row: HTMLElement;
  getState: (sessionId: string) => SessionAppServerControlViewState | undefined;
  scheduleHistoryRender: (sessionId: string) => void;
}): void {
  const target = resolveMeasuredHistoryRowTarget(args.getState(args.sessionId), args.row);
  if (!target) return;

  const { current, viewport, entryId, rendered, measuredHeight } = target;
  const layoutWidth = resolveHistoryLayoutWidth(viewport, current);
  const previousWidthBucket = current.historyMeasuredWidthBucket;
  const preMeasureLayout = historyLayout(current, layoutWidth);
  const browseAnchorIndex = resolveMeasurementBrowseAnchorIndex(current, viewport);
  const beforeScrollTop = viewport.scrollTop;
  const positions = preMeasureLayout.orders;
  const wasUnmeasured = !hasMeasuredHeightAtWidth(current, entryId, layoutWidth);
  const previousSize = resolveHistoryViewportEntryHeight(rendered.entry, current, layoutWidth);
  const sizeChanged = recordHistoryMeasuredHeight(current, entryId, measuredHeight, layoutWidth);
  rendered.lastMeasuredWidthBucket = current.historyMeasuredWidthBucket;
  const bucketChanged = current.historyMeasuredWidthBucket !== previousWidthBucket;
  if (!sizeChanged && !bucketChanged) return;

  const nextSize = resolveHistoryViewportEntryHeight(rendered.entry, current, layoutWidth);
  commitHistoryMeasurementChanges({
    sessionId: args.sessionId,
    current,
    viewport,
    measurementChanges: sizeChanged
      ? [
          {
            absoluteIndex: Math.max(
              0,
              (positions.get(entryId) ?? Math.round(rendered.entry.order)) - 1,
            ),
            previousSize,
            nextSize,
            wasUnmeasured,
          },
        ]
      : [],
    bucketChanged,
    browseAnchorIndex,
    preMeasureLayout,
    beforeScrollTop,
    scheduleHistoryRender: args.scheduleHistoryRender,
  });
}

export function syncHistoryMeasurementObserver(args: {
  sessionId: string;
  state: SessionAppServerControlViewState;
  visibleEntries: readonly HistoryVisibleEntry[];
  getState: (sessionId: string) => SessionAppServerControlViewState | undefined;
  scheduleHistoryRender: (sessionId: string) => void;
}): void {
  if (typeof ResizeObserver !== 'function') {
    return;
  }

  args.state.historyMeasurementObserver ??= new ResizeObserver((records) => {
    const current = args.getState(args.sessionId);
    const viewport = current?.historyViewport;
    if (!current || !viewport) {
      return;
    }

    if (viewport.clientHeight <= 0 || viewport.clientWidth <= 0) {
      suspendHistoryViewport(current);
      return;
    }
    prepareHistoryReaderResize(current);
    restoreHistoryReaderBeforePaint(current);
    const layoutWidth = resolveHistoryLayoutWidth(viewport, current);
    const previousWidthBucket = current.historyMeasuredWidthBucket;
    const preMeasureLayout = historyLayout(current, layoutWidth);
    const browseAnchorIndex = resolveMeasurementBrowseAnchorIndex(current, viewport);
    const before = viewport.scrollTop;
    const measurementChanges = collectHistoryMeasurementChanges({
      state: current,
      viewport,
      records,
      preMeasureLayout,
    });
    const bucketChanged = current.historyMeasuredWidthBucket !== previousWidthBucket;
    if (measurementChanges.length === 0 && !bucketChanged) {
      if (current.historyReaderResizeMeasurementPending) args.scheduleHistoryRender(args.sessionId);
      return;
    }
    commitHistoryMeasurementChanges({
      sessionId: args.sessionId,
      current,
      viewport,
      measurementChanges,
      bucketChanged,
      browseAnchorIndex,
      preMeasureLayout,
      beforeScrollTop: before,
      scheduleHistoryRender: args.scheduleHistoryRender,
    });
  });

  const observed = (args.state.historyObservedNodes ??= new Set());
  const next = new Set<HTMLElement>();
  for (const visibleEntry of args.visibleEntries) {
    const node = args.state.historyRenderedNodes.get(visibleEntry.key)?.node;
    if (!node) continue;
    next.add(node);
    if (!observed.has(node)) {
      args.state.historyMeasurementObserver.observe(node, { box: 'border-box' });
    }
  }
  // Reobserving unchanged rows emits fresh initial records on every render,
  // feeding another measurement/render cycle back into active scrolling.
  for (const node of observed) {
    if (!next.has(node)) args.state.historyMeasurementObserver.unobserve(node);
  }
  args.state.historyObservedNodes = next;
}

function buildVisibleHistoryEntries(args: {
  entries: readonly AppServerControlHistoryEntry[];
  visibleStart: number;
  visibleEnd: number;
  state: SessionAppServerControlViewState | undefined;
  resolveCluster: (
    entries: readonly AppServerControlHistoryEntry[],
    absoluteIndex: number,
  ) => ArtifactClusterInfo | null;
  reuseSignatures?: boolean;
  offsetTopPx: number;
  resolveEntryHeight: (entry: AppServerControlHistoryEntry) => number;
  buildSignature: (
    entry: AppServerControlHistoryEntry,
    cluster: ArtifactClusterInfo | null,
    state: SessionAppServerControlViewState | undefined,
    showAssistantBadge: boolean,
  ) => string;
}): HistoryVisibleEntry[] {
  const { entries, visibleStart, visibleEnd, state, resolveCluster, buildSignature } = args;
  let nextTop = args.offsetTopPx;
  return entries.slice(visibleStart, visibleEnd).map((entry, visibleIndex) => {
    const offsetTopPx = nextTop;
    nextTop += args.resolveEntryHeight(entry);
    const absoluteIndex = visibleStart + visibleIndex;
    const cluster = resolveCluster(entries, absoluteIndex);
    const showAssistantBadge = shouldShowAssistantBadge(entries, absoluteIndex);
    const previous = state?.historyRenderedNodes.get(entry.id);
    return {
      key: entry.id,
      offsetTopPx,
      entry,
      cluster,
      showAssistantBadge,
      signature:
        args.reuseSignatures && previous?.entry === entry
          ? previous.signature
          : buildSignature(entry, cluster, state, showAssistantBadge),
    };
  });
}

function hasEarlierAssistantInTurn(
  entries: readonly AppServerControlHistoryEntry[],
  absoluteIndex: number,
  sourceTurnId: string,
): boolean {
  for (let index = absoluteIndex - 1; index >= 0; index -= 1) {
    const previous = entries[index];
    if (previous?.kind === 'assistant' && (previous.sourceTurnId?.trim() ?? '') === sourceTurnId) {
      return true;
    }
  }

  return false;
}

function didUserStartMostRecentUntaggedRun(
  entries: readonly AppServerControlHistoryEntry[],
  absoluteIndex: number,
): boolean {
  for (let index = absoluteIndex - 1; index >= 0; index -= 1) {
    const previous = entries[index];
    if (!previous) {
      continue;
    }

    if (previous.kind === 'assistant') {
      return false;
    }

    if (previous.kind === 'user') {
      return true;
    }
  }

  return true;
}

function shouldShowAssistantBadge(
  entries: readonly AppServerControlHistoryEntry[],
  absoluteIndex: number,
): boolean {
  const entry = entries[absoluteIndex];
  if (!entry || entry.kind !== 'assistant') {
    return false;
  }

  const sourceTurnId = entry.sourceTurnId?.trim() ?? '';
  return sourceTurnId
    ? !hasEarlierAssistantInTurn(entries, absoluteIndex, sourceTurnId)
    : didUserStartMostRecentUntaggedRun(entries, absoluteIndex);
}

function resolveAnchorAbsoluteIndex(
  state: SessionAppServerControlViewState,
  entryId: string,
): number {
  const viewport = state.historyViewport;
  const positions = viewport
    ? historyLayout(state, resolveHistoryLayoutWidth(viewport, state)).orders
    : historyPositions(state.snapshot, state.historyEntries);
  const entryOrder =
    positions.get(entryId) ?? state.historyEntries.find((entry) => entry.id === entryId)?.order;
  if (typeof entryOrder === 'number' && Number.isFinite(entryOrder) && entryOrder > 0) {
    return clampHistoryAbsoluteIndex(
      Math.floor(entryOrder) - 1,
      resolveCanonicalHistoryCount(state.snapshot),
    );
  }

  const historyWindowStart = resolveHistoryRetainedWindowDescriptor(
    state.historyEntries,
    state,
  ).windowStart;
  return historyWindowStart;
}

function buildHistoryAttachmentToken(entry: AppServerControlHistoryEntry): string {
  return (entry.attachments ?? [])
    .map((attachment) =>
      [attachment.kind, attachment.displayName, attachment.path, attachment.mimeType ?? ''].join(
        ':',
      ),
    )
    .join('|');
}

function buildHistoryClusterToken(cluster: ArtifactClusterInfo | null): string {
  return cluster
    ? [cluster.position, cluster.label ?? '', cluster.count, cluster.onlyTools ? '1' : '0'].join(
        ':',
      )
    : '';
}

function buildHistoryActionToken(entry: AppServerControlHistoryEntry): string {
  return (entry.actions ?? [])
    .map((action) => [action.id, action.label, action.style, action.busyLabel ?? ''].join(':'))
    .join('|');
}

function readHistoryNavigatorRows(state: SessionAppServerControlViewState) {
  const viewport = state.historyViewport;
  const canonicalOrders = viewport
    ? historyLayout(state, resolveHistoryLayoutWidth(viewport, state)).orders
    : new Map<string, number>();
  return Array.from(state.historyRenderedNodes)
    .filter(([entryId]) => canonicalOrders.has(entryId))
    .map(([entryId, rendered]) => {
      const rect = rendered.node.getBoundingClientRect();
      return {
        absoluteIndex: Math.max(0, (canonicalOrders.get(entryId) ?? 1) - 1),
        top: rect.top,
        bottom: rect.bottom,
      };
    });
}

// The same positioned coordinates drive the progress rail and the reading anchor.
// Read them once, without forcing row layout after the rail's style writes.
function visibleNavigatorRows(state: SessionAppServerControlViewState, viewport: HTMLDivElement) {
  const layout = historyLayout(state, resolveHistoryLayoutWidth(viewport, state));
  const top = viewport.scrollTop - layout.paddingTop;
  const bottom = top + viewport.clientHeight;
  const rows = [];
  for (
    let i = findFirstIntersectingIndex(layout.prefixSizes, top);
    i < layout.entries.length;
    i++
  ) {
    const y = layout.prefixSizes[i] ?? 0;
    if (y >= bottom) break;
    const entry = layout.entries[i];
    const order = entry && layout.orders.get(entry.id);
    if (order)
      rows.push({
        absoluteIndex: order - 1,
        top: y - top,
        bottom: (layout.prefixSizes[i + 1] ?? y) - top,
      });
  }
  return rows;
}

function clampHistoryAbsoluteIndex(index: number, historyCount: number): number {
  if (historyCount <= 0) {
    return 0;
  }

  return Math.max(0, Math.min(historyCount - 1, Math.round(index)));
}

function readHistoryViewportMetrics(
  container: HTMLDivElement,
  state?: SessionAppServerControlViewState,
): HistoryViewportMetrics {
  return {
    scrollTop: container.scrollTop,
    clientHeight: container.clientHeight,
    clientWidth: resolveHistoryLayoutWidth(container, state),
  };
}

function readHistoryScrollMetrics(
  container: HTMLDivElement,
  _state?: SessionAppServerControlViewState,
): HistoryScrollMetrics {
  return {
    scrollTop: container.scrollTop,
    clientHeight: container.clientHeight,
    scrollHeight: container.scrollHeight,
  };
}

function resolveHistoryNavigatorAnchorIndex(
  state: SessionAppServerControlViewState,
  viewport: HTMLDivElement,
  rows: ReturnType<typeof visibleNavigatorRows> | null,
): number | null {
  const retained = resolveHistoryRetainedWindowDescriptor(state.historyEntries, state);
  const count = retained.totalCount;
  if (count <= 0) return null;
  if (isHistoryNavigationActive(state) && typeof state.historyNavigatorDragTargetIndex === 'number')
    return clampHistoryAbsoluteIndex(state.historyNavigatorDragTargetIndex, count);
  if (state.historyAutoScrollPinned) return count - 1;
  if (!rows) {
    const cached = resolveCachedHistoryNavigatorAnchorIndex(state, count);
    if (cached !== null) return cached;
  }
  const height = viewport.clientHeight;
  if (
    retained.windowEnd >= count &&
    viewport.scrollHeight - height - viewport.scrollTop <= HISTORY_PROGRESS_TOP_ALIGN_THRESHOLD_PX
  )
    return count - 1;
  if (!retained.windowStart && viewport.scrollTop <= HISTORY_PROGRESS_TOP_ALIGN_THRESHOLD_PX)
    return 0;
  const measured = measureHistoryNavigatorAnchor(
    0,
    height,
    rows ?? visibleNavigatorRows(state, viewport),
  );
  return clampHistoryAbsoluteIndex(
    measured ??
      resolveCachedHistoryNavigatorAnchorIndex(state, count) ??
      (retained.windowStart + retained.windowEnd - 1) / 2,
    count,
  );
}

function resolveCachedHistoryNavigatorAnchorIndex(
  state: SessionAppServerControlViewState,
  totalCount: number,
): number | null {
  if (state.historyPendingJumpTargetIndex != null) {
    const pinned = state.historyJumpTargetEntryId
      ? historyPositions(state.snapshot).get(state.historyJumpTargetEntryId)
      : null;
    return clampHistoryAbsoluteIndex(
      pinned ? pinned - 1 : state.historyPendingJumpTargetIndex,
      totalCount,
    );
  }
  const anchorIndex = state.historyNavigatorAnchorIndex;
  return anchorIndex !== null && Number.isFinite(anchorIndex)
    ? clampHistoryAbsoluteIndex(anchorIndex, totalCount)
    : null;
}

function prepareHistoryProgressNavigator(
  host: HTMLDivElement,
  thumb: HTMLDivElement,
  historyCount: number,
): boolean {
  if (host.hidden) host.hidden = false;

  const ready = historyCount > 0;
  const readyValue = ready ? 'true' : 'false';
  if (host.dataset.ready !== readyValue) host.dataset.ready = readyValue;
  const tabIndex = ready ? 0 : -1;
  if (host.tabIndex !== tabIndex) host.tabIndex = tabIndex;
  setHistoryAttribute(host, 'aria-disabled', ready ? 'false' : 'true');
  if (ready) {
    return false;
  }

  if (thumb.style.height !== '') thumb.style.height = '';
  thumb.style.top = `${HISTORY_PROGRESS_THUMB_INSET_PX}px`;
  thumb.style.translate = '0px 0px';
  host.dataset.mode = 'browse';
  setHistoryAttribute(host, 'aria-valuemin', '0');
  setHistoryAttribute(host, 'aria-valuemax', '0');
  setHistoryAttribute(host, 'aria-valuenow', '0');
  setHistoryAttribute(
    host,
    'aria-valuetext',
    appServerControlText('appServerControl.history.navigator.empty', 'No history'),
  );
  return true;
}

function applyHistoryProgressNavigatorPosition(args: {
  host: HTMLDivElement;
  thumb: HTMLDivElement;
  historyCount: number;
  anchorIndex: number | null;
  visibleCount: number;
  mode: SessionAppServerControlViewState['historyNavigatorMode'];
  mapping?: HistoryNavigatorMapping | null;
}): void {
  const { host, thumb, anchorIndex, visibleCount, mode } = args;
  const historyCount = args.mapping ? args.mapping.geometry.maximumIndex + 1 : args.historyCount;
  const geometry = resolveHistoryNavigatorGeometry({
    trackHeightPx: args.mapping
      ? args.mapping.geometry.travelPx + args.mapping.geometry.thumbHeightPx
      : Math.max(0, host.clientHeight - HISTORY_PROGRESS_THUMB_INSET_PX * 2),
    historyCount,
    visibleCount,
    anchorIndex: anchorIndex ?? historyCount - 1,
    ...(args.mapping ? { renderedThumbHeightPx: args.mapping.geometry.thumbHeightPx } : {}),
  });

  if (host.dataset.mode !== mode) host.dataset.mode = mode;
  setHistoryAttribute(host, 'aria-valuemin', '1');
  setHistoryAttribute(host, 'aria-valuemax', String(Math.max(1, historyCount)));
  setHistoryAttribute(
    host,
    'aria-valuenow',
    String(anchorIndex === null ? Math.max(1, historyCount) : anchorIndex + 1),
  );
  setHistoryAttribute(
    host,
    'aria-valuetext',
    anchorIndex === null
      ? `${historyCount}`
      : `${anchorIndex + 1} ${appServerControlText('appServerControl.history.navigator.of', 'of')} ${historyCount}`,
  );
  const height = `${geometry.thumbHeightPx}px`;
  if (thumb.style.height !== height) thumb.style.height = height;
  const top = `${HISTORY_PROGRESS_THUMB_INSET_PX}px`;
  if (thumb.style.top !== top) thumb.style.top = top;
  const translate = `0px ${geometry.topPx}px`;
  if (thumb.style.translate !== translate) thumb.style.translate = translate;
}

const progressNavScrollTimers = new WeakMap<HTMLElement, ReturnType<typeof setTimeout>>();

function flashHistoryProgressNavigatorScrolling(host: HTMLElement): void {
  if (host.dataset.scrolling !== 'true') host.dataset.scrolling = 'true';
  const prev = progressNavScrollTimers.get(host);
  if (prev !== undefined) globalThis.clearTimeout(prev);
  const timer = globalThis.setTimeout(() => {
    progressNavScrollTimers.delete(host);
    host.dataset.scrolling = 'false';
  }, 1000);
  progressNavScrollTimers.set(host, timer);
}

function syncHistoryProgressNavigatorScrollState(
  host: HTMLElement,
  snapshot: AppServerControlHistorySnapshot | null,
  viewport: HTMLElement | null,
  refreshAnchorFromViewport: boolean,
): void {
  const scrollable =
    Boolean(snapshot?.hasOlderHistory || snapshot?.hasNewerHistory) ||
    (viewport !== null && viewport.scrollHeight > viewport.clientHeight + 8);
  if (host.dataset.scrollable !== String(scrollable)) host.dataset.scrollable = String(scrollable);
  if (scrollable && refreshAnchorFromViewport) {
    flashHistoryProgressNavigatorScrolling(host);
  }
}

function refreshNavigatorRows(
  state: SessionAppServerControlViewState,
  refreshFromViewport: boolean,
  refreshVisibleRange: boolean,
) {
  const viewport = state.historyViewport;
  if (
    !viewport ||
    isHistoryNavigationActive(state) ||
    (!refreshFromViewport && !refreshVisibleRange && state.historyNavigatorVisibleCount !== null)
  )
    return null;
  const rows = visibleNavigatorRows(state, viewport);
  const range = measureHistoryNavigatorRange(0, viewport.clientHeight, rows);
  if (range) state.historyNavigatorVisibleCount = range.end - range.start;
  return rows;
}

function syncHistoryProgressNavigatorUi(
  state: SessionAppServerControlViewState | undefined,
  options: { refreshAnchorFromViewport?: boolean; refreshVisibleRange?: boolean } = {},
): void {
  if (!state?.historyProgressNav || !state.historyProgressThumb) {
    return;
  }
  const host = state.historyProgressNav;
  const thumb = state.historyProgressThumb;

  const snapshot = state.snapshot;
  const historyCount = resolveCanonicalHistoryCount(snapshot);
  if (prepareHistoryProgressNavigator(host, thumb, historyCount)) {
    host.dataset.scrollable = 'false';
    state.historyNavigatorAnchorIndex = null;
    state.historyNavigatorVisibleCount = null;
    return;
  }

  const viewport = state.historyViewport;
  syncHistoryProgressNavigatorScrollState(
    host,
    snapshot,
    viewport,
    options.refreshAnchorFromViewport === true,
  );
  const refreshFromViewport =
    options.refreshAnchorFromViewport === true &&
    !isHistoryNavigationActive(state) &&
    state.historyPendingJumpTargetIndex == null;
  const rows = refreshNavigatorRows(
    state,
    refreshFromViewport,
    options.refreshVisibleRange === true,
  );
  const anchorIndex = viewport
    ? resolveHistoryNavigatorAnchorIndex(state, viewport, refreshFromViewport ? rows : null)
    : historyCount - 1;
  state.historyNavigatorAnchorIndex = anchorIndex;
  applyHistoryProgressNavigatorPosition({
    host,
    thumb,
    historyCount,
    anchorIndex,
    visibleCount: state.historyNavigatorVisibleCount ?? 1,
    mode: state.historyNavigatorMode,
    mapping: state.historyNavigatorDragMapping,
  });
}

export function resolveHistoryNavigatorTarget(args: {
  state: SessionAppServerControlViewState | undefined;
  clientY: number;
  thumbDragOffsetPx?: number | null;
}): { targetIndex: number; atLiveEdge: boolean } | null {
  const { state, clientY, thumbDragOffsetPx } = args;
  const host = state?.historyProgressNav;
  const snapshot = state?.snapshot;
  const historyCount = resolveCanonicalHistoryCount(snapshot);
  if (!state || !host || !snapshot || historyCount <= 0) {
    return null;
  }

  const { trackTopPx, geometry } =
    state.historyNavigatorDragMapping ?? readHistoryNavigatorMapping(state);
  const targetIndex = resolveHistoryNavigatorPointerIndex(
    geometry,
    clientY - trackTopPx,
    typeof thumbDragOffsetPx === 'number' && Number.isFinite(thumbDragOffsetPx)
      ? thumbDragOffsetPx
      : undefined,
  );
  return {
    targetIndex,
    atLiveEdge: targetIndex >= historyCount - 1,
  };
}

export function readHistoryNavigatorMapping(
  state: SessionAppServerControlViewState,
): HistoryNavigatorMapping {
  const host = state.historyProgressNav;
  const paintedCount = Number(host?.getAttribute('aria-valuemax'));
  const count =
    Number.isFinite(paintedCount) && paintedCount > 0
      ? paintedCount
      : resolveCanonicalHistoryCount(state.snapshot);
  const height = state.historyProgressThumb?.getBoundingClientRect().height;
  return {
    trackTopPx: (host?.getBoundingClientRect().top ?? 0) + HISTORY_PROGRESS_THUMB_INSET_PX,
    geometry: resolveHistoryNavigatorGeometry({
      trackHeightPx: Math.max(0, (host?.clientHeight ?? 0) - HISTORY_PROGRESS_THUMB_INSET_PX * 2),
      historyCount: count,
      visibleCount: state.historyNavigatorVisibleCount ?? 1,
      anchorIndex: state.historyNavigatorAnchorIndex ?? count - 1,
      ...(typeof height === 'number' && Number.isFinite(height) && height > 0
        ? { renderedThumbHeightPx: height }
        : {}),
    }),
  };
}
function hasIntersectingRenderedHistoryEntry(
  viewport: HTMLDivElement,
  state: SessionAppServerControlViewState,
): boolean {
  if (typeof viewport.getBoundingClientRect !== 'function') {
    return true;
  }

  const viewportRect = viewport.getBoundingClientRect();
  for (const rendered of state.historyRenderedNodes.values()) {
    if (typeof rendered.node.getBoundingClientRect !== 'function') {
      continue;
    }

    const rect = rendered.node.getBoundingClientRect();
    const offsetTopPx = rect.top - viewportRect.top;
    const offsetBottomPx = rect.bottom - viewportRect.top;
    if (offsetBottomPx >= 0 && offsetTopPx <= viewport.clientHeight) {
      return true;
    }
  }

  return false;
}

function recoverViewportFromRenderedHistoryGap(
  sessionId: string,
  viewport: HTMLDivElement,
  state: SessionAppServerControlViewState,
): boolean {
  if (typeof viewport.getBoundingClientRect !== 'function') {
    return false;
  }

  const viewportRect = viewport.getBoundingClientRect();
  let nearestOffsetTopPx: number | null = null;
  let nearestDistancePx: number | null = null;
  for (const rendered of state.historyRenderedNodes.values()) {
    if (typeof rendered.node.getBoundingClientRect !== 'function') {
      continue;
    }

    const rect = rendered.node.getBoundingClientRect();
    const offsetTopPx = rect.top - viewportRect.top;
    const offsetBottomPx = rect.bottom - viewportRect.top;
    if (offsetBottomPx >= 0 && offsetTopPx <= viewport.clientHeight) {
      return false;
    }

    const distancePx =
      offsetTopPx > viewport.clientHeight
        ? offsetTopPx - viewport.clientHeight
        : Math.max(0, -offsetBottomPx);
    if (nearestDistancePx === null || distancePx < nearestDistancePx) {
      nearestDistancePx = distancePx;
      nearestOffsetTopPx = offsetTopPx;
    }
  }

  if (nearestOffsetTopPx === null) {
    return false;
  }

  traceAppServerControlHistoryScroll({
    sessionId,
    reason: 'gap-snap',
    scrollTop: viewport.scrollTop,
    clientHeight: viewport.clientHeight,
    scrollHeight: viewport.scrollHeight,
    historyWindowStart: state.snapshot?.historyWindowStart,
    historyWindowEnd: state.snapshot?.historyWindowEnd,
    historyCount: state.snapshot?.historyCount,
  });
  suppressViewportWindowSync(state);
  const adjusted = syncViewportScrollPosition(
    viewport,
    viewport.scrollTop + nearestOffsetTopPx - 24,
  );
  state.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, state);
  confirmHistoryReaderAnchor(state);
  return adjusted;
}

function suppressViewportWindowSync(state: SessionAppServerControlViewState | undefined): void {
  if (!state) {
    return;
  }

  state.historyViewportSyncSuppressUntil =
    Date.now() + PROGRAMMATIC_HISTORY_VIEWPORT_SYNC_SUPPRESS_MS;
}

function sumHistoryEntryHeights(
  entries: readonly AppServerControlHistoryEntry[],
  start: number,
  end: number,
  resolveEntryHeight: (entry: AppServerControlHistoryEntry) => number,
): number {
  let total = 0;
  for (let index = Math.max(0, start); index < Math.min(entries.length, end); index += 1) {
    const entry = entries[index];
    if (entry) {
      total += resolveEntryHeight(entry);
    }
  }

  return total;
}

function createFallbackHistoryPlaceholderBlock(args: {
  heightPx: number;
  itemCount: number;
  direction: 'earlier' | 'later';
  label: string;
  rangeLabel: string;
}): HTMLDivElement {
  const block = document.createElement('div');
  block.className = 'agent-history-placeholder';
  block.dataset.direction = args.direction;
  block.style.height = `${Math.max(0, Math.round(args.heightPx))}px`;
  return block;
}

function formatHistoryPlaceholderRange(startIndex: number, endIndex: number): string {
  const start = startIndex + 1;
  const end = endIndex;
  if (end <= start) {
    return `${Math.max(1, start)}`;
  }

  return `${Math.max(1, start)}-${Math.max(start, end)}`;
}

function buildHistoryPlaceholderBlocks(args: {
  keyPrefix: string;
  heightPx: number;
  itemCount: number;
  direction: 'earlier' | 'later';
  label: string;
  absoluteStart: number;
}): HistoryPlaceholderBlock[] {
  const roundedHeightPx = Math.max(0, Math.round(args.heightPx));
  if (roundedHeightPx <= 0 || args.itemCount <= 0) {
    return [];
  }

  const blockCount = Math.max(
    1,
    Math.min(
      HISTORY_PLACEHOLDER_MAX_BLOCKS,
      Math.ceil(roundedHeightPx / HISTORY_PLACEHOLDER_TARGET_BLOCK_HEIGHT_PX),
      args.itemCount,
    ),
  );
  const blocks: HistoryPlaceholderBlock[] = [];
  let remainingHeightPx = roundedHeightPx;
  let remainingItemCount = args.itemCount;
  let nextAbsoluteIndex = args.absoluteStart;

  for (let index = 0; index < blockCount; index += 1) {
    const slotsLeft = blockCount - index;
    const blockItemCount = Math.max(1, Math.round(remainingItemCount / slotsLeft));
    const blockHeightPx =
      index === blockCount - 1
        ? remainingHeightPx
        : Math.max(blockItemCount, Math.round(remainingHeightPx / slotsLeft));
    const nextAbsoluteEnd = Math.min(
      args.absoluteStart + args.itemCount,
      nextAbsoluteIndex + blockItemCount,
    );
    blocks.push({
      key: `${args.keyPrefix}-${index}`,
      heightPx: blockHeightPx,
      itemCount: blockItemCount,
      direction: args.direction,
      label: args.label,
      rangeLabel: formatHistoryPlaceholderRange(nextAbsoluteIndex, nextAbsoluteEnd),
    });
    remainingHeightPx = Math.max(0, remainingHeightPx - blockHeightPx);
    remainingItemCount = Math.max(0, remainingItemCount - blockItemCount);
    nextAbsoluteIndex = nextAbsoluteEnd;
  }

  return blocks;
}

function expandHistoryVirtualWindowForPendingAnchor(args: {
  entries: readonly AppServerControlHistoryEntry[];
  virtualWindow: HistoryVirtualWindow;
  state?: SessionAppServerControlViewState | undefined;
  resolveEntryHeight: (entry: AppServerControlHistoryEntry) => number;
}): HistoryVirtualWindow {
  const { entries, virtualWindow, state, resolveEntryHeight } = args;
  if (!state) return virtualWindow;
  const jumpEntryIndex = state.historyJumpTargetEntryId
    ? entries.findIndex((entry) => entry.id === state.historyJumpTargetEntryId)
    : resolveHistoryJumpEntryIndex(
        entries,
        state.snapshot ?? null,
        state.historyPendingJumpTargetIndex,
      );
  if (jumpEntryIndex >= 0) {
    return buildHistoryJumpVirtualWindow(
      entries,
      virtualWindow,
      jumpEntryIndex,
      APP_SERVER_CONTROL_HISTORY_OVERSCAN_ITEMS,
      resolveEntryHeight,
    );
  }
  const anchorEntryId =
    state.pendingHistoryPrependAnchor?.entryId ?? state.pendingHistoryLayoutAnchor?.entryId;
  if (!anchorEntryId) {
    return virtualWindow;
  }

  const anchorIndex = entries.findIndex((entry) => entry.id === anchorEntryId);
  if (anchorIndex < 0) {
    return virtualWindow;
  }

  const corridorStart = Math.max(0, anchorIndex - 1);
  const corridorEnd = Math.min(entries.length, anchorIndex + 2);
  const start = Math.min(virtualWindow.start, corridorStart);
  const end = Math.max(virtualWindow.end, corridorEnd);
  if (start === virtualWindow.start && end === virtualWindow.end) {
    return virtualWindow;
  }

  const extraTopHeight = sumHistoryEntryHeights(
    entries,
    start,
    virtualWindow.start,
    resolveEntryHeight,
  );
  const extraBottomHeight = sumHistoryEntryHeights(
    entries,
    virtualWindow.end,
    end,
    resolveEntryHeight,
  );

  return {
    start,
    end,
    topSpacerPx: Math.max(0, virtualWindow.topSpacerPx - extraTopHeight),
    bottomSpacerPx: Math.max(0, virtualWindow.bottomSpacerPx - extraBottomHeight),
  };
}

/* eslint-disable max-lines-per-function -- AppServerControl history render orchestration is intentionally centralized while the virtualizer contract is still moving. */
export function createAgentHistoryRender(deps: HistoryRenderDeps) {
  function isVirtualizedHistoryContext(
    state: SessionAppServerControlViewState | undefined,
    entryCount: number,
  ): boolean {
    // The server window already pages off-kernel canonical history. Row virtualization must be
    // driven by the concrete retained rows only; using the global history count here made a small,
    // filtered kernel re-render on every wheel tick and restore its anchor back to the local edge.
    return (
      entryCount > HISTORY_VIRTUALIZE_AFTER ||
      (state?.historyLeadingPlaceholders.length ?? 0) > 0 ||
      (state?.historyTrailingPlaceholders.length ?? 0) > 0
    );
  }

  function renderActivationView(
    sessionId: string,
    panel: HTMLDivElement,
    state: SessionAppServerControlViewState,
    entries: AppServerControlHistoryEntry[],
  ): void {
    deps.syncAgentViewPresentation(panel, state.snapshot?.provider ?? null);
    panel.dataset.agentTurnId = '';
    deps.renderRuntimeStats(panel, state.runtimeStats);
    renderComposerInterruption(panel, sessionId, [], state);
    renderHistory(panel, entries, sessionId);
  }
  function prepareHistoryRows(
    panel: HTMLDivElement,
    viewport: HTMLDivElement,
    state: SessionAppServerControlViewState,
    entries: AppServerControlHistoryEntry[],
    viewportOnly: boolean,
  ): void {
    prepareHistoryReaderResize(state);
    const renderAnchor =
      !viewportOnly &&
      !state.historyAutoScrollPinned &&
      state.historyPendingJumpTargetIndex === null &&
      state.historyRenderedNodes.size > 0 &&
      typeof viewport.getBoundingClientRect === 'function' &&
      state.pendingHistoryPrependAnchor === null &&
      state.pendingHistoryLayoutAnchor === null
        ? readHistoryReaderAnchor(state, true)
        : null;
    state.historyViewport = viewport;
    if (renderAnchor) state.pendingHistoryLayoutAnchor = renderAnchor;
    if (!viewportOnly) rebindHistoryGroupAnchor(state, entries);
    state.historyEntries = entries;
    state.historyLastScrollMetrics ??= readHistoryScrollMetrics(viewport, state);
    retainHistoryMeasurementsAcrossWindowShift(state);
    if (!viewportOnly) deps.pruneHistoryMarkdownCache(state, entries);
    renderScrollToBottomControl(panel, state);
  }

  function hasStaleHistoryRows(
    state: SessionAppServerControlViewState,
    renderPlan: HistoryRenderPlan,
    viewportOnly: boolean,
    activeWidthBucket: number,
  ): boolean {
    return renderPlan.visibleEntries.some((visibleEntry) => {
      const rendered = state.historyRenderedNodes.get(visibleEntry.key);
      if (!rendered?.node.isConnected) return false;
      // During scroll (viewportOnly), let ResizeObserver measure newly scrolled-in
      // rows asynchronously. On content updates (new messages / tool calls), measure
      // newly mounted unmeasured rows synchronously before paint so the canvas does
      // not paint an estimated-height frame and jump 1-2 frames later.
      if (viewportOnly && !state.historyObservedNodes?.has(rendered.node)) return false;
      return (
        !state.historyMeasuredHeights.has(visibleEntry.key) ||
        rendered.lastMeasuredWidthBucket !== activeWidthBucket
      );
    });
  }

  function compensateSynchronousHistoryMeasurements(args: {
    viewport: HTMLDivElement;
    state: SessionAppServerControlViewState;
    renderPlan: HistoryRenderPlan;
    preMeasureLayout: ReturnType<typeof historyLayout> | null;
    browseAnchorIndex: number | null;
    beforeScrollTop: number;
    measurementChanges: readonly VirtualizerMeasuredItemChange[];
  }): void {
    const {
      viewport,
      state,
      renderPlan,
      preMeasureLayout,
      browseAnchorIndex,
      beforeScrollTop,
      measurementChanges,
    } = args;
    if (
      measurementChanges.length === 0 ||
      !preMeasureLayout ||
      state.historyAutoScrollPinned ||
      state.historyPendingJumpTargetIndex != null ||
      state.pendingHistoryPrependAnchor !== null ||
      state.pendingHistoryLayoutAnchor !== null ||
      state.historyReaderResizeMeasurementPending ||
      renderPlan.wheelAnchor !== undefined
    ) {
      return;
    }
    const effectiveAnchorIndex = resolveEffectiveMeasurementAnchorIndex({
      state,
      viewport,
      baseAnchorIndex: browseAnchorIndex,
      layout: preMeasureLayout,
      changes: measurementChanges,
    });
    const compensationDelta = resolveScrollCompensationDelta({
      changes: measurementChanges,
      anchorAbsoluteIndex: effectiveAnchorIndex ?? undefined,
    });
    if (compensationDelta === 0) return;
    suppressViewportWindowSync(state);
    syncViewportScrollPosition(viewport, beforeScrollTop + compensationDelta);
    state.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, state);
    confirmHistoryReaderAnchor(state);
  }

  function measureHistoryPlan(
    sessionId: string,
    viewport: HTMLDivElement,
    state: SessionAppServerControlViewState,
    renderPlan: HistoryRenderPlan,
    viewportOnly: boolean,
    canUseObserverBeforeReconcile: boolean,
    entryCount: number,
  ): void {
    // Reconcile may have mounted or resized the canvas; resolve layout width after mount.
    const postReconcileWidth = resolveHistoryLayoutWidth(viewport, state);
    const activeWidthBucket = resolveHistoryMeasurementWidthBucket(postReconcileWidth);
    const hasStaleObservedRows = hasStaleHistoryRows(
      state,
      renderPlan,
      viewportOnly,
      activeWidthBucket,
    );
    const observerMeasurements =
      !state.historyReaderResizeMeasurementPending &&
      !hasStaleObservedRows &&
      (viewportOnly || canUseObserverBeforeReconcile);
    const preMeasureLayout = !observerMeasurements
      ? historyLayout(state, postReconcileWidth)
      : null;
    const browseAnchorIndex = !observerMeasurements
      ? resolveMeasurementBrowseAnchorIndex(state, viewport)
      : null;
    const beforeScrollTop = viewport.scrollTop;
    const measurementChanges = !observerMeasurements
      ? measureRenderedHistoryHeights(
          sessionId,
          state,
          renderPlan.visibleEntries,
          postReconcileWidth,
          preMeasureLayout ?? undefined,
        )
      : [];
    const measurementChanged = measurementChanges.length > 0;
    if (observerMeasurements) {
      // ResizeObserver supplies post-layout sizes before paint. Scrolling must
      // not force a synchronous measure followed by a second anchor layout.
      syncHistoryMeasurementObserver({
        sessionId,
        state,
        visibleEntries: renderPlan.visibleEntries,
        getState: deps.getState,
        scheduleHistoryRender: deps.scheduleHistoryRender,
      });
    }
    if (measurementChanged || hasStaleObservedRows) syncPositionedHistoryRows(state);
    compensateSynchronousHistoryMeasurements({
      viewport,
      state,
      renderPlan,
      preMeasureLayout,
      browseAnchorIndex,
      beforeScrollTop,
      measurementChanges,
    });
    if (renderPlan.wheelAnchor !== undefined) {
      settleHistoryWheelMotion(viewport, state, renderPlan.wheelAnchor, postReconcileWidth);
    }
    if (measurementChanged && isVirtualizedHistoryContext(state, entryCount)) {
      // Heights were just read from the concrete rows. Reconcile their updated
      // spacer estimates next frame instead of writing the DOM a second time and
      // forcing another synchronous layout when the reader anchor is restored.
      deps.scheduleHistoryRender(sessionId);
    }
  }

  function needsHistoryPositionRestore(
    state: SessionAppServerControlViewState | undefined,
    viewportOnly: boolean,
  ): boolean {
    // Ordinary native scrolling already records its reader and navigator in the
    // scroll frame. Let layout/ResizeObserver settle new rows before paint rather
    // than forcing another geometry pass just to confirm that same position.
    return (
      !viewportOnly ||
      !state ||
      state.historyAutoScrollPinned ||
      state.historyReaderResizeMeasurementPending ||
      state.pendingHistoryPrependAnchor !== null ||
      state.pendingHistoryLayoutAnchor !== null ||
      state.historyPendingJumpTargetIndex != null
    );
  }

  function renderHistory(
    panel: HTMLDivElement,
    entries: AppServerControlHistoryEntry[],
    sessionId: string,
    viewportOnly = false,
  ): void {
    const container = panel.querySelector<HTMLElement>('[data-agent-field="history"]');
    if (!container) {
      return;
    }

    const state = deps.getState(sessionId);
    const viewport = container as HTMLDivElement;
    if (state) prepareHistoryRows(panel, viewport, state, entries, viewportOnly);
    const metrics = readHistoryViewportMetrics(viewport, state);
    const renderPlan = buildHistoryRenderPlan(entries, metrics, state, viewportOnly);
    const canUseObserverBeforeReconcile =
      typeof ResizeObserver === 'function' &&
      state?.historyCanvas?.isConnected === true &&
      !state.historyReaderResizeMeasurementPending;
    reconcileHistoryRenderPlan(sessionId, viewport, renderPlan);
    if (state)
      measureHistoryPlan(
        sessionId,
        viewport,
        state,
        renderPlan,
        viewportOnly,
        canUseObserverBeforeReconcile,
        entries.length,
      );
    if (state?.snapshot) {
      traceRenderedAppServerControlHistoryWindow({
        sessionId,
        entries,
        metrics,
        state,
        resolveEntryHeight: (entry) => resolveHistoryEntryHeight(entry, state, metrics.clientWidth),
      });
    }
    if (needsHistoryPositionRestore(state, viewportOnly)) {
      finalizeRenderedHistoryState(sessionId, panel, viewport, entries, state);
      syncHistoryProgressNavigatorUi(
        state,
        renderPlan.wheelAnchor !== undefined
          ? { refreshAnchorFromViewport: true, refreshVisibleRange: true }
          : {},
      );
    }
  }

  // Estimates choose which rows to mount. Only the measured positions can
  // tell how much of a wheel gesture the new page actually consumed.
  function settleHistoryWheelMotion(
    viewport: HTMLDivElement,
    state: SessionAppServerControlViewState,
    anchor: HistoryRenderPlan['wheelAnchor'],
    width: number,
  ): void {
    const layout = historyLayout(state, width);
    const deltaY = state.historyPendingWheelDeltaPx;
    const hasMore = deltaY < 0 ? state.snapshot?.hasOlderHistory : state.snapshot?.hasNewerHistory;
    const { scrollHeight, clientHeight } = viewport;
    const origin = resolveHistoryRenderScrollTop(
      layout.entries,
      deltaY < 0 ? scrollHeight - clientHeight : 0,
      anchor,
      (entry) => resolveHistoryEntryHeight(entry, state, width),
      layout.paddingTop,
      layout,
    );
    const motion = resolveHistoryWheelMotion({
      scrollTop: origin,
      scrollHeight,
      clientHeight,
      deltaY,
      hasMore: hasMore === true,
    });
    syncViewportScrollPosition(viewport, motion.scrollTop);
    state.historyPendingWheelDeltaPx = scrollHeight > clientHeight ? motion.remainingDeltaPx : 0;
    state.historyViewportSyncPending ||= state.historyPendingWheelDeltaPx !== 0;
    state.historyViewportSyncSuppressUntil = 0;
    state.historyReaderAnchor = null;
    const follow = deltaY > 0 && !hasMore && motion.scrollTop >= scrollHeight - clientHeight - 1;
    setHistoryScrollMode(state, follow ? 'follow' : 'browse');
    if (follow) state.historyNavigatorMode = 'follow-live';
  }

  function planPendingWheel(
    state: SessionAppServerControlViewState | undefined,
    metrics: HistoryViewportMetrics,
    renderScrollTop: number,
    contentHeightPx: number,
    paddingTop: number,
  ) {
    if (
      state?.historyViewportCommitPending &&
      !state.historyAutoScrollPinned &&
      state.historyPendingJumpTargetIndex === null &&
      state.historyPendingWheelDeltaPx !== 0
    ) {
      const paddingBottom =
        state.historyViewport && typeof getComputedStyle === 'function'
          ? Number.parseFloat(getComputedStyle(state.historyViewport).paddingBottom) || 0
          : 0;
      const wheelAnchor = state.pendingHistoryPrependAnchor ?? state.pendingHistoryLayoutAnchor;
      const wheelMotion = resolveHistoryWheelMotion({
        scrollTop: renderScrollTop,
        scrollHeight: contentHeightPx + paddingTop + paddingBottom,
        clientHeight: metrics.clientHeight,
        deltaY: state.historyPendingWheelDeltaPx,
        hasMore:
          state.historyPendingWheelDeltaPx < 0
            ? state.snapshot?.hasOlderHistory === true
            : state.snapshot?.hasNewerHistory === true,
      });

      // The carried gesture selects a new reader. Do not mount the entire
      // corridor back to the old anchor and then scroll away from those rows.
      state.pendingHistoryPrependAnchor = null;
      state.pendingHistoryLayoutAnchor = null;
      return { scrollTop: wheelMotion.scrollTop, wheelAnchor };
    }
    return { scrollTop: renderScrollTop, wheelAnchor: undefined };
  }

  function followsHistoryEnd(state: SessionAppServerControlViewState | undefined): boolean {
    return state?.historyAutoScrollPinned === true && state.historyPendingJumpTargetIndex === null;
  }

  function buildHistoryRenderPlan(
    entries: readonly AppServerControlHistoryEntry[],
    metrics: HistoryViewportMetrics,
    state: SessionAppServerControlViewState | undefined,
    viewportOnly: boolean,
  ): HistoryRenderPlan {
    if (entries.length === 0) {
      return {
        virtualWindowKey: null,
        contentHeightPx: 0,
        leadingPlaceholders: [],
        trailingPlaceholders: [],
        visibleEntries: [],
      };
    }

    const resolveEntryHeight = (entry: AppServerControlHistoryEntry) =>
      resolveHistoryEntryHeight(entry, state, metrics.clientWidth);
    const anchor = state?.pendingHistoryPrependAnchor ?? state?.pendingHistoryLayoutAnchor;
    const layout = state ? historyLayout(state, metrics.clientWidth, !viewportOnly) : undefined;
    const paddingTop = layout?.paddingTop ?? 0;
    let renderScrollTop = resolveHistoryRenderScrollTop(
      entries,
      metrics.scrollTop,
      anchor,
      resolveEntryHeight,
      paddingTop,
      layout,
    );
    const contentHeightPx =
      layout?.totalSize ?? sumHistoryEntryHeights(entries, 0, entries.length, resolveEntryHeight);
    if (!viewportOnly && followsHistoryEnd(state))
      // A fetched window can be shorter or taller than the one on screen. Rows picked at the old
      // position would leave one empty frame before the viewport follows to the new end.
      renderScrollTop = Math.max(0, contentHeightPx + paddingTop - metrics.clientHeight);
    const { scrollTop, wheelAnchor } = planPendingWheel(
      state,
      metrics,
      renderScrollTop,
      contentHeightPx,
      paddingTop,
    );
    const virtualWindow = computeHistoryVirtualWindow(
      entries,
      Math.max(0, scrollTop - paddingTop),
      metrics.clientHeight,
      metrics.clientWidth,
      resolveEntryHeight,
      layout,
    );
    const renderedWindow = expandHistoryVirtualWindowForPendingAnchor({
      entries,
      virtualWindow,
      state,
      resolveEntryHeight,
    });
    if (layout) layout.mounted = renderedWindow;
    const retainedWindow = resolveHistoryRetainedWindowDescriptor(entries, state);
    const retainedWindowStart = retainedWindow.windowStart;
    const leadingPlaceholders = [
      ...buildHistoryPlaceholderBlocks({
        keyPrefix: 'history-retained-earlier',
        heightPx: renderedWindow.topSpacerPx,
        itemCount: renderedWindow.start,
        direction: 'earlier',
        label: appServerControlText(
          'appServerControl.history.placeholderNearbyEarlier',
          'Buffered earlier rows',
        ),
        absoluteStart: retainedWindowStart,
      }),
    ];
    const trailingPlaceholders = [
      ...buildHistoryPlaceholderBlocks({
        keyPrefix: 'history-retained-later',
        heightPx: renderedWindow.bottomSpacerPx,
        itemCount: Math.max(0, entries.length - renderedWindow.end),
        direction: 'later',
        label: appServerControlText(
          'appServerControl.history.placeholderNearbyLater',
          'Buffered later rows',
        ),
        absoluteStart: retainedWindowStart + renderedWindow.end,
      }),
    ];

    return {
      virtualWindowKey: buildHistoryVirtualWindowKey(renderedWindow),
      contentHeightPx,
      ...(wheelAnchor !== undefined ? { wheelAnchor } : {}),
      leadingPlaceholders,
      trailingPlaceholders,
      visibleEntries: buildVisibleHistoryEntries({
        entries,
        visibleStart: renderedWindow.start,
        visibleEnd: renderedWindow.end,
        state,
        resolveCluster: resolveArtifactCluster,
        buildSignature: buildHistoryEntrySignature,
        reuseSignatures: viewportOnly,
        offsetTopPx: renderedWindow.topSpacerPx,
        resolveEntryHeight,
      }),
    };
  }

  function adjustBrowseViewportIfNeeded(
    sessionId: string,
    viewport: HTMLDivElement,
    state: SessionAppServerControlViewState | undefined,
  ): boolean {
    if (!state || state.historyAutoScrollPinned) {
      return false;
    }

    const restoredAnchor =
      restorePendingHistoryAnchor(viewport, state, 'pendingHistoryPrependAnchor') ||
      restorePendingHistoryAnchor(viewport, state, 'pendingHistoryLayoutAnchor');
    if (restoredAnchor) {
      return true;
    }

    const leadingPlaceholders = state.historyLeadingPlaceholders;
    const trailingPlaceholders = state.historyTrailingPlaceholders;
    if (leadingPlaceholders.length === 0 && trailingPlaceholders.length === 0) {
      return false;
    }

    const userScrollInProgress =
      Date.now() - state.historyLastUserScrollIntentAt <= USER_HISTORY_GAP_RECOVERY_GRACE_MS;
    if (userScrollInProgress && !hasIntersectingRenderedHistoryEntry(viewport, state)) {
      traceAppServerControlHistoryScroll({
        sessionId,
        reason: 'gap-wait',
        scrollTop: viewport.scrollTop,
        clientHeight: viewport.clientHeight,
        scrollHeight: viewport.scrollHeight,
        historyWindowStart: state.snapshot?.historyWindowStart,
        historyWindowEnd: state.snapshot?.historyWindowEnd,
        historyCount: state.snapshot?.historyCount,
      });
      return false;
    }

    if (state.historyRenderedNodes.size === 0) {
      return false;
    }

    if (hasIntersectingRenderedHistoryEntry(viewport, state)) {
      return false;
    }

    return recoverViewportFromRenderedHistoryGap(sessionId, viewport, state);
  }

  function restorePendingHistoryJumpTarget(
    viewport: HTMLDivElement,
    state: SessionAppServerControlViewState,
  ): boolean | null {
    if (state.historyPendingJumpTargetIndex == null) return null;
    suppressViewportWindowSync(state);
    const adjusted = landHistoryJump(viewport, state);
    state.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, state);
    return adjusted;
  }

  function finalizeRenderedHistoryState(
    sessionId: string,
    panel: HTMLDivElement,
    viewport: HTMLDivElement,
    entries: readonly AppServerControlHistoryEntry[],
    state: SessionAppServerControlViewState | undefined,
  ): void {
    if (!state) return;
    const jumpResult = restorePendingHistoryJumpTarget(viewport, state);
    const jumpViewportAdjusted = jumpResult === true;
    const browseViewportAdjusted =
      jumpResult !== null ? false : adjustBrowseViewportIfNeeded(sessionId, viewport, state);
    if (state.historyAutoScrollPinned) {
      state.historyLastVoidSyncScrollTop = null;
      syncPinnedHistoryViewport(sessionId, panel, viewport, entries.length);
    } else if (jumpViewportAdjusted || browseViewportAdjusted) {
      state.historyLastVoidSyncScrollTop = null;
      state.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, state);
      renderScrollToBottomControl(panel, state);
      if (isVirtualizedHistoryContext(state, entries.length)) {
        deps.scheduleHistoryRender(sessionId);
      }
    }

    finishReaderMeasurement(sessionId, viewport, state, entries.length);
  }

  function finishReaderMeasurement(
    sessionId: string,
    viewport: HTMLDivElement,
    state: SessionAppServerControlViewState,
    entryCount: number,
  ): void {
    const hasPlaceholders =
      state.historyLeadingPlaceholders.length > 0 || state.historyTrailingPlaceholders.length > 0;
    const viewportHasConcreteRows =
      !hasPlaceholders || hasIntersectingRenderedHistoryEntry(viewport, state);
    if (viewportHasConcreteRows) state.historyLastVoidSyncScrollTop = null;
    completeHistoryReaderMeasurements(state, viewportHasConcreteRows);
    if (!state.historyAutoScrollPinned && entryCount > 0 && !viewportHasConcreteRows) {
      const roundedScrollTop = Math.round(viewport.scrollTop);
      if (state.historyLastVoidSyncScrollTop !== roundedScrollTop) {
        state.historyLastVoidSyncScrollTop = roundedScrollTop;
        deps.syncViewportHistoryWindow?.(sessionId);
      }
    }
  }

  function syncPinnedHistoryViewport(
    sessionId: string,
    panel: HTMLDivElement,
    viewport: HTMLDivElement,
    entryCount: number,
  ): void {
    const didAutoScroll = syncViewportScrollPosition(
      viewport,
      viewport.scrollHeight - viewport.clientHeight,
    );
    const currentAfterScroll = deps.getState(sessionId);
    if (didAutoScroll && isVirtualizedHistoryContext(currentAfterScroll, entryCount)) {
      deps.scheduleHistoryRender(sessionId);
    }

    if (!currentAfterScroll) {
      return;
    }

    setHistoryScrollMode(currentAfterScroll, 'follow');
    currentAfterScroll.historyNavigatorMode = 'follow-live';
    currentAfterScroll.historyNavigatorDragTargetIndex = null;
    currentAfterScroll.historyLastScrollMetrics = readHistoryScrollMetrics(
      viewport,
      currentAfterScroll,
    );
    renderScrollToBottomControl(panel, currentAfterScroll);
  }

  /* eslint-disable complexity -- existing row signatures and node reconciliation. */
  function buildHistoryEntrySignature(
    entry: AppServerControlHistoryEntry,
    cluster: ArtifactClusterInfo | null,
    state: SessionAppServerControlViewState | undefined,
    showAssistantBadge: boolean,
  ): string {
    return [
      entry.kind,
      entry.tone,
      resolveHistoryBadgeLabel(entry.kind, state?.snapshot?.session.agentName),
      resolveTurnModelDisplayLabel(entry, state, state?.snapshot?.sessionId ?? ''),
      entry.title,
      entry.body,
      entry.toolActivityEntries
        ?.map((item) => buildHistoryEntrySignature(item, null, state, false))
        .join('|') ?? '',
      entry.kind === 'user' && entry.imagePreviews?.length
        ? String(showAgentTechnicalDetails())
        : '',
      entry.meta,
      entry.pending ? '1' : '0',
      entry.live ? '1' : '0',
      entry.busyIndicator ? '1' : '0',
      entry.busyElapsedText ?? '',
      entry.turnDurationNote ? '1' : '0',
      showAssistantBadge ? '1' : '0',
      entry.sourceItemType ?? '',
      entry.sourceItemType === 'proposed_plan' && state?.snapshot
        ? [
            state.snapshot.currentTurn.state,
            state.streamConnected,
            isProposedPlanActionDisabled(state.snapshot.sessionId, state),
          ].join(':')
        : '',
      entry.commandText ?? '',
      JSON.stringify(entry.toolPresentation ?? null),
      (entry.commandOutputTail ?? []).join('\n'),
      entry.kind === 'tool' ? String(resolveToolCallOutputLineLimit()) : '',
      buildHistoryAttachmentToken(entry),
      getHistoryImagePreviewToken(entry),
      buildHistoryActionToken(entry),
      buildHistoryClusterToken(cluster),
      resolveHistoryEntryBusyToken(entry, state),
      buildHistoryRequestToken(entry, state),
    ].join('||');
  }

  function resolveHistoryEntryBusyToken(
    entry: AppServerControlHistoryEntry,
    state: SessionAppServerControlViewState | undefined,
  ): string {
    return state?.activationActionBusy === true && (entry.actions?.length ?? 0) > 0
      ? 'busy'
      : 'idle';
  }

  function buildHistoryRequestToken(
    entry: AppServerControlHistoryEntry,
    state: SessionAppServerControlViewState | undefined,
  ): string {
    if (entry.kind !== 'request' || !entry.requestId) {
      return '';
    }

    const request = state?.snapshot?.requests.find(
      (candidate) => candidate.requestId === entry.requestId,
    );
    const draftAnswers = state?.requestDraftAnswersById[entry.requestId];
    const draftToken =
      request?.kind === 'interview' && request.state === 'open' && draftAnswers
        ? Object.entries(draftAnswers)
            .map(([questionId, values]) => `${questionId}=${values.join('\u001f')}`)
            .join('\u001e')
        : '';
    const interactionToken = [
      state?.requestBusyIds.has(entry.requestId) ? 'busy' : 'idle',
      state?.requestQuestionIndexById[entry.requestId] ?? 0,
      draftToken,
    ].join(':');
    if (!request) {
      return `embedded:${interactionToken}`;
    }

    return [
      request.kind,
      request.state,
      request.decision ?? '',
      request.detail ?? '',
      request.approvalPurpose ?? '',
      request.approvalTool ?? '',
      JSON.stringify(request.permissionOptions ?? null),
      request.updatedAt,
      request.answers.map((answer) => `${answer.questionId}:${answer.answers.join(',')}`).join('|'),
      interactionToken,
    ].join('::');
  }

  function reconcileHistoryRenderPlan(
    sessionId: string,
    container: HTMLDivElement,
    plan: HistoryRenderPlan,
  ): void {
    const state = deps.getState(sessionId);
    if (!state) {
      return;
    }
    const selection = captureHistorySelection(state);

    let canvas = state.historyCanvas;
    if (!canvas || canvas.parentElement !== container) {
      canvas = container.ownerDocument.createElement('div');
      canvas.className = 'agent-history-canvas';
      const handleCanvasMediaSettle = (event: Event): void => {
        const target = event.target as HTMLElement | null;
        if (!target || target.tagName !== 'IMG' || typeof target.closest !== 'function') return;
        const row = target.closest<HTMLElement>('[data-app-server-control-entry-id]');
        if (!row) return;
        reconcileMeasuredHistoryRowNode({
          sessionId,
          row,
          getState: deps.getState,
          scheduleHistoryRender: deps.scheduleHistoryRender,
        });
      };
      if (typeof (canvas as Partial<EventTarget>).addEventListener === 'function') {
        canvas.addEventListener('load', handleCanvasMediaSettle, true);
        canvas.addEventListener('error', handleCanvasMediaSettle, true);
      }
      state.historyCanvas = canvas;
      canvas.style.height = `${plan.contentHeightPx}px`;
      container.replaceChildren(canvas);
    }
    const height = `${plan.contentHeightPx}px`;
    if (canvas.style.height !== height) canvas.style.height = height;
    const nextChildren: HTMLElement[] = [];
    let placeholderTop = 0;
    const leading = resolveHistoryPlaceholderNodes(state, 'leading', plan.leadingPlaceholders);
    for (let i = 0; i < leading.length; i++) {
      const node = leading[i];
      if (!node) continue;
      const top = `${placeholderTop}px`;
      if (node.style.top !== top) node.style.top = top;
      placeholderTop += plan.leadingPlaceholders[i]?.heightPx ?? 0;
      nextChildren.push(node);
    }

    const visibleKeys = new Set<string>();
    const concreteRows: Array<{ node: HTMLElement; order: number }> = [];
    for (const visibleEntry of plan.visibleEntries) {
      visibleKeys.add(visibleEntry.key);
      const selected = selection?.rows.get(visibleEntry.key);
      const node = selected?.node ?? resolveRenderedHistoryNode(sessionId, state, visibleEntry);
      if (selected) {
        state.historyRenderedNodes.set(visibleEntry.key, selected);
        state.historyRetainedNodes?.delete(visibleEntry.key);
      }
      delete node.dataset.historySelectionRetained;
      node.style.bottom = '';
      const top = `${visibleEntry.offsetTopPx}px`;
      if (node.style.top !== top) node.style.top = top;
      concreteRows.push({ node, order: visibleEntry.entry.order });
    }
    for (const [key, row] of selection?.rows ?? []) {
      if (visibleKeys.has(key)) continue;
      // Keep selected text connected and copyable, outside the viewport and
      // without extending the canvas's positive scroll range across page shifts.
      row.node.dataset.historySelectionRetained = 'true';
      row.node.style.top = '';
      row.node.style.bottom = 'calc(100% + 100vh)';
      concreteRows.push({ node: row.node, order: row.entry.order });
    }
    concreteRows.sort((a, b) => a.order - b.order);
    nextChildren.push(...concreteRows.map((row) => row.node));

    const retained = (state.historyRetainedNodes ??= new Map());
    for (const [cacheKey, rendered] of state.historyRenderedNodes) {
      if (!visibleKeys.has(cacheKey)) {
        retained.delete(cacheKey);
        retained.set(cacheKey, rendered);
        state.historyRenderedNodes.delete(cacheKey);
      }
    }
    // Detached rows preserve parsed Markdown, interactive state and measured
    // layout for a nearby reversal without growing the live DOM or archive RAM.
    while (retained.size > 16) {
      const oldest = retained.keys().next().value;
      if (oldest === undefined) break;
      retained.delete(oldest);
    }

    placeholderTop =
      plan.contentHeightPx -
      plan.trailingPlaceholders.reduce((sum, block) => sum + block.heightPx, 0);
    const trailing = resolveHistoryPlaceholderNodes(state, 'trailing', plan.trailingPlaceholders);
    for (let i = 0; i < trailing.length; i++) {
      const node = trailing[i];
      if (!node) continue;
      const top = `${placeholderTop}px`;
      if (node.style.top !== top) node.style.top = top;
      placeholderTop += plan.trailingPlaceholders[i]?.heightPx ?? 0;
      nextChildren.push(node);
    }

    syncOrderedChildren(canvas, nextChildren);
    restoreHistorySelection(selection);
    state.historyLastVirtualWindowKey = plan.virtualWindowKey;
  }

  function ensureHistoryPlaceholderNode(
    state: SessionAppServerControlViewState,
    position: 'leading' | 'trailing',
    blockIndex: number,
    block: HistoryPlaceholderBlock,
  ): HTMLDivElement {
    const store =
      position === 'leading' ? state.historyLeadingPlaceholders : state.historyTrailingPlaceholders;
    const existing = store[blockIndex];
    const placeholderFactory =
      deps.createHistoryPlaceholderBlock ?? createFallbackHistoryPlaceholderBlock;
    const node =
      existing ??
      (placeholderFactory({
        heightPx: block.heightPx,
        itemCount: block.itemCount,
        direction: block.direction,
        label: block.label,
        rangeLabel: block.rangeLabel,
      }) as HTMLDivElement);
    if (node.className !== 'agent-history-placeholder')
      node.className = 'agent-history-placeholder';
    if (node.dataset.direction !== block.direction) node.dataset.direction = block.direction;
    if (node.dataset.placeholderKey !== block.key) node.dataset.placeholderKey = block.key;
    const height = `${Math.max(0, Math.round(block.heightPx))}px`;
    if (node.style.height !== height) node.style.height = height;
    const selectorRoot = node as unknown as Record<string, unknown>;
    if (typeof selectorRoot['querySelector'] !== 'function') {
      store[blockIndex] = node;
      return node;
    }

    // Existing placeholder nodes are reused, so refresh their visible labels.
    const title = node.querySelector<HTMLElement>('.agent-history-placeholder-title');
    if (title && title.textContent !== block.label) title.textContent = block.label;

    const meta = node.querySelector<HTMLElement>('.agent-history-placeholder-meta');
    const metaText = `${block.itemCount} items${block.rangeLabel ? ` • ${block.rangeLabel}` : ''}`;
    if (meta && meta.textContent !== metaText) meta.textContent = metaText;
    setHistoryAttribute(
      node,
      'aria-label',
      `${block.label}: ${block.itemCount} items represented by an estimated placeholder block`,
    );
    store[blockIndex] = node;
    return node;
  }

  function resolveHistoryPlaceholderNodes(
    state: SessionAppServerControlViewState,
    position: 'leading' | 'trailing',
    blocks: readonly HistoryPlaceholderBlock[],
  ): HTMLDivElement[] {
    const store =
      position === 'leading' ? state.historyLeadingPlaceholders : state.historyTrailingPlaceholders;
    const nodes = blocks.map((block, index) =>
      ensureHistoryPlaceholderNode(state, position, index, block),
    );
    store.length = blocks.length;
    return nodes;
  }

  function resolveRenderedHistoryNode(
    sessionId: string,
    state: SessionAppServerControlViewState,
    visibleEntry: HistoryVisibleEntry,
  ): HTMLElement {
    const existing =
      state.historyRenderedNodes.get(visibleEntry.key) ??
      state.historyRetainedNodes?.get(visibleEntry.key);
    if (existing) {
      state.historyRetainedNodes?.delete(visibleEntry.key);
      state.historyRenderedNodes.set(visibleEntry.key, existing);
    }
    if (existing && existing.entry.busyIndicator && visibleEntry.entry.busyIndicator) {
      deps.syncBusyIndicatorEntry?.(existing.node, visibleEntry.entry);
      if (existing.node.dataset.appServerControlEntryId !== visibleEntry.key)
        existing.node.dataset.appServerControlEntryId = visibleEntry.key;
      existing.signature = visibleEntry.signature;
      existing.entry = visibleEntry.entry;
      existing.cluster = visibleEntry.cluster;
      existing.lastMeasuredWidthBucket = null;
      invalidateObservedHistoryNode(state, existing.node);
      return existing.node;
    }

    if (existing && existing.signature === visibleEntry.signature) {
      existing.entry = visibleEntry.entry;
      if (existing.node.dataset.appServerControlEntryId !== visibleEntry.key)
        existing.node.dataset.appServerControlEntryId = visibleEntry.key;
      return existing.node;
    }

    if (existing && deps.syncHistoryEntry) {
      deps.syncHistoryEntry(existing.node, visibleEntry.entry, sessionId, {
        artifactCluster: visibleEntry.cluster,
        showAssistantBadge: visibleEntry.showAssistantBadge,
      });
      if (existing.node.dataset.appServerControlEntryId !== visibleEntry.key)
        existing.node.dataset.appServerControlEntryId = visibleEntry.key;
      existing.signature = visibleEntry.signature;
      existing.entry = visibleEntry.entry;
      existing.cluster = visibleEntry.cluster;
      existing.lastMeasuredWidthBucket = null;
      invalidateObservedHistoryNode(state, existing.node);
      return existing.node;
    }

    const node = deps.createHistoryEntry(visibleEntry.entry, sessionId, {
      artifactCluster: visibleEntry.cluster,
      showAssistantBadge: visibleEntry.showAssistantBadge,
    });
    node.dataset.appServerControlEntryId = visibleEntry.key;
    state.historyRenderedNodes.set(visibleEntry.key, {
      node,
      signature: visibleEntry.signature,
      entry: visibleEntry.entry,
      cluster: visibleEntry.cluster,
      lastMeasuredWidthBucket: null,
    });
    return node;
  }

  function measureRenderedHistoryHeights(
    sessionId: string,
    state: SessionAppServerControlViewState,
    visibleEntries: readonly HistoryVisibleEntry[],
    clientWidth: number,
    preMeasureLayout?: ReturnType<typeof historyLayout>,
  ): VirtualizerMeasuredItemChange[] {
    const changes: VirtualizerMeasuredItemChange[] = [];
    const widthBucket = resolveHistoryMeasurementWidthBucket(clientWidth);
    const positions = (preMeasureLayout ?? historyLayout(state, clientWidth)).orders;
    for (const visibleEntry of visibleEntries) {
      const rendered = state.historyRenderedNodes.get(visibleEntry.key);
      if (!rendered?.node || typeof rendered.node.getBoundingClientRect !== 'function') {
        continue;
      }

      if (
        rendered.lastMeasuredWidthBucket === widthBucket &&
        state.historyMeasuredHeights.has(visibleEntry.key)
      ) {
        continue;
      }

      const wasUnmeasured = !hasMeasuredHeightAtWidth(state, visibleEntry.key, clientWidth);
      const previousSize = resolveHistoryViewportEntryHeight(rendered.entry, state, clientWidth);
      const sizeChanged = recordHistoryMeasuredHeight(
        state,
        visibleEntry.key,
        rendered.node.getBoundingClientRect().height,
        clientWidth,
      );
      rendered.lastMeasuredWidthBucket = state.historyMeasuredWidthBucket;
      if (!sizeChanged) {
        continue;
      }

      const nextSize = resolveHistoryViewportEntryHeight(rendered.entry, state, clientWidth);
      changes.push({
        absoluteIndex: Math.max(
          0,
          (positions.get(visibleEntry.key) ?? Math.round(rendered.entry.order)) - 1,
        ),
        previousSize,
        nextSize,
        wasUnmeasured,
      });
    }

    syncHistoryMeasurementObserver({
      sessionId,
      state,
      visibleEntries,
      getState: deps.getState,
      scheduleHistoryRender: deps.scheduleHistoryRender,
    });
    return changes;
  }

  function captureHistoryViewportAnchor(
    state: SessionAppServerControlViewState,
    key:
      'pendingHistoryPrependAnchor' | 'pendingHistoryLayoutAnchor' = 'pendingHistoryPrependAnchor',
  ): boolean {
    const viewport = state.historyViewport;
    if (!viewport) {
      state[key] = null;
      return false;
    }

    prepareHistoryReaderResize(state);
    if (state.pendingHistoryLayoutAnchor) {
      if (key === 'pendingHistoryPrependAnchor') {
        state.pendingHistoryPrependAnchor = { ...state.pendingHistoryLayoutAnchor };
        state.pendingHistoryLayoutAnchor = null;
      }
      return true;
    }
    const anchor = readHistoryReaderAnchor(state, true);
    state[key] = anchor;
    return anchor !== null;
  }

  function syncOrderedChildren(container: HTMLElement, nodes: readonly HTMLElement[]): void {
    // Remove expired rows first. Moving every surviving row ahead of a
    // stale first child interrupts selection and re-lays out rich content.
    const retained = new Set<Node>(nodes);
    for (const child of Array.from(container.childNodes)) {
      if (!retained.has(child)) container.removeChild(child);
    }
    let anchor = container.firstChild;
    for (const node of nodes) {
      if (node === anchor) anchor = anchor.nextSibling;
      else container.insertBefore(node, anchor);
    }
  }

  function renderScrollToBottomControl(
    panel: HTMLDivElement,
    state: SessionAppServerControlViewState,
  ): void {
    const button = panel.querySelector<HTMLButtonElement>('[data-agent-field="scroll-to-bottom"]');
    if (!button) {
      return;
    }

    const label = appServerControlText('appServerControl.scrollToBottom', 'Back to bottom');
    if (button.title !== label) button.title = label;
    if (button.getAttribute('aria-label') !== label) button.setAttribute('aria-label', label);
    const hidden =
      state.historyAutoScrollPinned ||
      state.historyEntries.length === 0 ||
      state.activationState === 'failed';
    if (button.hidden !== hidden) button.hidden = hidden;
  }

  function renderComposerInterruption(
    panel: HTMLDivElement,
    sessionId: string,
    requests: readonly AppServerControlHistoryRequestSummary[],
    state: SessionAppServerControlViewState,
  ): void {
    const shell = panel.querySelector<HTMLElement>('[data-agent-field="composer-shell"]');
    const host = panel.querySelector<HTMLElement>('[data-agent-field="composer-interruption"]');
    if (!shell || !host) {
      return;
    }

    syncQuestionAnswer(sessionId);
    const activeRequest = findActiveComposerRequest(requests);
    if (!activeRequest) {
      shell.hidden = true;
      host.hidden = true;
      host.replaceChildren();
      return;
    }

    shell.hidden = false;
    host.hidden = false;
    host.replaceChildren(
      deps.createRequestActionBlock(
        sessionId,
        activeRequest,
        state.requestBusyIds.has(activeRequest.requestId),
        state,
        'composer',
      ),
    );
  }

  function scrollHistoryToBottom(sessionId: string, behavior: ScrollBehavior = 'auto'): void {
    const state = deps.getState(sessionId);
    const viewport = state?.historyViewport;
    if (!state || !viewport) {
      return;
    }

    clearHistoryJumpTarget(state);
    state.historyNavigatorDragMapping = null;

    setHistoryScrollMode(state, 'follow');
    state.historyNavigatorMode = 'follow-live';
    state.historyNavigatorDragTargetIndex = null;
    state.historyLastUserScrollIntentAt = 0;
    state.historyViewportSyncPending = false;
    state.historyViewportSyncForcePending = false;
    state.historyViewportSyncQueuedDuringRefresh = false;
    state.historyViewportSyncSuppressUntil = 0;
    state.pendingHistoryPrependAnchor = null;
    state.pendingHistoryLayoutAnchor = null;
    state.historyLastVoidSyncScrollTop = null;
    viewport.scrollTo({
      top: viewport.scrollHeight,
      behavior,
    });
    state.historyLastScrollMetrics = readHistoryScrollMetrics(viewport, state);
    renderScrollToBottomControl(state.panel, state);
  }

  function shouldRenderForViewportScroll(state: SessionAppServerControlViewState): boolean {
    const viewport = state.historyViewport;
    if (!viewport || !isVirtualizedHistoryContext(state, state.historyEntries.length)) {
      return false;
    }

    const metrics = readHistoryViewportMetrics(viewport, state);
    const layout = historyLayout(state, metrics.clientWidth);
    const top = metrics.scrollTop - layout.paddingTop;
    const range = layout.mounted;
    // Keep the overscan until the reader approaches its edge, leaving multiple
    // wheel clicks of runway so rows are measured offscreen before entering view.
    if (range && state.historyLastVirtualWindowKey !== null) {
      const margin = Math.min(320, Math.round(metrics.clientHeight * 0.5));
      if (
        (range.start === 0 || top >= range.topSpacerPx + margin) &&
        (range.end === layout.entries.length ||
          top + metrics.clientHeight <= layout.totalSize - range.bottomSpacerPx - margin)
      )
        return false;
    }
    const virtualWindow = computeHistoryVirtualWindow(
      state.historyEntries,
      Math.max(0, top),
      metrics.clientHeight,
      metrics.clientWidth,
      (entry) => resolveHistoryEntryHeight(entry, state, metrics.clientWidth),
      layout,
    );
    return buildHistoryVirtualWindowKey(virtualWindow) !== state.historyLastVirtualWindowKey;
  }

  function getViewportCenteredHistoryWindowRequest(
    state: SessionAppServerControlViewState,
    options: {
      anchorAbsoluteIndex?: number | null;
      navigationDirection?: 'earlier' | 'later' | null | undefined;
    },
  ): { startIndex: number; count: number } | null {
    const viewport = state.historyViewport;
    const snapshot = state.snapshot;
    if (
      !viewport ||
      !snapshot ||
      (state.historyEntries.length === 0 && !state.historyPendingWheelDeltaPx)
    ) {
      return null;
    }

    return resolveKernelWindowRequest({
      viewport,
      retainedWindow: resolveHistoryRetainedWindowDescriptor(state.historyEntries, state),
      maxCount: MAX_HISTORY_FILL_ITEMS,
      reserveScreens: HISTORY_FETCH_AHEAD_SCREENS,
      navigationDirection: options.navigationDirection,
      anchorAbsoluteIndex: options.anchorAbsoluteIndex,
    });
  }

  function syncViewportOffset(
    sessionId: string,
    options: { refreshAnchorFromViewport?: boolean; refreshVisibleRange?: boolean } = {},
  ): void {
    const state = deps.getState(sessionId);
    if (!state) {
      return;
    }

    syncHistoryProgressNavigatorUi(state, options);
  }

  function getUnderfilledHistoryWindowRequest(state: SessionAppServerControlViewState) {
    const viewport = state.historyViewport;
    const snapshot = state.snapshot;
    if (!viewport || !snapshot || isHistoryNavigationActive(state)) return null;
    // Mounted rows are only the visible subset. Measure the retained
    // canvas, otherwise virtualization itself keeps requesting larger pages.
    if (
      state.historyAutoScrollPinned &&
      snapshot.hasOlderHistory &&
      !snapshot.hasNewerHistory &&
      state.historyCanvas &&
      state.historyWindowCount < MAX_HISTORY_FILL_ITEMS
    ) {
      const earlier = getViewportCenteredHistoryWindowRequest(state, {
        navigationDirection: 'earlier',
        anchorAbsoluteIndex: snapshot.historyWindowEnd - 1,
      });
      if (earlier) return earlier;
    }
    const rows = state.historyCanvas ? [] : readHistoryNavigatorRows(state);
    const top = Math.min(...rows.map((row) => row.top));
    const bottom = Math.max(...rows.map((row) => row.bottom));
    return resolveUnderfilledHistoryWindowRequest({
      viewportHeight: viewport.clientHeight,
      renderedHeight: state.historyCanvas
        ? state.historyCanvas.offsetHeight
        : rows.length > 0
          ? bottom - top
          : 0,
      windowStart: snapshot.historyWindowStart,
      windowEnd: snapshot.historyWindowEnd,
      historyCount: snapshot.historyCount,
    });
  }

  return {
    readHistoryReaderAnchor,
    captureHistoryViewportAnchor,
    getViewportCenteredHistoryWindowRequest,
    getUnderfilledHistoryWindowRequest,
    renderActivationView,
    renderComposerInterruption,
    renderHistory,
    renderScrollToBottomControl,
    readHistoryScrollMetrics: (
      container: HTMLDivElement,
      stateArg?: SessionAppServerControlViewState,
    ) => readHistoryScrollMetrics(container, stateArg),
    scrollHistoryToBottom,
    shouldRenderForViewportScroll,
    suppressActiveComposerRequestEntries,
    syncViewportOffset,
    updateBusyIndicatorElapsed: (sessionId: string, elapsedText: string) =>
      updateBusyIndicatorElapsedInState(deps.getState(sessionId), elapsedText),
  };
}

export function suppressActiveComposerRequestEntries(
  entries: readonly AppServerControlHistoryEntry[],
  requests: readonly AppServerControlHistoryRequestSummary[],
): AppServerControlHistoryEntry[] {
  const activeRequest = findActiveComposerRequest(requests);
  if (!activeRequest || activeRequest.state !== 'open') {
    return [...entries];
  }

  return entries.filter(
    (entry) => entry.kind !== 'request' || entry.requestId !== activeRequest.requestId,
  );
}

function findActiveComposerRequest(
  requests: readonly AppServerControlHistoryRequestSummary[],
): AppServerControlHistoryRequestSummary | null {
  const openRequests = requests.filter(
    (request) => request.state === 'open' && request.kind !== 'interview',
  );
  if (openRequests.length === 0) {
    return null;
  }

  return (
    openRequests
      .slice()
      .sort(
        (left, right) => new Date(right.updatedAt).getTime() - new Date(left.updatedAt).getTime(),
      )[0] ?? null
  );
}

function resolveArtifactCluster(
  entries: readonly AppServerControlHistoryEntry[],
  index: number,
): ArtifactClusterInfo | null {
  const entry = entries[index];
  if (!entry || !isArtifactClusterEntry(entry)) {
    return null;
  }

  const start = findArtifactClusterBoundary(entries, index, -1);
  const end = findArtifactClusterBoundary(entries, index, 1);

  const count = end - start + 1;
  const position =
    count === 1 ? 'single' : index === start ? 'start' : index === end ? 'end' : 'middle';
  const clusterEntries = entries.slice(start, end + 1);
  const onlyTools = clusterEntries.every((candidate) => candidate.kind === 'tool');
  return {
    position,
    label:
      position === 'start' && !onlyTools
        ? appServerControlText('appServerControl.cluster.workLog', 'Work log')
        : null,
    count,
    onlyTools,
  };
}

function isArtifactClusterEntry(entry: AppServerControlHistoryEntry): boolean {
  return (
    entry.sourceItemType !== 'proposed_plan' &&
    ['tool', 'reasoning', 'plan', 'diff'].includes(entry.kind)
  );
}

function findArtifactClusterBoundary(
  entries: readonly AppServerControlHistoryEntry[],
  index: number,
  direction: -1 | 1,
): number {
  let boundary = index;
  for (;;) {
    const nextIndex = boundary + direction;
    if (nextIndex < 0 || nextIndex >= entries.length) {
      return boundary;
    }
    const nextEntry = entries[nextIndex];
    if (!nextEntry || !isArtifactClusterEntry(nextEntry)) {
      return boundary;
    }
    boundary = nextIndex;
  }
}
/* eslint-enable max-lines-per-function, complexity */
/* eslint-enable max-lines */
