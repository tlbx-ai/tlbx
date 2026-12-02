import type { AppServerControlHistoryRequestSummary, MidTermSettingsPublic } from '../../api/types';
import { $currentSettings } from '../../stores';
import { getHistoryChangedFiles } from './historyContent';
import type { AppServerControlHistoryEntry } from './types';

export function areAgentTechnicalDetailsEnabled(
  settings: Pick<MidTermSettingsPublic, 'showAgentTechnicalDetails'> | null | undefined,
): boolean {
  return settings?.showAgentTechnicalDetails === true;
}

export function showAgentTechnicalDetails(): boolean {
  return areAgentTechnicalDetailsEnabled($currentSettings.get());
}

export function isFileChangeHistoryEntry(entry: AppServerControlHistoryEntry): boolean {
  return entry.kind === 'diff' || entry.toolPresentation?.category === 'edit';
}

export function isHistoryError(entry: AppServerControlHistoryEntry): boolean {
  return (
    /error|failed/i.test(entry.sourceStatus ?? '') ||
    /agent.?error/i.test(entry.sourceItemType ?? '') ||
    entry.toolPresentation?.evidenceKind === 'error' ||
    (entry.toolPresentation?.exitCode != null && entry.toolPresentation.exitCode !== 0) ||
    ((entry.kind === 'notice' || entry.kind === 'system') && entry.tone === 'attention')
  );
}

export function hasMcpParameters(parameters: string | null | undefined): boolean {
  return !!parameters?.trim() && !/^(?:\{\s*\}|null)$/.test(parameters.trim());
}

function hasVisibleFileChangeContent(entry: AppServerControlHistoryEntry): boolean {
  return (
    isHistoryError(entry) ||
    getHistoryChangedFiles(entry).length > 0 ||
    (entry.kind === 'diff' && entry.body.trim().length > 0)
  );
}

export function filterReadingHistory(
  entries: readonly AppServerControlHistoryEntry[],
  requests: readonly AppServerControlHistoryRequestSummary[],
  technicalDetails: boolean,
): AppServerControlHistoryEntry[] {
  if (technicalDetails) {
    return [...entries];
  }
  const requestById = new Map(requests.map((request) => [request.requestId, request]));
  const visible = entries.filter((entry) => {
    if (entry.kind === 'request') {
      const request = entry.requestId ? requestById.get(entry.requestId) : undefined;
      return request ? request.state === 'open' : /^(open|pending)$/.test(entry.sourceStatus ?? '');
    }
    if (entry.kind === 'user' || entry.kind === 'assistant' || entry.busyIndicator) {
      return true;
    }
    if (
      entry.toolPresentation?.mcp ||
      entry.sourceItemType === 'proposed_plan' ||
      entry.sourceItemType === 'harness_handoff'
    ) {
      return true;
    }
    if (isFileChangeHistoryEntry(entry)) {
      return hasVisibleFileChangeContent(entry);
    }
    return (
      entry.id === 'midterm-status' ||
      entry.id.startsWith('appServerControl-issue:') ||
      isHistoryError(entry)
    );
  });
  return groupTurnToolsAndChanges(entries, visible);
}

function canCoalesceFileChangeEntry(entry: AppServerControlHistoryEntry): boolean {
  return (
    isFileChangeHistoryEntry(entry) &&
    !isHistoryError(entry) &&
    getHistoryChangedFiles(entry).length > 0
  );
}

function mergeFileChangeEntries(
  base: AppServerControlHistoryEntry,
  next: AppServerControlHistoryEntry,
): AppServerControlHistoryEntry {
  const seen = new Set<string>();
  const combinedPaths: string[] = [];
  for (const path of [
    ...getHistoryChangedFiles(base).map((file) => file.path),
    ...getHistoryChangedFiles(next).map((file) => file.path),
  ]) {
    const key = path.replace(/\\/g, '/').toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    combinedPaths.push(path);
  }
  const mergedBody = [base.body.trim(), next.body.trim()].filter(Boolean).join('\n');
  const presentation = base.toolPresentation ??
    next.toolPresentation ?? {
      category: 'edit' as const,
      label: 'Changed files',
      totalLineCount: 0,
      omittedLineCount: 0,
      paths: [],
    };
  return {
    ...base,
    body: mergedBody,
    toolPresentation: {
      ...presentation,
      category: 'edit',
      paths: combinedPaths,
    },
  };
}

function isEditRetrySuperseded(
  errorEntry: AppServerControlHistoryEntry,
  fileChangeSummary: AppServerControlHistoryEntry | null,
): boolean {
  if (!fileChangeSummary || !isFileChangeHistoryEntry(errorEntry)) return false;
  const errorPaths = getHistoryChangedFiles(errorEntry).map((file) =>
    file.path.replace(/\\/g, '/').toLowerCase(),
  );
  if (errorPaths.length === 0) return false;
  const succeededPaths = new Set(
    getHistoryChangedFiles(fileChangeSummary).map((file) =>
      file.path.replace(/\\/g, '/').toLowerCase(),
    ),
  );
  return errorPaths.every((path) => succeededPaths.has(path));
}

function isRecoveredMidTurnToolError(
  errorEntry: AppServerControlHistoryEntry,
  hasToolSummary: boolean,
  activityIndex: number,
  lastHealthyActivityIndex: number,
): boolean {
  return (
    errorEntry.kind === 'tool' &&
    !isFileChangeHistoryEntry(errorEntry) &&
    hasToolSummary &&
    lastHealthyActivityIndex > activityIndex
  );
}

function isTurnToolOrEditError(entry: AppServerControlHistoryEntry): boolean {
  return isHistoryError(entry) && (entry.kind === 'tool' || isFileChangeHistoryEntry(entry));
}

function groupTurnToolsAndChanges(
  entries: readonly AppServerControlHistoryEntry[],
  visible: readonly AppServerControlHistoryEntry[],
): AppServerControlHistoryEntry[] {
  const visibleIds = new Set(visible.map((entry) => entry.id));
  const result: AppServerControlHistoryEntry[] = [];
  let toolSummary: AppServerControlHistoryEntry | null = null;
  let fileChangeSummary: AppServerControlHistoryEntry | null = null;
  const calls = new Map<string, AppServerControlHistoryEntry>();
  const deferredDiffs: AppServerControlHistoryEntry[] = [];
  const deferredErrors: Array<{ entry: AppServerControlHistoryEntry; activityIndex: number }> = [];
  let activityCounter = 0;
  let lastHealthyActivityIndex = 0;

  const addToolCall = (entry: AppServerControlHistoryEntry): void => {
    const identity = `${entry.sourceTurnId ?? ''}:${entry.sourceItemId || entry.id}`;
    calls.set(identity, entry);
    if (!toolSummary) {
      toolSummary = {
        id: `tool-activity:${entry.id}`,
        order: entry.order,
        kind: 'notice',
        tone: 'info',
        label: '',
        title: '',
        body: '',
        meta: '',
        sourceTurnId: entry.sourceTurnId ?? null,
        sourceItemType: 'tool_activity_summary',
        toolActivityCount: 0,
        toolActivityEntries: [],
      };
    }
  };

  const flush = () => {
    const unresolvedErrors: AppServerControlHistoryEntry[] = [];
    for (const { entry: errorEntry, activityIndex } of deferredErrors) {
      if (isEditRetrySuperseded(errorEntry, fileChangeSummary)) continue;
      if (
        isRecoveredMidTurnToolError(
          errorEntry,
          toolSummary !== null,
          activityIndex,
          lastHealthyActivityIndex,
        )
      ) {
        addToolCall(errorEntry);
        continue;
      }
      unresolvedErrors.push(errorEntry);
    }
    deferredErrors.length = 0;

    if (toolSummary) {
      toolSummary.toolActivityEntries = [...calls.values()];
      toolSummary.toolActivityCount = calls.size;
      toolSummary.body = String(calls.size);
      result.push(toolSummary);
      toolSummary = null;
      calls.clear();
    }
    if (deferredDiffs.length > 0) {
      result.push(...deferredDiffs);
      deferredDiffs.length = 0;
    }
    if (fileChangeSummary) {
      result.push(fileChangeSummary);
      fileChangeSummary = null;
    }
    if (unresolvedErrors.length > 0) {
      result.push(...unresolvedErrors);
    }
    lastHealthyActivityIndex = 0;
  };

  for (const entry of entries) {
    if (visibleIds.has(entry.id)) {
      if (canCoalesceFileChangeEntry(entry)) {
        lastHealthyActivityIndex = ++activityCounter;
        fileChangeSummary = fileChangeSummary
          ? mergeFileChangeEntries(fileChangeSummary, entry)
          : entry;
        continue;
      }
      if (isFileChangeHistoryEntry(entry) && !isHistoryError(entry)) {
        lastHealthyActivityIndex = ++activityCounter;
        deferredDiffs.push(entry);
        continue;
      }
      if (entry.kind === 'tool' && entry.toolPresentation?.mcp && !isHistoryError(entry)) {
        lastHealthyActivityIndex = ++activityCounter;
        addToolCall(entry);
        continue;
      }
      if (isTurnToolOrEditError(entry)) {
        deferredErrors.push({ entry, activityIndex: ++activityCounter });
        continue;
      }
      if (entry.busyIndicator) {
        result.push(entry);
        continue;
      }
      flush();
      result.push(entry);
      continue;
    }
    if (entry.kind !== 'tool') continue;
    lastHealthyActivityIndex = ++activityCounter;
    addToolCall(entry);
  }
  flush();
  return result;
}
