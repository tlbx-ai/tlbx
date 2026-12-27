import { syncAppServerControlTurnExecutionState } from '../appServerControl/input';
import { syncAppServerControlGoal } from '../appServerControl/goals';
import {
  updateAppServerControlHistoryStreamWindow,
  type AppServerControlHistorySnapshot,
} from '../../api/client';
import type { SessionAppServerControlViewState } from './types';
import { buildAppServerControlHistoryEntries } from './historyProcessing';
import {
  applyAppServerControlHistoryWindowState,
  applyCanonicalAppServerControlDelta,
} from './snapshotState';
import { syncAppServerControlQuickSettingsFromHistory } from '../appServerControl/quickSettings';
import type { AppServerControlHistoryDelta } from '../../api/types';

export function applyLiveAppServerControlHistoryDelta(
  state: SessionAppServerControlViewState,
  delta: AppServerControlHistoryDelta,
): boolean {
  const requiresRefresh = applyCanonicalAppServerControlDelta(state, delta);
  if (state.snapshot) {
    syncAppServerControlTurnExecutionState(state.snapshot.sessionId, state.snapshot.currentTurn);
    syncAppServerControlQuickSettingsFromHistory(state.snapshot, state.streamConnected);
    syncAppServerControlGoal(state.snapshot, state.streamConnected);
  }
  return requiresRefresh;
}

export function hasRenderableAppServerControlHistory(
  snapshot: AppServerControlHistorySnapshot | null | undefined,
): boolean {
  if (!snapshot) {
    return false;
  }

  return (
    snapshot.latestSequence > 0 ||
    buildAppServerControlHistoryEntries(snapshot).length > 0 ||
    snapshot.items.length > 0 ||
    snapshot.requests.length > 0 ||
    Boolean(snapshot.streams.assistantText.trim()) ||
    Boolean(snapshot.streams.reasoningText.trim()) ||
    Boolean(snapshot.streams.reasoningSummaryText.trim()) ||
    Boolean(snapshot.streams.planText.trim()) ||
    Boolean(snapshot.streams.commandOutput.trim()) ||
    Boolean(snapshot.streams.fileChangeOutput.trim()) ||
    Boolean(snapshot.streams.unifiedDiff.trim())
  );
}

export function applyFetchedAppServerControlHistoryWindow(
  sessionId: string,
  state: SessionAppServerControlViewState,
  snapshot: AppServerControlHistorySnapshot,
  options: { requireRevisionMatch?: boolean } = {},
): boolean {
  const currentSnapshot = state.snapshot;
  const windowRevision = snapshot.windowRevision ?? null;
  if (
    state.historyWindowRevision &&
    ((windowRevision !== null && windowRevision !== state.historyWindowRevision) ||
      (options.requireRevisionMatch === true && windowRevision === null))
  ) {
    return false;
  }

  if (currentSnapshot && snapshot.latestSequence < currentSnapshot.latestSequence) {
    return false;
  }

  applyAppServerControlHistoryWindowState(state, snapshot);
  state.snapshot = snapshot;
  syncAppServerControlTurnExecutionState(sessionId, snapshot.currentTurn);
  syncAppServerControlQuickSettingsFromHistory(snapshot, state.streamConnected);
  syncAppServerControlGoal(snapshot, state.streamConnected);
  state.historyWindowRevision = windowRevision ?? state.historyWindowRevision;
  if (state.disconnectStream) {
    if (state.historyWindowViewportWidth == null) {
      updateAppServerControlHistoryStreamWindow(
        sessionId,
        state.historyWindowStart,
        state.historyWindowCount,
        state.historyWindowRevision ?? undefined,
      );
    } else {
      updateAppServerControlHistoryStreamWindow(
        sessionId,
        state.historyWindowStart,
        state.historyWindowCount,
        state.historyWindowRevision ?? undefined,
        state.historyWindowViewportWidth,
      );
    }
  }

  return true;
}

/** Hidden compaction shares ownership of window revisions with foreground reads. */
export function beginHiddenHistoryRefresh(state: SessionAppServerControlViewState): boolean {
  if (
    state.refreshInFlight ||
    state.historyPendingViewportSnapshot ||
    !state.historyAutoScrollPinned ||
    state.debugScenarioActive ||
    !state.snapshot
  )
    return false;
  state.refreshInFlight = true;
  return true;
}
