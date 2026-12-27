import type {
  HistoryJumpAlign,
  HistoryVirtualWindow,
  SessionAppServerControlViewState,
} from './types';
import { historyPositions } from './historyMeasurements';
import { syncViewportScrollPosition } from '../../utils/virtualizer';

type JumpState = Pick<
  SessionAppServerControlViewState,
  'historyPendingJumpTargetIndex' | 'historyPendingJumpAlign' | 'historyJumpTargetEntryId'
>;

export function setHistoryJumpTarget(
  state: JumpState,
  index: number,
  align: HistoryJumpAlign,
): void {
  if (state.historyPendingJumpTargetIndex !== index) state.historyJumpTargetEntryId = null;
  state.historyPendingJumpTargetIndex = index;
  state.historyPendingJumpAlign = align;
}

export function clearHistoryJumpTarget(state: JumpState): void {
  state.historyPendingJumpTargetIndex = null;
  state.historyPendingJumpAlign = null;
  state.historyJumpTargetEntryId = null;
}

/** Keep an explicit seek attached to its row through passive hydration and reflow. */
export function alignHistoryJumpTarget(
  viewport: HTMLDivElement,
  state: SessionAppServerControlViewState,
): boolean | null {
  const target = state.historyPendingJumpTargetIndex;
  if (target == null || !state.snapshot) return null;
  const canonicalIds = historyPositions(state.snapshot);
  const stableIndex = state.historyJumpTargetEntryId
    ? state.historyEntries.findIndex(
        (entry) => entry.id === state.historyJumpTargetEntryId && canonicalIds.has(entry.id),
      )
    : -1;
  const index =
    stableIndex >= 0
      ? stableIndex
      : resolveHistoryJumpEntryIndex(state.historyEntries, state.snapshot, target);
  const entry = state.historyEntries[index];
  const position = entry && canonicalIds.get(entry.id);
  const node = entry ? state.historyRenderedNodes.get(entry.id)?.node : null;
  if (
    !position ||
    !node ||
    typeof node.getBoundingClientRect !== 'function' ||
    typeof viewport.getBoundingClientRect !== 'function'
  ) {
    return null;
  }
  state.historyJumpTargetEntryId = entry.id;
  state.historyNavigatorAnchorIndex = Math.max(0, position - 1);
  state.pendingHistoryPrependAnchor = null;
  state.pendingHistoryLayoutAnchor = null;
  const rect = node.getBoundingClientRect();
  const top = viewport.scrollTop + rect.top - viewport.getBoundingClientRect().top;
  const align = state.historyPendingJumpAlign ?? 'center';
  const targetTop =
    align === 'bottom'
      ? top + rect.height - viewport.clientHeight + 32
      : align === 'top'
        ? top - 18
        : top - Math.max(0, (viewport.clientHeight - rect.height) / 2);
  return syncViewportScrollPosition(viewport, targetTop);
}

/** Only a committed frame can end a seek. Observer callbacks can still precede hydration. */
export function landHistoryJump(
  viewport: HTMLDivElement,
  state: SessionAppServerControlViewState,
): boolean | null {
  if (viewport.clientHeight <= 0) return null;
  const adjusted = alignHistoryJumpTarget(viewport, state);
  if (state.historyNavigatorMode === 'browse' && adjusted !== null) clearHistoryJumpTarget(state);
  return adjusted;
}

/** Canonical indexes remain meaningful after the visual projection filters rows. */
export function resolveHistoryJumpEntryIndex(
  entries: readonly { order: number; id?: string }[],
  snapshot: {
    historyWindowStart: number;
    historyWindowEnd: number;
    history?: readonly { entryId: string }[];
  } | null,
  targetIndex: number | null | undefined,
): number {
  if (
    !snapshot ||
    typeof targetIndex !== 'number' ||
    !Number.isFinite(targetIndex) ||
    targetIndex < snapshot.historyWindowStart ||
    targetIndex >= snapshot.historyWindowEnd ||
    entries.length === 0
  ) {
    return -1;
  }

  const canonicalIds = snapshot.history ? historyPositions(snapshot) : null;
  let preceding = -1;
  for (let index = 0; index < entries.length; index += 1) {
    const entry = entries[index];
    if (!entry) continue;
    const position = canonicalIds ? canonicalIds.get(entry.id ?? '') : Math.round(entry.order);
    if (position === undefined) continue;
    if (position - 1 >= targetIndex) return index;
    preceding = index;
  }
  return preceding;
}

/** A jump replaces the mounted corridor rather than mounting the traversed span. */
export function buildHistoryJumpVirtualWindow<T>(
  entries: readonly T[],
  virtualWindow: HistoryVirtualWindow,
  targetEntryIndex: number,
  overscanItems: number,
  resolveEntryHeight: (entry: T) => number,
): HistoryVirtualWindow {
  const count = Math.min(
    entries.length,
    Math.max(overscanItems * 2 + 1, virtualWindow.end - virtualWindow.start),
  );
  const start = Math.max(
    0,
    Math.min(entries.length - count, targetEntryIndex - Math.floor(count / 2)),
  );
  const end = start + count;
  let topSpacerPx = 0;
  let bottomSpacerPx = 0;
  for (let index = 0; index < start; index += 1) {
    const entry = entries[index];
    if (entry !== undefined) topSpacerPx += resolveEntryHeight(entry);
  }
  for (let index = end; index < entries.length; index += 1) {
    const entry = entries[index];
    if (entry !== undefined) bottomSpacerPx += resolveEntryHeight(entry);
  }
  return { start, end, topSpacerPx, bottomSpacerPx };
}

export function clearHistoryNavigatorPreviewTimer(state: SessionAppServerControlViewState): void {
  if (state.historyNavigatorPreviewHandle === null) {
    return;
  }

  window.clearTimeout(state.historyNavigatorPreviewHandle);
  state.historyNavigatorPreviewHandle = null;
}

export function clearHistoryNavigatorHydrateTimer(state: SessionAppServerControlViewState): void {
  if (state.historyNavigatorHydrateHandle === null) {
    return;
  }

  window.clearTimeout(state.historyNavigatorHydrateHandle);
  state.historyNavigatorHydrateHandle = null;
}

export function clearQueuedHistoryNavigatorRequest(state: SessionAppServerControlViewState): void {
  state.historyNavigatorQueuedTargetIndex = null;
  state.historyNavigatorQueuedRequestKind = null;
}

export function cancelHistoryNavigation(state: SessionAppServerControlViewState): void {
  state.historyNavigatorGeneration++;
  clearHistoryNavigatorPreviewTimer(state);
  clearHistoryNavigatorHydrateTimer(state);
  clearQueuedHistoryNavigatorRequest(state);
  clearHistoryJumpTarget(state);
  state.historyNavigatorDragMapping = null;
  state.historyNavigatorDragTargetIndex = null;
  state.historyNavigatorMode = state.historyAutoScrollPinned ? 'follow-live' : 'browse';
}

export function settleHistoryNavigation(
  state: SessionAppServerControlViewState,
  generation: number,
  target: number,
  applied: boolean,
): void {
  if (
    state.historyNavigatorGeneration !== generation ||
    state.historyPendingJumpTargetIndex !== target
  )
    return;
  if (!applied) {
    cancelHistoryNavigation(state);
    return;
  }
  state.historyNavigatorMode = 'browse';
  state.historyNavigatorDragTargetIndex = null;
}

export function historyDragReleaseTarget(event: PointerEvent): number | null {
  return event.type === 'pointerup' ? event.clientY : null;
}

export function isHistoryNavigationActive(state: SessionAppServerControlViewState): boolean {
  return state.historyNavigatorMode === 'drag-preview' || state.historyNavigatorMode === 'settling';
}
