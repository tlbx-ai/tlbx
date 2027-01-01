import type { SessionAppServerControlViewState } from './types';

export const HISTORY_DISCRETE_WHEEL_LINE_PX = 36;
export const HISTORY_DISCRETE_WHEEL_MIN_PIXEL_DELTA = 48;
export const HISTORY_TRACKPAD_GESTURE_HOLD_MS = 400;
const HISTORY_WHEEL_ANIMATION_TAU_MS = 42;
const HISTORY_WHEEL_SETTLE_EPSILON_PX = 0.75;

export interface HistoryWheelEventLike {
  isTrusted?: boolean;
  ctrlKey: boolean;
  metaKey: boolean;
  altKey: boolean;
  shiftKey: boolean;
  defaultPrevented: boolean;
  deltaX: number;
  deltaY: number;
  deltaMode: number;
}

/**
 * Distinguish discrete desktop mouse wheel notches from continuous trackpad/touchpad
 * gestures so touchpads keep native 1:1 momentum while mouse wheels move by an exact
 * CSS pixel budget independent of message heights and virtualizer height compensation.
 */
export function classifyHistoryWheelInput(
  event: HistoryWheelEventLike,
  nowMs: number,
  lastTrackpadAtMs: number,
): { mode: 'discrete' | 'native'; nextLastTrackpadAtMs: number } {
  if (
    event.isTrusted === false ||
    event.ctrlKey ||
    event.metaKey ||
    event.altKey ||
    event.shiftKey ||
    event.defaultPrevented ||
    !Number.isFinite(event.deltaY) ||
    event.deltaY === 0
  ) {
    return { mode: 'native', nextLastTrackpadAtMs: lastTrackpadAtMs };
  }

  if (event.deltaMode === 1 || event.deltaMode === 2) {
    return { mode: 'discrete', nextLastTrackpadAtMs: lastTrackpadAtMs };
  }

  const isHorizontalOrFine =
    Math.abs(event.deltaX) > 0 || Math.abs(event.deltaY) < HISTORY_DISCRETE_WHEEL_MIN_PIXEL_DELTA;
  if (isHorizontalOrFine || nowMs - lastTrackpadAtMs <= HISTORY_TRACKPAD_GESTURE_HOLD_MS) {
    return { mode: 'native', nextLastTrackpadAtMs: nowMs };
  }

  return { mode: 'discrete', nextLastTrackpadAtMs: lastTrackpadAtMs };
}

export function resolveDiscreteHistoryWheelDeltaPx(
  event: Pick<HistoryWheelEventLike, 'deltaY' | 'deltaMode'>,
  clientHeight: number,
): number {
  const safeHeight = Math.max(1, Number.isFinite(clientHeight) ? clientHeight : 0);
  const raw =
    event.deltaMode === 1
      ? event.deltaY * HISTORY_DISCRETE_WHEEL_LINE_PX
      : event.deltaMode === 2
        ? event.deltaY * Math.max(120, Math.round(safeHeight * 0.85))
        : event.deltaY;
  if (!Number.isFinite(raw) || raw === 0) return 0;
  const maxSingleDelta = Math.max(400, safeHeight);
  return Math.max(-maxSingleDelta, Math.min(maxSingleDelta, raw));
}

export function hasScrollableVerticalAncestor(
  target: EventTarget | null,
  boundary: HTMLElement,
  deltaY: number,
): boolean {
  if (typeof Element === 'undefined' || !(target instanceof Element)) return false;
  let current: Element | null = target;
  while (current && current !== boundary) {
    if (current instanceof HTMLElement && current.scrollHeight > current.clientHeight + 1) {
      const overflowY =
        typeof getComputedStyle === 'function' ? getComputedStyle(current).overflowY : '';
      if (overflowY === 'auto' || overflowY === 'scroll' || overflowY === 'overlay') {
        const canScroll =
          deltaY < 0
            ? current.scrollTop > 0.5
            : current.scrollTop + current.clientHeight < current.scrollHeight - 0.5;
        if (canScroll) return true;
      }
    }
    current = current.parentElement;
  }
  return false;
}

export function queueDiscreteHistoryWheelDelta(
  currentRemainingPx: number,
  deltaPx: number,
  clientHeight: number,
): number {
  if (!Number.isFinite(deltaPx) || deltaPx === 0) return currentRemainingPx;
  const base =
    currentRemainingPx !== 0 && Math.sign(currentRemainingPx) === Math.sign(deltaPx)
      ? currentRemainingPx
      : 0;
  const maxQueued = Math.max(1200, Math.max(1, clientHeight) * 2);
  return Math.max(-maxQueued, Math.min(maxQueued, base + deltaPx));
}

export function computeHistoryWheelFrameStep(
  remainingPx: number,
  dtMs: number,
  reducedMotion: boolean,
): { stepPx: number; nextRemainingPx: number } {
  if (!Number.isFinite(remainingPx) || remainingPx === 0) {
    return { stepPx: 0, nextRemainingPx: 0 };
  }
  if (reducedMotion || Math.abs(remainingPx) <= HISTORY_WHEEL_SETTLE_EPSILON_PX) {
    return { stepPx: remainingPx, nextRemainingPx: 0 };
  }
  const clampedDt = Math.max(4, Math.min(64, Number.isFinite(dtMs) ? dtMs : 16.67));
  const factor = 1 - Math.exp(-clampedDt / HISTORY_WHEEL_ANIMATION_TAU_MS);
  const rawStep = remainingPx * factor;
  const stepPx =
    Math.abs(rawStep) < 1 ? Math.sign(remainingPx) * Math.min(Math.abs(remainingPx), 1) : rawStep;
  const nextRemainingPx = remainingPx - stepPx;
  if (Math.abs(nextRemainingPx) <= HISTORY_WHEEL_SETTLE_EPSILON_PX) {
    return { stepPx: remainingPx, nextRemainingPx: 0 };
  }
  return { stepPx, nextRemainingPx };
}

export function applyHistoryWheelStep(args: {
  viewport: Pick<HTMLDivElement, 'scrollTop' | 'scrollHeight' | 'clientHeight'>;
  remainingPx: number;
  dtMs: number;
  reducedMotion: boolean;
  hasOlderHistory: boolean;
  hasNewerHistory: boolean;
}): {
  appliedPx: number;
  nextRemainingPx: number;
  overflowDeltaPx: number;
  done: boolean;
} {
  const { viewport, remainingPx, dtMs, reducedMotion, hasOlderHistory, hasNewerHistory } = args;
  const { stepPx, nextRemainingPx } = computeHistoryWheelFrameStep(
    remainingPx,
    dtMs,
    reducedMotion,
  );
  if (stepPx === 0) {
    return { appliedPx: 0, nextRemainingPx: 0, overflowDeltaPx: 0, done: true };
  }

  const maxScrollTop = Math.max(0, viewport.scrollHeight - viewport.clientHeight);
  const before = viewport.scrollTop;
  const target = Math.max(0, Math.min(maxScrollTop, before + stepPx));
  const appliedPx = target - before;
  if (appliedPx !== 0) {
    viewport.scrollTop = target;
  }

  const hitEdge = Math.abs(stepPx - appliedPx) > 0.5;
  if (hitEdge) {
    const unspent = remainingPx - appliedPx;
    const hasMore = remainingPx < 0 ? hasOlderHistory : hasNewerHistory;
    const overflowDeltaPx =
      hasMore && Math.abs(unspent) >= 1
        ? Math.sign(unspent) * Math.min(Math.max(1, viewport.clientHeight), Math.abs(unspent))
        : 0;
    return { appliedPx, nextRemainingPx: 0, overflowDeltaPx, done: true };
  }

  return {
    appliedPx,
    nextRemainingPx,
    overflowDeltaPx: 0,
    done: nextRemainingPx === 0,
  };
}

export function cancelDiscreteHistoryWheelAnimation(
  state: SessionAppServerControlViewState | undefined,
): void {
  if (!state) return;
  state.historyWheelRemainingPx = 0;
  state.historyWheelLastFrameAt = 0;
  if (state.historyWheelAnimFrame != null) {
    if (typeof window !== 'undefined' && typeof window.cancelAnimationFrame === 'function') {
      window.cancelAnimationFrame(state.historyWheelAnimFrame);
    }
    state.historyWheelAnimFrame = null;
  }
}

/** Resolve a carried gesture in the new kernel's pixel coordinates before mounting rows. */
export function resolveHistoryWheelMotion(args: {
  scrollTop: number;
  scrollHeight: number;
  clientHeight: number;
  deltaY: number;
  hasMore: boolean;
}): { scrollTop: number; remainingDeltaPx: number } {
  const origin = Math.max(
    0,
    Math.min(Math.max(0, args.scrollHeight - args.clientHeight), args.scrollTop),
  );
  const target = Math.max(
    0,
    Math.min(Math.max(0, args.scrollHeight - args.clientHeight), origin + args.deltaY),
  );
  const remaining = args.hasMore ? args.deltaY - (target - origin) : 0;
  return { scrollTop: target, remainingDeltaPx: Math.abs(remaining) < 1 ? 0 : remaining };
}

/** Remember only the part the native scroller cannot consume at a retained-window edge. */
export function retainHistoryWheelOverflow(
  state: SessionAppServerControlViewState,
  deltaY: number,
): void {
  const viewport = state.historyViewport;
  if (!viewport || !Number.isFinite(deltaY) || deltaY === 0) return;
  const hasMore = deltaY < 0 ? state.snapshot?.hasOlderHistory : state.snapshot?.hasNewerHistory;
  if (!hasMore) {
    state.historyPendingWheelDeltaPx = 0;
    return;
  }
  const available =
    deltaY < 0
      ? Math.max(0, viewport.scrollTop)
      : Math.max(0, viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop);
  // Coalesce blocked events instead of accumulating several screens of
  // movement while a slow page is in flight. Native scroll owns the rest.
  state.historyPendingWheelDeltaPx =
    Math.sign(deltaY) * Math.min(viewport.clientHeight, Math.max(0, Math.abs(deltaY) - available));
}
