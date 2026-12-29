import { estimateHistoryEntryHeight, resolveHistoryBodyPresentation } from './historyContent';
import { isFileChangeHistoryEntry } from './historyVisibility';
import type {
  HistoryVirtualWindow,
  AppServerControlHistoryEntry,
  SessionAppServerControlViewState,
} from './types';
import {
  buildLayoutModel,
  type LayoutModel,
  activateVirtualizerMeasurementBucket,
  recordMeasuredItemSize,
  resolveVirtualizerMeasurementWidthBucket,
  resolveVirtualizerViewportWidth,
  type VirtualizerMeasurementState,
} from '../../utils/virtualizer';

interface HistoryLayout extends LayoutModel {
  mounted?: HistoryVirtualWindow;
  entries: readonly AppServerControlHistoryEntry[];
  width: number;
  paddingTop: number;
  orders: Map<string, number>;
}

// Only the current retained page is indexed. A new projection or measurement
// replaces it; ordinary scroll frames and page requests share its prefix sums.
const historyLayouts = new WeakMap<SessionAppServerControlViewState, HistoryLayout>();

export function clearHistoryLayout(state: SessionAppServerControlViewState): void {
  historyLayouts.delete(state);
}

// The host slices the sorted collection by position. Its Order keys can
// contain gaps after removals and replay. Only a partial snapshot needs
// the supplied order to locate entries omitted from the response.
export function historyPositions(
  snapshot: {
    historyWindowStart: number;
    historyWindowEnd: number;
    history?: readonly { entryId: string; order?: number }[];
  } | null,
  projected: readonly AppServerControlHistoryEntry[] = [],
) {
  const rows = snapshot?.history ?? [];
  const start = snapshot?.historyWindowStart ?? 0;
  const complete = rows.length === (snapshot?.historyWindowEnd ?? 0) - start;
  const positions = new Map<string, number>();
  rows.forEach((row, i) => {
    const position = start + i + 1;
    positions.set(row.entryId, complete ? position : (row.order ?? position));
  });
  // A collapsed group has no row of its own in the server's ordered list.
  // Its first call is the position used for paging and height compensation.
  for (const entry of projected) {
    const call = entry.toolActivityEntries?.[0];
    const position = call && positions.get(call.id);
    if (position !== undefined) positions.set(entry.id, position);
  }
  return positions;
}

export function historyLayout(
  state: SessionAppServerControlViewState,
  width: number,
  refresh = false,
): HistoryLayout {
  const entries = state.historyEntries;
  const cached = historyLayouts.get(state);
  if (!refresh && cached?.entries === entries && cached.width === width) return cached;
  const viewport = state.historyViewport;
  const layout = {
    ...buildLayoutModel(entries, (entry) => resolveHistoryViewportEntryHeight(entry, state, width)),
    entries,
    width,
    paddingTop:
      viewport && typeof getComputedStyle === 'function'
        ? parseFloat(getComputedStyle(viewport).paddingTop) || 0
        : 0,
    orders: historyPositions(state.snapshot, entries),
  };
  historyLayouts.set(state, layout);
  return layout;
}

function ensureMeasurementBucketState(state: SessionAppServerControlViewState): void {
  const mutableState = state as {
    historyMeasuredHeightsByBucket?: Map<number, Map<string, number>>;
    historyObservedHeightsByBucket?: Map<number, Map<string, number>>;
    historyObservedHeightSamplesByBucket?: Map<number, Map<string, number[]>>;
    historyMeasuredHeights?: Map<string, number>;
    historyObservedHeights?: Map<string, number>;
  };
  mutableState.historyMeasuredHeightsByBucket ??= new Map<number, Map<string, number>>();
  mutableState.historyObservedHeightsByBucket ??= new Map<number, Map<string, number>>();
  mutableState.historyObservedHeightSamplesByBucket ??= new Map<number, Map<string, number[]>>();
  mutableState.historyMeasuredHeights ??= new Map<string, number>();
  mutableState.historyObservedHeights ??= new Map<string, number>();
  state.historyMeasuredHeightsByBucket = mutableState.historyMeasuredHeightsByBucket;
  state.historyObservedHeightsByBucket = mutableState.historyObservedHeightsByBucket;
  state.historyObservedHeightSamplesByBucket = mutableState.historyObservedHeightSamplesByBucket;
  state.historyMeasuredHeights = mutableState.historyMeasuredHeights;
  state.historyObservedHeights = mutableState.historyObservedHeights;
}

function createMeasurementStateAdapter(
  state: SessionAppServerControlViewState,
): VirtualizerMeasurementState {
  return {
    measuredSizes: state.historyMeasuredHeights,
    observedSizes: state.historyObservedHeights,
    measuredSizesByBucket: state.historyMeasuredHeightsByBucket,
    observedSizesByBucket: state.historyObservedHeightsByBucket,
    observedSizeSamplesByBucket: state.historyObservedHeightSamplesByBucket,
    measuredWidthBucket: state.historyMeasuredWidthBucket,
    lastWindowKey: state.historyLastVirtualWindowKey,
  };
}

function syncMeasurementStateAdapter(
  state: SessionAppServerControlViewState,
  adapter: VirtualizerMeasurementState,
): void {
  state.historyMeasuredHeights = adapter.measuredSizes;
  state.historyObservedHeights = adapter.observedSizes;
  state.historyMeasuredHeightsByBucket = adapter.measuredSizesByBucket;
  state.historyObservedHeightsByBucket = adapter.observedSizesByBucket;
  state.historyObservedHeightSamplesByBucket = adapter.observedSizeSamplesByBucket;
  state.historyMeasuredWidthBucket = adapter.measuredWidthBucket;
  state.historyLastVirtualWindowKey = adapter.lastWindowKey;
}

function normalizeEstimatedHeight(height: number | null | undefined): number | null {
  if (!Number.isFinite(height) || (height ?? 0) <= 0) {
    return null;
  }

  const normalizedHeight = height ?? 0;
  return Math.max(1, Math.round(normalizedHeight));
}

export function resolveHistoryMeasurementWidthBucket(clientWidth: number): number {
  return resolveVirtualizerMeasurementWidthBucket(clientWidth);
}

export function resolveHistoryWindowViewportWidth(
  viewport: Pick<HTMLDivElement, 'clientWidth'> | null | undefined,
): number | undefined {
  return resolveVirtualizerViewportWidth(viewport);
}

export function activateHistoryMeasurementBucket(
  state: SessionAppServerControlViewState,
  clientWidth: number,
): number {
  ensureMeasurementBucketState(state);
  const adapter = createMeasurementStateAdapter(state);
  const widthBucket = activateVirtualizerMeasurementBucket(adapter, clientWidth);
  syncMeasurementStateAdapter(state, adapter);
  return widthBucket;
}

export function recordHistoryMeasuredHeight(
  state: SessionAppServerControlViewState,
  entryId: string,
  measuredHeight: number,
  clientWidth: number,
): boolean {
  ensureMeasurementBucketState(state);
  const adapter = createMeasurementStateAdapter(state);
  const changed = recordMeasuredItemSize(adapter, entryId, measuredHeight, clientWidth);
  syncMeasurementStateAdapter(state, adapter);
  if (changed) historyLayouts.delete(state);
  return changed;
}

export function retainHistoryMeasurementsAcrossWindowShift(
  state: SessionAppServerControlViewState,
): void {
  ensureMeasurementBucketState(state);
  // A server history window is only the current materialized kernel, not the lifetime of a
  // canonical row. Keep exact measurements across overlapping window shifts so revisiting a
  // variable-height row does not fall back to its estimate and move the reader again. The whole
  // measurement state is released when the Agent surface becomes inactive.
}

function usesCompactLocalHistoryEstimate(entry: AppServerControlHistoryEntry): boolean {
  return Boolean(
    entry.toolPresentation?.mcp ||
    entry.toolActivityCount != null ||
    isFileChangeHistoryEntry(entry) ||
    (entry.kind === 'tool' && resolveHistoryBodyPresentation(entry).collapsedByDefault),
  );
}

function hasLocalProseContent(entry: AppServerControlHistoryEntry): boolean {
  if (entry.kind !== 'user' && entry.kind !== 'assistant') {
    return false;
  }
  return (
    entry.body.length > 0 ||
    (entry.imagePreviews?.length ?? 0) > 0 ||
    (entry.attachments?.length ?? 0) > 0
  );
}

export function resolveHistoryEstimatedEntryHeight(
  entry: AppServerControlHistoryEntry,
  clientWidth: number,
): number {
  if (usesCompactLocalHistoryEstimate(entry)) {
    return estimateHistoryEntryHeight(entry, clientWidth);
  }
  const serverEstimate = normalizeEstimatedHeight(entry.estimatedHeightPx);
  if (hasLocalProseContent(entry)) {
    const localEstimate = estimateHistoryEntryHeight(entry, clientWidth);
    return serverEstimate !== null ? Math.max(serverEstimate, localEstimate) : localEstimate;
  }
  return serverEstimate ?? estimateHistoryEntryHeight(entry, clientWidth);
}

export function resolveHistoryViewportEntryHeight(
  entry: AppServerControlHistoryEntry,
  state: SessionAppServerControlViewState | undefined,
  clientWidth: number,
): number {
  if (!state) return resolveHistoryEstimatedEntryHeight(entry, clientWidth);

  // Scroll reads share the active bucket. Touching all three LRU maps and
  // allocating an adapter per row makes even an already measured window costly.
  if (state.historyMeasuredWidthBucket !== resolveHistoryMeasurementWidthBucket(clientWidth)) {
    activateHistoryMeasurementBucket(state, clientWidth);
  }
  return (
    state.historyMeasuredHeights.get(entry.id) ??
    state.historyObservedHeights.get(entry.id) ??
    resolveHistoryEstimatedEntryHeight(entry, clientWidth)
  );
}
