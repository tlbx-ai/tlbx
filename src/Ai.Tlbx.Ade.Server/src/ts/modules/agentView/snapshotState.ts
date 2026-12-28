import type {
  AppServerControlHistoryDelta,
  AppServerControlHistoryItem,
  AppServerControlHistorySnapshot,
} from '../../api/client';
import type { AppServerControlAttachmentReference } from '../../api/types';
import type { SessionAppServerControlViewState } from './types';

function cloneHistoryAttachments(
  attachments: readonly AppServerControlAttachmentReference[] | undefined,
): AppServerControlAttachmentReference[] {
  return attachments?.map((attachment) => ({ ...attachment })) ?? [];
}

export function applyAppServerControlHistoryWindowState(
  state: SessionAppServerControlViewState,
  snapshot: AppServerControlHistorySnapshot,
): void {
  const windowStart =
    typeof snapshot.historyWindowStart === 'number' ? snapshot.historyWindowStart : 0;
  const windowEnd =
    typeof snapshot.historyWindowEnd === 'number'
      ? snapshot.historyWindowEnd
      : windowStart + snapshot.history.length;
  let windowSize = Math.max(0, windowEnd - windowStart);
  if (windowSize === 0 && snapshot.historyCount > 0 && snapshot.history.length === 0) {
    windowSize = Math.max(1, state.historyWindowTargetCount, state.historyWindowCount);
  }
  state.historyWindowStart = windowStart;
  state.historyWindowCount = windowSize;
  state.historyWindowTargetCount = Math.max(1, state.historyWindowTargetCount || 0, windowSize);
}

export function collapseSnapshotToLatestWindow(
  state: SessionAppServerControlViewState,
  targetWindowCount: number,
): void {
  const snapshot = state.snapshot;
  if (!snapshot) {
    return;
  }

  const retainedEntries =
    snapshot.history.length > targetWindowCount
      ? snapshot.history.slice(-targetWindowCount)
      : snapshot.history.slice();
  const historyCount = Math.max(snapshot.historyCount, retainedEntries.length);

  snapshot.history = retainedEntries;
  snapshot.historyCount = historyCount;
  snapshot.historyWindowEnd = historyCount;
  snapshot.historyWindowStart = Math.max(0, historyCount - retainedEntries.length);
  snapshot.hasOlderHistory = snapshot.historyWindowStart > 0;
  snapshot.hasNewerHistory = false;
  state.historyWindowStart = snapshot.historyWindowStart;
  state.historyWindowCount = retainedEntries.length;
  state.historyWindowTargetCount = Math.max(1, targetWindowCount);
  retainWindowSummaries(snapshot);
}

const HEAVY_BACKGROUND_HISTORY_KINDS = new Set(['tool', 'diff', 'reasoning']);

function isHeavyBackgroundKind(kind: string | null | undefined): boolean {
  return HEAVY_BACKGROUND_HISTORY_KINDS.has((kind ?? '').toLowerCase());
}

function stripHeavyHistoryItem(item: AppServerControlHistoryItem): {
  item: AppServerControlHistoryItem;
  stripped: boolean;
} {
  if (!isHeavyBackgroundKind(item.kind)) return { item, stripped: false };
  const hasBody = item.body.length > 0;
  const hasEvidence = Boolean(
    item.toolPresentation?.evidence || item.toolPresentation?.mcp?.parameters,
  );
  if (!hasBody && !hasEvidence) return { item, stripped: false };
  return {
    stripped: true,
    item: {
      ...item,
      body: '',
      toolPresentation: item.toolPresentation
        ? {
            ...item.toolPresentation,
            evidence: null,
            mcp: item.toolPresentation.mcp
              ? { ...item.toolPresentation.mcp, parameters: null }
              : null,
            paths: [...item.toolPresentation.paths],
          }
        : null,
    },
  };
}

/**
 * Strips bulky tool/diff/reasoning bodies from a hidden session's snapshot while
 * preserving user & assistant conversation messages for instant tab switches.
 */
export function stripHeavyToolPayloadsFromSnapshot(
  snapshot: AppServerControlHistorySnapshot,
): boolean {
  let stripped = false;
  snapshot.history = snapshot.history.map((entry) => {
    const res = stripHeavyHistoryItem(entry);
    if (res.stripped) stripped = true;
    return res.item;
  });
  snapshot.items = snapshot.items.map((item) => {
    if (!item.detail) return item;
    stripped = true;
    return { ...item, detail: null };
  });
  if (
    snapshot.streams.commandOutput ||
    snapshot.streams.fileChangeOutput ||
    snapshot.streams.unifiedDiff ||
    snapshot.streams.reasoningText ||
    snapshot.streams.reasoningSummaryText
  ) {
    stripped = true;
    snapshot.streams = {
      ...snapshot.streams,
      commandOutput: '',
      fileChangeOutput: '',
      unifiedDiff: '',
      reasoningText: '',
      reasoningSummaryText: '',
    };
  }
  return stripped;
}

/**
 * Filters a live delta for a hidden session so user/assistant messages and requests
 * continue updating in real time while heavy tool outputs/diffs are deferred until focus.
 */
export function filterHiddenBackgroundDelta(delta: AppServerControlHistoryDelta): {
  delta: AppServerControlHistoryDelta;
  strippedToolData: boolean;
} {
  let strippedToolData = false;
  const historyUpserts = delta.historyUpserts.map((entry) => {
    const res = stripHeavyHistoryItem(entry);
    if (res.stripped) strippedToolData = true;
    return res.item;
  });
  const historyTextDeltas = (delta.historyTextDeltas ?? []).filter((chunk) => {
    if (isHeavyBackgroundKind(chunk.kind)) {
      strippedToolData = true;
      return false;
    }
    return true;
  });
  const itemUpserts = delta.itemUpserts.map((item) => {
    if (!item.detail) return item;
    strippedToolData = true;
    return { ...item, detail: null };
  });
  const hasHeavyStreams = Boolean(
    delta.streams.commandOutput ||
    delta.streams.fileChangeOutput ||
    delta.streams.unifiedDiff ||
    delta.streams.reasoningText ||
    delta.streams.reasoningSummaryText,
  );
  if (hasHeavyStreams) strippedToolData = true;
  return {
    strippedToolData,
    delta: {
      ...delta,
      historyUpserts,
      historyTextDeltas,
      itemUpserts,
      streams: hasHeavyStreams
        ? {
            ...delta.streams,
            commandOutput: '',
            fileChangeOutput: '',
            unifiedDiff: '',
            reasoningText: '',
            reasoningSummaryText: '',
          }
        : delta.streams,
    },
  };
}

export function applyCanonicalAppServerControlDelta(
  state: SessionAppServerControlViewState,
  delta: AppServerControlHistoryDelta,
): boolean {
  const snapshot = state.snapshot;
  if (!snapshot) {
    return false;
  }

  const previousHistoryCount = snapshot.historyCount;
  snapshot.provider = delta.provider || snapshot.provider;
  snapshot.generatedAt = delta.generatedAt;
  snapshot.latestSequence = Math.max(snapshot.latestSequence, delta.latestSequence);
  snapshot.historyCount = Math.max(delta.historyCount, snapshot.historyCount);
  snapshot.session = cloneSnapshotSessionSummary(delta.session, snapshot.session);
  snapshot.thread = cloneSnapshotThreadSummary(delta.thread);
  snapshot.currentTurn = cloneSnapshotTurnSummary(delta.currentTurn);
  snapshot.quickSettings = cloneSnapshotQuickSettingsSummary(
    delta.quickSettings,
    snapshot.quickSettings,
  );
  snapshot.streams = cloneSnapshotStreamsSummary(delta.streams, snapshot.streams);
  snapshot.items = upsertSnapshotItems(snapshot.items, delta.itemUpserts, delta.itemRemovals);
  snapshot.requests = upsertSnapshotRequests(
    snapshot.requests,
    delta.requestUpserts,
    delta.requestRemovals,
  );
  snapshot.notices = upsertSnapshotNotices(snapshot.notices, delta.noticeUpserts);
  const requiresWindowRefresh = applyHistoryWindowDelta(
    state,
    snapshot,
    previousHistoryCount,
    delta.historyUpserts,
    delta.historyTextDeltas ?? [],
    delta.historyRemovals,
  );
  retainWindowSummaries(snapshot);
  return requiresWindowRefresh;
}

export type HistoryRange = { startIndex: number; count: number };

// Retain only the evicted edge and its boundary row. A delta, refresh or
// hidden-session compaction replaces the array and releases the cache key.
// The edge has its own array so repeated swaps never form a chain.
const previousEdges = new WeakMap<
  AppServerControlHistoryItem[],
  { width: number; snapshot: AppServerControlHistorySnapshot }
>();

function rememberHistoryEdge(
  current: AppServerControlHistorySnapshot,
  next: AppServerControlHistorySnapshot,
  width: number,
): void {
  const droppedPrefix = next.historyWindowStart > current.historyWindowStart;
  if (!droppedPrefix && next.historyWindowEnd >= current.historyWindowEnd) return;
  const start = droppedPrefix ? current.historyWindowStart : next.historyWindowEnd - 1;
  const end = droppedPrefix ? next.historyWindowStart + 1 : current.historyWindowEnd;
  const edge = {
    ...current,
    historyWindowStart: start,
    historyWindowEnd: end,
    history: current.history.slice(
      start - current.historyWindowStart,
      end - current.historyWindowStart,
    ),
  };
  retainWindowSummaries(edge);
  previousEdges.set(next.history, { width, snapshot: edge });
}

export function previousHistorySlice(
  current: AppServerControlHistorySnapshot,
  slice: HistoryRange,
  width: number,
  revision: string,
): AppServerControlHistorySnapshot | null {
  const cached = previousEdges.get(current.history);
  if (!cached || cached.width !== width || !sameHistoryVersion(current, cached.snapshot))
    return null;
  const edge = cached.snapshot;
  const offset = slice.startIndex - edge.historyWindowStart;
  if (offset < 0 || offset + slice.count > edge.history.length) return null;
  return {
    ...current,
    windowRevision: revision,
    historyWindowStart: slice.startIndex,
    historyWindowEnd: slice.startIndex + slice.count,
    history: edge.history.slice(offset, offset + slice.count),
    items: edge.items,
    requests: edge.requests,
  };
}

// A one-row overlap verifies the boundary. A gap, a partial response or
// a changed sequence requires an authoritative read of the desired window.
export function missingHistorySlice(
  current: AppServerControlHistorySnapshot,
  target: HistoryRange,
): HistoryRange | null {
  const { historyWindowStart: start, historyWindowEnd: end } = current;
  if (current.history.length !== end - start || !current.history.length) return null;
  const from = target.startIndex,
    to = from + target.count;
  if (from < start && to <= end && to > start + 1)
    return { startIndex: from, count: start - from + 1 };
  if (to > end && from >= start && from < end - 1)
    return { startIndex: end - 1, count: to - end + 1 };
  return null;
}

function sameHistoryVersion(
  current: AppServerControlHistorySnapshot,
  incoming: AppServerControlHistorySnapshot,
): boolean {
  return (
    incoming.sessionId === current.sessionId &&
    incoming.thread.threadId === current.thread.threadId &&
    incoming.latestSequence === current.latestSequence &&
    incoming.historyCount === current.historyCount
  );
}

function canMergeStreamingPrependSlice(
  current: AppServerControlHistorySnapshot,
  incoming: AppServerControlHistorySnapshot,
  target: HistoryRange,
): boolean {
  if (target.startIndex >= current.historyWindowStart) return false;
  if (
    incoming.sessionId !== current.sessionId ||
    incoming.thread.threadId !== current.thread.threadId
  )
    return false;
  // When streaming appends to the live tail, strictly older slices still share
  // immutable prefix indices; the boundary entryId check below verifies alignment.
  return (
    incoming.historyWindowEnd <= current.historyCount &&
    incoming.historyCount <= current.historyCount
  );
}

/**
 * Preserves newer live-tail metadata when a historical browse window arrives
 * after streaming deltas incremented latestSequence on the live edge.
 */
export function mergeLiveTailMetadataIntoHistoricalWindow(
  historical: AppServerControlHistorySnapshot,
  live: AppServerControlHistorySnapshot,
): AppServerControlHistorySnapshot {
  const historyCount = Math.max(historical.historyCount, live.historyCount);
  const merged: AppServerControlHistorySnapshot = {
    ...historical,
    generatedAt: live.generatedAt,
    latestSequence: Math.max(historical.latestSequence, live.latestSequence),
    historyCount,
    hasNewerHistory: historical.historyWindowEnd < historyCount,
    session: cloneSnapshotSessionSummary(live.session, historical.session),
    thread: cloneSnapshotThreadSummary(live.thread),
    currentTurn: cloneSnapshotTurnSummary(live.currentTurn),
    quickSettings: cloneSnapshotQuickSettingsSummary(live.quickSettings, historical.quickSettings),
    streams: cloneSnapshotStreamsSummary(live.streams, historical.streams),
    requests: upsertSnapshotRequests(historical.requests, live.requests, []),
    notices: upsertSnapshotNotices(historical.notices, live.notices),
  };
  retainWindowSummaries(merged);
  return merged;
}

function matchesExpectedSliceShape(
  current: AppServerControlHistorySnapshot,
  incoming: AppServerControlHistorySnapshot,
  target: HistoryRange,
  slice: HistoryRange | null,
): slice is HistoryRange {
  if (!slice) return false;
  const versionMatches =
    sameHistoryVersion(current, incoming) ||
    canMergeStreamingPrependSlice(current, incoming, target);
  return (
    versionMatches &&
    incoming.historyWindowStart === slice.startIndex &&
    incoming.historyWindowEnd === slice.startIndex + slice.count &&
    incoming.history.length === slice.count
  );
}

export function mergeHistorySlice(
  current: AppServerControlHistorySnapshot,
  incoming: AppServerControlHistorySnapshot,
  target: HistoryRange,
  cacheWidth: number | null,
): AppServerControlHistorySnapshot | null {
  const slice = missingHistorySlice(current, target);
  if (!matchesExpectedSliceShape(current, incoming, target, slice)) return null;
  const from = target.startIndex,
    to = from + target.count;
  const prepend = from < current.historyWindowStart;
  const boundary = incoming.history[prepend ? incoming.history.length - 1 : 0];
  const known = current.history[prepend ? 0 : current.history.length - 1];
  if (!known || boundary?.entryId !== known.entryId) return null;
  const history = prepend
    ? incoming.history.concat(current.history.slice(1, to - current.historyWindowStart))
    : current.history.slice(from - current.historyWindowStart, -1).concat(incoming.history);
  if (
    history.length !== target.count ||
    new Set(history.map((row) => row.entryId)).size !== history.length
  )
    return null;
  const baseMerged: AppServerControlHistorySnapshot = {
    ...incoming,
    history,
    historyWindowStart: from,
    historyWindowEnd: to,
    hasOlderHistory: from > 0,
    hasNewerHistory: to < Math.max(incoming.historyCount, current.historyCount),
    items: upsertSnapshotItems(current.items, incoming.items, []),
    requests: upsertSnapshotRequests(current.requests, incoming.requests, []),
  };
  const merged =
    current.latestSequence > incoming.latestSequence
      ? mergeLiveTailMetadataIntoHistoricalWindow(baseMerged, current)
      : baseMerged;
  retainWindowSummaries(merged);
  if (cacheWidth !== null) rememberHistoryEdge(current, merged, cacheWidth);
  return merged;
}

function retainWindowSummaries(snapshot: AppServerControlHistorySnapshot): void {
  const itemIds = new Set(
    snapshot.history.flatMap((entry) => (entry.itemId ? [entry.itemId] : [])),
  );
  const requestIds = new Set(
    snapshot.history.flatMap((entry) => (entry.requestId ? [entry.requestId] : [])),
  );
  const keepItem = (item: AppServerControlHistorySnapshot['items'][number]) =>
    itemIds.has(item.itemId) ||
    item.aliasItemIds?.some((alias) => itemIds.has(alias)) === true ||
    isCurrentActivityItem(snapshot, item);
  const keepRequest = (request: AppServerControlHistorySnapshot['requests'][number]) =>
    requestIds.has(request.requestId) || request.state.toLowerCase() === 'open';
  // A no-op patch keeps identity. Evict only browser-owned summaries, never canonical host data.
  if (!snapshot.items.every(keepItem)) {
    snapshot.items = snapshot.items.filter(keepItem);
  }
  if (!snapshot.requests.every(keepRequest)) {
    snapshot.requests = snapshot.requests.filter(keepRequest);
  }
}

function isCurrentActivityItem(
  snapshot: AppServerControlHistorySnapshot,
  item: AppServerControlHistorySnapshot['items'][number],
): boolean {
  if (
    ['completed', 'resolved', 'failed', 'stopped', 'error', 'cancelled'].includes(
      snapshot.currentTurn.state.toLowerCase(),
    ) ||
    (item.turnId && snapshot.currentTurn.turnId && item.turnId !== snapshot.currentTurn.turnId)
  ) {
    return false;
  }
  return [
    'active',
    'in progress',
    'inprogress',
    'in_progress',
    'open',
    'running',
    'starting',
    'started',
    'streaming',
  ].includes(item.status.trim().toLowerCase());
}

function applyHistoryWindowDelta(
  state: SessionAppServerControlViewState,
  snapshot: AppServerControlHistorySnapshot,
  previousHistoryCount: number,
  upserts: readonly AppServerControlHistoryItem[],
  textDeltas: readonly NonNullable<AppServerControlHistoryDelta['historyTextDeltas']>[number][],
  removals: readonly string[],
): boolean {
  const currentWindowStart = snapshot.historyWindowStart;
  const currentWindowEnd = snapshot.historyWindowEnd;
  const wasLiveEdge = state.historyAutoScrollPinned && currentWindowEnd >= previousHistoryCount;
  const nextEntries = snapshot.history.map(cloneSnapshotHistoryEntry);
  const entryIndexById = new Map(nextEntries.map((entry, index) => [entry.entryId, index]));
  let requiresWindowRefresh = resolveHistoryWindowRefreshRequirement(
    wasLiveEdge,
    currentWindowStart,
    upserts,
  );

  applyHistoryEntryRemovals(nextEntries, entryIndexById, removals);
  applyHistoryEntryUpserts(
    nextEntries,
    entryIndexById,
    upserts,
    wasLiveEdge,
    currentWindowStart,
    currentWindowEnd,
  );

  for (const textDelta of textDeltas) {
    const existingIndex = entryIndexById.get(textDelta.entryId);
    if (existingIndex === undefined) {
      if (wasLiveEdge) {
        requiresWindowRefresh = true;
      }
      continue;
    }

    const target = nextEntries[existingIndex];
    if (!target || target.body.length !== textDelta.expectedBaseLength) {
      requiresWindowRefresh = true;
      continue;
    }

    target.body += textDelta.appendBody;
    target.status = textDelta.status;
    target.streaming = textDelta.streaming;
    target.updatedAt = textDelta.updatedAt;
    if (textDelta.title) target.title = textDelta.title;
    if (textDelta.itemType) target.itemType = textDelta.itemType;
  }

  nextEntries.sort((left, right) => left.order - right.order);
  const targetWindowCount = Math.max(
    1,
    state.historyWindowTargetCount || 0,
    state.historyWindowCount || 0,
    snapshot.history.length || 1,
  );
  applyHistoryWindowEntries(
    snapshot,
    nextEntries,
    wasLiveEdge,
    currentWindowStart,
    currentWindowEnd,
    targetWindowCount,
  );

  snapshot.hasOlderHistory = snapshot.historyWindowStart > 0;
  snapshot.hasNewerHistory = snapshot.historyWindowEnd < snapshot.historyCount;
  state.historyWindowStart = snapshot.historyWindowStart;
  state.historyWindowCount = snapshot.history.length;
  return requiresWindowRefresh;
}

function resolveHistoryWindowRefreshRequirement(
  wasLiveEdge: boolean,
  currentWindowStart: number,
  upserts: readonly AppServerControlHistoryItem[],
): boolean {
  if (wasLiveEdge) {
    return false;
  }

  const hasEarlierOffWindowUpsert = upserts.some((upsert) => {
    const absoluteIndex = Math.max(0, upsert.order - 1);
    return absoluteIndex < currentWindowStart;
  });
  // An unknown removal is normally a provisional live-tail entry that was canonicalized outside
  // the retained browse window. Refreshing the reader's window for it causes the viewport to jump.
  // Concrete removals inside the retained window are applied above; off-window changes reconcile
  // naturally on the next explicit kernel-edge fetch.
  return hasEarlierOffWindowUpsert;
}

function applyHistoryEntryRemovals(
  entries: AppServerControlHistoryItem[],
  entryIndexById: Map<string, number>,
  removals: readonly string[],
): void {
  for (const entryId of removals) {
    const index = entryIndexById.get(entryId);
    if (index === undefined) {
      continue;
    }

    entries.splice(index, 1);
    entryIndexById.delete(entryId);
    reindexHistoryEntryMap(entryIndexById, entries);
  }
}

function applyHistoryEntryUpserts(
  entries: AppServerControlHistoryItem[],
  entryIndexById: Map<string, number>,
  upserts: readonly AppServerControlHistoryItem[],
  wasLiveEdge: boolean,
  currentWindowStart: number,
  currentWindowEnd: number,
): void {
  for (const upsert of upserts) {
    const cloned = cloneSnapshotHistoryEntry(upsert);
    const existingIndex = entryIndexById.get(cloned.entryId);
    if (existingIndex !== undefined) {
      entries.splice(existingIndex, 1, cloned);
      continue;
    }

    if (wasLiveEdge) {
      entries.push(cloned);
      entryIndexById.set(cloned.entryId, entries.length - 1);
      continue;
    }

    const absoluteIndex = Math.max(0, cloned.order - 1);
    if (absoluteIndex >= currentWindowStart && absoluteIndex < currentWindowEnd) {
      entries.push(cloned);
      entryIndexById.set(cloned.entryId, entries.length - 1);
    }
  }
}

function applyHistoryWindowEntries(
  snapshot: AppServerControlHistorySnapshot,
  entries: readonly AppServerControlHistoryItem[],
  wasLiveEdge: boolean,
  currentWindowStart: number,
  currentWindowEnd: number,
  targetWindowCount: number,
): void {
  if (wasLiveEdge) {
    applyLiveEdgeHistoryWindow(snapshot, entries, targetWindowCount);
    return;
  }

  snapshot.history = entries.filter((entry) => {
    const absoluteIndex = Math.max(0, entry.order - 1);
    return absoluteIndex >= currentWindowStart && absoluteIndex < currentWindowEnd;
  });
  snapshot.historyWindowStart = currentWindowStart;
  snapshot.historyWindowEnd = snapshot.historyWindowStart + snapshot.history.length;
}

function applyLiveEdgeHistoryWindow(
  snapshot: AppServerControlHistorySnapshot,
  entries: readonly AppServerControlHistoryItem[],
  targetWindowCount: number,
): void {
  const trimmedEntries =
    entries.length > targetWindowCount ? entries.slice(-targetWindowCount) : entries.slice();
  snapshot.history = trimmedEntries;
  snapshot.historyWindowEnd = snapshot.historyCount;
  snapshot.historyWindowStart = Math.max(0, snapshot.historyCount - trimmedEntries.length);
}

function reindexHistoryEntryMap(
  entryIndexById: Map<string, number>,
  entries: readonly AppServerControlHistoryItem[],
): void {
  entryIndexById.clear();
  entries.forEach((entry, index) => {
    entryIndexById.set(entry.entryId, index);
  });
}

function upsertSnapshotItems(
  current: AppServerControlHistorySnapshot['items'],
  upserts: readonly AppServerControlHistorySnapshot['items'][number][],
  removals: readonly string[],
): AppServerControlHistorySnapshot['items'] {
  if (upserts.length === 0 && removals.length === 0) {
    return current;
  }

  const next = new Map(current.map((item) => [item.itemId, cloneSnapshotItemSummary(item)]));

  for (const itemId of removals) {
    next.delete(itemId);
  }

  for (const item of upserts) {
    next.set(item.itemId, cloneSnapshotItemSummary(item));
  }

  return Array.from(next.values()).sort(
    (left, right) => new Date(right.updatedAt).getTime() - new Date(left.updatedAt).getTime(),
  );
}

function upsertSnapshotRequests(
  current: AppServerControlHistorySnapshot['requests'],
  upserts: readonly AppServerControlHistorySnapshot['requests'][number][],
  removals: readonly string[],
): AppServerControlHistorySnapshot['requests'] {
  if (upserts.length === 0 && removals.length === 0) {
    return current;
  }

  const next = new Map(
    current.map((request) => [request.requestId, cloneSnapshotRequestSummary(request)]),
  );

  for (const requestId of removals) {
    next.delete(requestId);
  }

  for (const request of upserts) {
    next.set(request.requestId, cloneSnapshotRequestSummary(request));
  }

  return Array.from(next.values()).sort(
    (left, right) => new Date(right.updatedAt).getTime() - new Date(left.updatedAt).getTime(),
  );
}

function upsertSnapshotNotices(
  current: AppServerControlHistorySnapshot['notices'],
  upserts: readonly AppServerControlHistorySnapshot['notices'][number][],
): AppServerControlHistorySnapshot['notices'] {
  if (upserts.length === 0) {
    return current;
  }

  const next = new Map(
    current.map((notice) => [notice.eventId, cloneSnapshotRuntimeNotice(notice)]),
  );

  for (const notice of upserts) {
    next.set(notice.eventId, cloneSnapshotRuntimeNotice(notice));
  }

  return Array.from(next.values())
    .sort((left, right) => new Date(right.createdAt).getTime() - new Date(left.createdAt).getTime())
    .slice(0, 64);
}

function cloneSnapshotHistoryEntry(
  entry: AppServerControlHistoryItem,
): AppServerControlHistoryItem {
  return {
    ...entry,
    toolPresentation: entry.toolPresentation
      ? { ...entry.toolPresentation, paths: [...entry.toolPresentation.paths] }
      : null,
    attachments: cloneHistoryAttachments(entry.attachments),
    fileMentions: (entry.fileMentions ?? []).map((mention) => ({ ...mention })),
    imagePreviews: (entry.imagePreviews ?? []).map((preview) => ({ ...preview })),
  };
}

function cloneSnapshotItemSummary(
  item: AppServerControlHistorySnapshot['items'][number],
): AppServerControlHistorySnapshot['items'][number] {
  return {
    ...item,
    turnId: item.turnId ?? null,
    title: item.title ?? null,
    detail: item.detail ?? null,
    attachments: cloneHistoryAttachments(item.attachments),
  };
}

function cloneSnapshotRequestSummary(
  request: AppServerControlHistorySnapshot['requests'][number],
): AppServerControlHistorySnapshot['requests'][number] {
  return {
    ...request,
    turnId: request.turnId ?? null,
    detail: request.detail ?? null,
    decision: request.decision ?? null,
    questions: request.questions.map((question) => ({
      ...question,
      options: question.options.map((option) => ({ ...option })),
    })),
    answers: request.answers.map((answer) => ({
      questionId: answer.questionId,
      answers: [...answer.answers],
    })),
  };
}

function cloneSnapshotRuntimeNotice(
  notice: AppServerControlHistorySnapshot['notices'][number],
): AppServerControlHistorySnapshot['notices'][number] {
  return {
    ...notice,
    detail: notice.detail ?? null,
  };
}

function cloneSnapshotSessionSummary(
  session: AppServerControlHistorySnapshot['session'],
  previous?: AppServerControlHistorySnapshot['session'],
): AppServerControlHistorySnapshot['session'] {
  const availableCommands =
    session.availableCommandsOmitted && previous?.availableCommands
      ? previous.availableCommands
      : session.availableCommands;
  return {
    ...session,
    ...(availableCommands !== undefined ? { availableCommands } : {}),
    reason: session.reason ?? null,
    lastError: session.lastError ?? null,
    lastEventAt: session.lastEventAt ?? null,
  };
}

function cloneSnapshotThreadSummary(
  thread: AppServerControlHistorySnapshot['thread'],
): AppServerControlHistorySnapshot['thread'] {
  return structuredClone(thread);
}

function cloneSnapshotTurnSummary(
  turn: AppServerControlHistorySnapshot['currentTurn'],
): AppServerControlHistorySnapshot['currentTurn'] {
  return {
    ...turn,
    turnId: turn.turnId ?? null,
    model: turn.model ?? null,
    effort: turn.effort ?? null,
    startedAt: turn.startedAt ?? null,
    completedAt: turn.completedAt ?? null,
  };
}

function applyOmittedQuickSettingsOptions(
  target: AppServerControlHistorySnapshot['quickSettings'],
  previous: AppServerControlHistorySnapshot['quickSettings'] | null | undefined,
): void {
  if (!target.optionsOmitted || !previous) return;
  if (previous.modelOptions) target.modelOptions = previous.modelOptions;
  if (previous.effortOptions) target.effortOptions = previous.effortOptions;
  if (previous.configOptions) target.configOptions = previous.configOptions;
}

function cloneSnapshotQuickSettingsSummary(
  quickSettings: AppServerControlHistorySnapshot['quickSettings'] | null | undefined,
  previous?: AppServerControlHistorySnapshot['quickSettings'] | null,
): AppServerControlHistorySnapshot['quickSettings'] {
  const result: AppServerControlHistorySnapshot['quickSettings'] = {
    ...structuredClone(quickSettings),
    model: quickSettings?.model ?? null,
    effort: quickSettings?.effort ?? null,
    planMode: quickSettings?.planMode ?? 'off',
    permissionMode: quickSettings?.permissionMode ?? 'manual',
    fastMode: quickSettings?.fastMode ?? 'off',
  };
  applyOmittedQuickSettingsOptions(result, previous);
  return result;
}

function cloneSnapshotStreamsSummary(
  streams: AppServerControlHistorySnapshot['streams'],
  previous?: AppServerControlHistorySnapshot['streams'],
): AppServerControlHistorySnapshot['streams'] {
  if (streams.streamsOmitted && previous) {
    return { ...previous };
  }
  return {
    ...streams,
  };
}
