import type { AppServerControlHistoryEntry } from './types';

const HANDOFF_MARKER_START = '<!-- tlbx:handoff ';
const HANDOFF_MARKER_START_END = ' -->';
const HANDOFF_MARKER_END = '<!-- /tlbx:handoff -->';

interface ParsedHarnessHandoffMarker {
  fromProvider?: string;
  fromModel?: string | null;
  toProvider?: string;
  toModel?: string | null;
  mode?: string;
  turns?: number;
  skippedTools?: number;
  changedFiles?: number;
}

function formatHandoffSide(provider?: string, model?: string | null): string {
  const p = (provider ?? '').trim();
  const m = (model ?? '').trim();
  if (!p && !m) return '?';
  return m ? `${p} (${m})` : p;
}

function buildHandoffMeta(parsed: ParsedHarnessHandoffMarker): string {
  const parts: string[] = [];
  if (typeof parsed.turns === 'number' && parsed.turns > 0) {
    parts.push(`${parsed.turns} turns`);
  }
  if (typeof parsed.skippedTools === 'number' && parsed.skippedTools > 0) {
    parts.push(`${parsed.skippedTools} tools omitted`);
  }
  if (typeof parsed.changedFiles === 'number' && parsed.changedFiles > 0) {
    parts.push(`${parsed.changedFiles} files`);
  }
  return parts.join(' · ');
}

function parseHandoffMarker(jsonRaw: string): ParsedHarnessHandoffMarker | null {
  try {
    return JSON.parse(jsonRaw) as ParsedHarnessHandoffMarker;
  } catch {
    return null;
  }
}

export function splitHarnessHandoffEntry(
  entry: AppServerControlHistoryEntry,
): AppServerControlHistoryEntry[] {
  if (entry.kind !== 'user' || !entry.body.includes(HANDOFF_MARKER_START)) {
    return [entry];
  }

  const startIdx = entry.body.indexOf(HANDOFF_MARKER_START);
  const jsonEndIdx = entry.body.indexOf(HANDOFF_MARKER_START_END, startIdx);
  const blockEndIdx = entry.body.indexOf(HANDOFF_MARKER_END, jsonEndIdx);
  if (startIdx < 0 || jsonEndIdx < 0 || blockEndIdx < 0) {
    return [entry];
  }

  const parsed = parseHandoffMarker(
    entry.body.slice(startIdx + HANDOFF_MARKER_START.length, jsonEndIdx).trim(),
  );
  if (!parsed) {
    return [entry];
  }

  const handoffContent = entry.body
    .slice(jsonEndIdx + HANDOFF_MARKER_START_END.length, blockEndIdx)
    .trim();
  const cleanedUserBody = (
    entry.body.slice(0, startIdx) + entry.body.slice(blockEndIdx + HANDOFF_MARKER_END.length)
  ).trim();

  const dividerEntry: AppServerControlHistoryEntry = {
    ...entry,
    id: `${entry.id}:harness-handoff`,
    order: entry.order - 0.5,
    kind: 'notice',
    sourceItemType: 'harness_handoff',
    title: `${formatHandoffSide(parsed.fromProvider, parsed.fromModel)} → ${formatHandoffSide(parsed.toProvider, parsed.toModel)}`,
    meta: buildHandoffMeta(parsed),
    body: handoffContent,
    attachments: [],
    fileMentions: [],
    imagePreviews: [],
    toolPresentation: null,
  };

  if (!cleanedUserBody && (entry.attachments?.length ?? 0) === 0) {
    return [dividerEntry];
  }

  return [dividerEntry, { ...entry, body: cleanedUserBody }];
}

export function createHarnessHandoffElement(entry: AppServerControlHistoryEntry): HTMLElement {
  const details = document.createElement('details');
  details.className = 'agent-history-handoff-disclosure';
  const summary = document.createElement('summary');
  summary.className = 'agent-history-handoff-summary';

  const lineLeft = document.createElement('span');
  lineLeft.className = 'agent-history-handoff-line';
  const pill = document.createElement('span');
  pill.className = 'agent-history-handoff-pill';

  const titleSpan = document.createElement('span');
  titleSpan.className = 'agent-history-handoff-title';
  titleSpan.textContent = entry.title;
  pill.appendChild(titleSpan);

  if (entry.meta) {
    const metaSpan = document.createElement('span');
    metaSpan.className = 'agent-history-handoff-meta';
    metaSpan.textContent = entry.meta;
    pill.appendChild(metaSpan);
  }

  const lineRight = document.createElement('span');
  lineRight.className = 'agent-history-handoff-line';
  summary.append(lineLeft, pill, lineRight);
  details.appendChild(summary);

  if (entry.body) {
    const pre = document.createElement('pre');
    pre.className = 'agent-history-handoff-body';
    pre.textContent = entry.body;
    details.appendChild(pre);
  }

  return details;
}
