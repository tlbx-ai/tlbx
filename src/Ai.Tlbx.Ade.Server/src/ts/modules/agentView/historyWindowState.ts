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
  mergeLiveTailMetadataIntoHistoricalWindow,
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

function resolveApplicableFetchedSnapshot(
  state: SessionAppServerControlViewState,
  currentSnapshot: AppServerControlHistorySnapshot | null,
  snapshot: AppServerControlHistorySnapshot,
  windowRevision: string | null,
): AppServerControlHistorySnapshot | null {
  if (!currentSnapshot || snapshot.latestSequence >= currentSnapshot.latestSequence) {
    return snapshot;
  }
  // A browse fetch for an older window can arrive after streaming deltas bumped
  // latestSequence on the live tail. Accept it when the revision matches and
  // the fetched slice is strictly behind the live edge.
  const canApplyHistoricalBrowseWindow =
    !state.historyAutoScrollPinned &&
    windowRevision !== null &&
    windowRevision === state.historyWindowRevision &&
    snapshot.sessionId === currentSnapshot.sessionId &&
    snapshot.thread.threadId === currentSnapshot.thread.threadId &&
    snapshot.historyWindowEnd < currentSnapshot.historyCount;
  if (!canApplyHistoricalBrowseWindow) {
    return null;
  }
  return mergeLiveTailMetadataIntoHistoricalWindow(snapshot, currentSnapshot);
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

  const nextSnapshot = resolveApplicableFetchedSnapshot(
    state,
    currentSnapshot,
    snapshot,
    windowRevision,
  );
  if (!nextSnapshot) {
    return false;
  }

  applyAppServerControlHistoryWindowState(state, nextSnapshot);
  state.snapshot = nextSnapshot;
  syncAppServerControlTurnExecutionState(sessionId, nextSnapshot.currentTurn);
  syncAppServerControlQuickSettingsFromHistory(nextSnapshot, state.streamConnected);
  syncAppServerControlGoal(nextSnapshot, state.streamConnected);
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
    state.historyViewportCommitPending ||
    !state.historyAutoScrollPinned ||
    state.debugScenarioActive ||
    !state.snapshot
  )
    return false;
  state.refreshInFlight = true;
  return true;
}
