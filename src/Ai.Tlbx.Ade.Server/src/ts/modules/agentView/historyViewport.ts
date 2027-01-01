import { estimateHistoryEntryHeight } from './historyContent';
import type {
  HistoryScrollMetrics,
  HistoryScrollMode,
  HistoryVirtualWindow,
  AppServerControlHistoryEntry,
  SessionAppServerControlViewState,
} from './types';
import { DEFAULT_APP_SERVER_CONTROL_HISTORY_VIRTUALIZER_CONFIG } from './historyVirtualizer';
import {
  buildVirtualizerWindowKey,
  type LayoutModel,
  computeVirtualWindow as computeVirtualizerWindow,
} from '../../utils/virtualizer';

// Only browser rounding counts as the end. A wide "near bottom" zone pulls
// readers back down when wheel momentum briefly reverses after scrolling up.
const AUTO_SCROLL_BOTTOM_THRESHOLD_PX = 1;
export const HISTORY_VIRTUALIZE_AFTER = 50;
export const APP_SERVER_CONTROL_HISTORY_OVERSCAN_ITEMS =
  DEFAULT_APP_SERVER_CONTROL_HISTORY_VIRTUALIZER_CONFIG.overscanItems;
// Pixel-bounded overscan needs enough item slots so short rows (~35px) still get
// a full viewport of pre-measured runway instead of re-reconciling every scroll frame.
const APP_SERVER_CONTROL_HISTORY_MAX_OVERSCAN_ITEMS = 24;
export const APP_SERVER_CONTROL_HISTORY_INDEX_SCROLL_STEP_PX = 4;

type HistoryHeightResolver = (entry: AppServerControlHistoryEntry, index: number) => number;

export function stabilizeHistoryEntryOrder(
  entries: readonly AppServerControlHistoryEntry[],
): AppServerControlHistoryEntry[] {
  return [...entries].sort(
    (left, right) => left.order - right.order || left.id.localeCompare(right.id),
  );
}

/**
 * Protects the user's reading position during streaming turns so AppServerControl only
 * auto-pins when they are effectively already following the live edge.
 */
export function isScrollContainerNearBottom(position: {
  scrollTop: number;
  clientHeight: number;
  scrollHeight: number;
}): boolean {
  const { scrollTop, clientHeight, scrollHeight } = position;
  if (![scrollTop, clientHeight, scrollHeight].every(Number.isFinite)) {
    return true;
  }

  return scrollHeight - clientHeight - scrollTop <= AUTO_SCROLL_BOTTOM_THRESHOLD_PX;
}

export function resolveHistoryScrollMode(args: {
  previousMode: HistoryScrollMode;
  previous: HistoryScrollMetrics | null;
  current: HistoryScrollMetrics;
  userInitiated: boolean;
  pendingAnchorRestore: boolean;
  hasNewerHistory?: boolean;
}): HistoryScrollMode {
  if (args.pendingAnchorRestore) {
    return 'restore-anchor';
  }

  const nearBottom = !args.hasNewerHistory && isScrollContainerNearBottom(args.current);
  const userScrolledUp =
    args.previous !== null &&
    Number.isFinite(args.previous.scrollTop) &&
    Number.isFinite(args.current.scrollTop) &&
    args.current.scrollTop < args.previous.scrollTop;

  if (args.userInitiated) {
    if (userScrolledUp) {
      return 'browse';
    }

    return nearBottom ? 'follow' : 'browse';
  }

  // Reflow/clamping is not a request to leave follow mode. Native browsing
  // without a wheel event (for example focus navigation) can still detach it.
  if (
    args.previousMode === 'follow' &&
    userScrolledUp &&
    args.previous?.scrollHeight === args.current.scrollHeight &&
    args.previous.clientHeight === args.current.clientHeight
  ) {
    return 'browse';
  }

  if (args.previousMode === 'follow') {
    return 'follow';
  }

  return 'browse';
}

export function isHistoryScrollModePinned(mode: HistoryScrollMode): boolean {
  return mode === 'follow';
}

export function setHistoryScrollMode(
  state: SessionAppServerControlViewState,
  mode: HistoryScrollMode,
): HistoryScrollMode {
  if (state.historyNavigatorMode === 'follow-live' && mode !== 'follow')
    state.historyNavigatorMode = 'browse';
  state.historyScrollMode = mode;
  state.historyAutoScrollPinned = isHistoryScrollModePinned(mode);
  if (state.historyAutoScrollPinned) {
    state.historyNavigatorMode = 'follow-live';
    state.historyReaderAnchor = null;
    state.historyReaderResizeMeasurementPending = false;
  }
  return mode;
}

/**
 * Virtualizes long histories across viewport sizes so AppServerControl keeps a bounded
 * DOM even during extended agent runs.
 */
export function computeHistoryVirtualWindow(
  entries: ReadonlyArray<AppServerControlHistoryEntry>,
  scrollTop: number,
  clientHeight: number,
  clientWidth = typeof window === 'undefined' ? 960 : window.innerWidth,
  resolveEntryHeight?: HistoryHeightResolver,
  layout?: LayoutModel,
): HistoryVirtualWindow {
  const resolveHeight =
    resolveEntryHeight ??
    ((entry: AppServerControlHistoryEntry) => estimateHistoryEntryHeight(entry, clientWidth));
  const smallWindowFits =
    entries.length <= HISTORY_VIRTUALIZE_AFTER &&
    (layout?.totalSize ??
      entries.reduce((height, entry, index) => height + resolveHeight(entry, index), 0)) <=
      clientHeight * 4;
  if (smallWindowFits) {
    return {
      start: 0,
      end: entries.length,
      topSpacerPx: 0,
      bottomSpacerPx: 0,
    };
  }

  return computeVirtualizerWindow({
    items: entries,
    layout,
    scrollTop,
    clientHeight,
    overscanItems: APP_SERVER_CONTROL_HISTORY_MAX_OVERSCAN_ITEMS,
    overscanPx: Math.max(0, clientHeight),
    resolveItemSize: (entry, index) => resolveHeight(entry, index),
  });
}

export function computeHistoryVisibleRange(
  entries: ReadonlyArray<AppServerControlHistoryEntry>,
  scrollTop: number,
  clientHeight: number,
  clientWidth = typeof window === 'undefined' ? 960 : window.innerWidth,
  resolveEntryHeight?: HistoryHeightResolver,
): HistoryVirtualWindow {
  const resolveHeight =
    resolveEntryHeight ??
    ((entry: AppServerControlHistoryEntry) => estimateHistoryEntryHeight(entry, clientWidth));
  return computeVirtualizerWindow({
    items: entries,
    scrollTop,
    clientHeight,
    overscanItems: 0,
    resolveItemSize: (entry, index) => resolveHeight(entry, index),
  });
}

// A tool group takes the ID of its first call. Prepending older calls
// changes that ID even when the same group is still under the reader.
export function rebindHistoryGroupAnchor(
  state: SessionAppServerControlViewState,
  next: readonly AppServerControlHistoryEntry[],
): void {
  const anchor = state.pendingHistoryPrependAnchor ?? state.pendingHistoryLayoutAnchor;
  if (!anchor || next.some((entry) => entry.id === anchor.entryId)) return;
  const previous = state.historyEntries.find((entry) => entry.id === anchor.entryId);
  const calls = previous?.toolActivityEntries;
  if (!calls?.length) return;
  const ids = new Set(calls.map((call) => call.id));
  const replacement = next.find((entry) =>
    entry.toolActivityEntries?.some((call) => ids.has(call.id)),
  );
  if (replacement) anchor.entryId = replacement.id;
}

/** A replaced kernel has a new pixel origin; its old scrollTop is not a row address. */
export function resolveHistoryRenderScrollTop(
  entries: readonly AppServerControlHistoryEntry[],
  scrollTop: number,
  anchor: { entryId: string; topOffsetPx: number } | null | undefined,
  resolveHeight: HistoryHeightResolver,
  paddingTop = 0,
  layout?: LayoutModel,
): number {
  if (!anchor) return scrollTop;
  const index = entries.findIndex((entry) => entry.id === anchor.entryId);
  if (index < 0) return scrollTop;
  const offset = layout?.prefixSizes[index];
  if (offset !== undefined) return Math.max(0, paddingTop + offset - anchor.topOffsetPx);
  let prefix = paddingTop;
  for (let i = 0; i < index; i++) {
    const entry = entries[i];
    if (entry) prefix += resolveHeight(entry, i);
  }
  return Math.max(0, prefix - anchor.topOffsetPx);
}

export function buildHistoryVirtualWindowKey(window: HistoryVirtualWindow): string {
  return buildVirtualizerWindowKey(window);
}

export function hasActiveAppServerControlSelectionInPanel(
  panel: ParentNode | null | undefined,
  selection:
    | Pick<Selection, 'rangeCount' | 'isCollapsed' | 'getRangeAt'>
    | null
    | undefined = resolveCurrentSelection(),
): boolean {
  if (!panel || !selection || selection.isCollapsed || selection.rangeCount <= 0) {
    return false;
  }

  const range = selection.getRangeAt(0);
  const startNode = range.startContainer;
  const endNode = range.endContainer;
  return panel.contains(startNode) || panel.contains(endNode);
}

function resolveCurrentSelection(): Pick<
  Selection,
  'rangeCount' | 'isCollapsed' | 'getRangeAt'
> | null {
  if (typeof window === 'undefined' || typeof window.getSelection !== 'function') {
    return null;
  }

  return window.getSelection();
}

export function anchorDisclosureToggleInViewport(
  details: HTMLDetailsElement,
  summary: HTMLElement,
  state: SessionAppServerControlViewState | undefined,
  performMutation: () => void,
): void {
  if (state) setHistoryScrollMode(state, 'browse');
  const viewport = details.closest<HTMLElement>('.agent-history-viewport');
  const summaryTopBefore = viewport ? summary.getBoundingClientRect().top : null;
  performMutation();
  if (!viewport || summaryTopBefore == null) {
    return;
  }
  const restoreAnchor = () => {
    if (!details.isConnected || !viewport.isConnected) return;
    const drift = summary.getBoundingClientRect().top - summaryTopBefore;
    if (Math.abs(drift) > 1) {
      const maxScrollTop = Math.max(0, viewport.scrollHeight - viewport.clientHeight);
      viewport.scrollTop = Math.max(0, Math.min(maxScrollTop, viewport.scrollTop + drift));
    }
  };
  restoreAnchor();
  if (typeof requestAnimationFrame === 'function') {
    requestAnimationFrame(restoreAnchor);
  }
}
