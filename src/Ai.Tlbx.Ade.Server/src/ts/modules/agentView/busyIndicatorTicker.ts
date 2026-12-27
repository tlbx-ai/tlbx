import type { AppServerControlHistorySnapshot } from '../../api/types';
import type { AppServerControlHistoryEntry, SessionAppServerControlViewState } from './types';
import {
  formatAppServerControlTurnDuration,
  resolveBusyIndicatorElapsedMs,
} from './historyProcessing';

export function syncBusyIndicatorTicker(args: {
  sessionId?: string;
  snapshot: AppServerControlHistorySnapshot | null;
  state: SessionAppServerControlViewState;
  entries: readonly AppServerControlHistoryEntry[];
  renderCurrentAgentView: (sessionId: string, options?: { immediate?: boolean }) => void;
  updateBusyIndicatorElapsed: (sessionId: string, elapsedText: string) => boolean;
  onBusyTick?: (sessionId: string) => void;
}): void {
  const { snapshot, state, entries, renderCurrentAgentView, updateBusyIndicatorElapsed } = args;
  const sessionId = args.sessionId ?? snapshot?.sessionId ?? '';
  const hidden = typeof document !== 'undefined' && document.hidden;
  if (!sessionId || hidden || !entries.some((entry) => entry.busyIndicator)) {
    if (state.busyIndicatorTickHandle !== null) {
      window.clearTimeout(state.busyIndicatorTickHandle);
      state.busyIndicatorTickHandle = null;
    }
    return;
  }

  if (state.busyIndicatorTickHandle !== null) {
    return;
  }

  state.busyIndicatorTickHandle = window.setTimeout(() => {
    state.busyIndicatorTickHandle = null;
    const optimisticSubmittedAt = state.optimisticTurns[0]?.submittedAt;
    const optimisticElapsedMs = optimisticSubmittedAt
      ? Math.max(0, Date.now() - Date.parse(optimisticSubmittedAt))
      : 0;
    const elapsedMs = snapshot
      ? (resolveBusyIndicatorElapsedMs(snapshot) ?? optimisticElapsedMs)
      : Number.isFinite(optimisticElapsedMs)
        ? optimisticElapsedMs
        : 0;
    const elapsedText = formatAppServerControlTurnDuration(elapsedMs);
    args.onBusyTick?.(sessionId);
    if (!updateBusyIndicatorElapsed(sessionId, elapsedText)) {
      renderCurrentAgentView(sessionId, { immediate: true });
      return;
    }

    syncBusyIndicatorTicker(args);
  }, 1000);
}
