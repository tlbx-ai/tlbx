import type { SessionAppServerControlViewState } from './types';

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
