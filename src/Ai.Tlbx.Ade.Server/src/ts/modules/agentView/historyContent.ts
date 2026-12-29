import { t } from '../i18n';
import { hasMcpParameters, isFileChangeHistoryEntry, isHistoryError } from './historyVisibility';
import {
  COLLAPSIBLE_HISTORY_BODY_MIN_CHARS,
  COLLAPSIBLE_HISTORY_BODY_MIN_LINES,
  COLLAPSIBLE_HISTORY_BODY_PREVIEW_CHARS,
  MAX_TOOL_CALL_OUTPUT_LINES,
  MAX_VISIBLE_DIFF_LINES,
} from './historyConstants';
import type {
  DiffRenderLine,
  HistoryBodyPresentation,
  HistoryKind,
  AppServerControlHistoryEntry,
} from './types';

function appServerControlText(key: string, fallback: string): string {
  const translated = t(key);
  if (!translated || translated === key) {
    return fallback;
  }

  return translated;
}

function appServerControlFormat(
  key: string,
  fallback: string,
  replacements: Record<string, string | number>,
): string {
  return Object.entries(replacements).reduce(
    (text, [name, value]) => text.split(`{${name}}`).join(String(value)),
    appServerControlText(key, fallback),
  );
}

function normalizeComparableHistoryText(value: string | null | undefined): string {
  return (value ?? '').trim().toLowerCase().replace(/\s+/g, ' ');
}

export function normalizeHistoryItemType(value: string | null | undefined): string {
  return (value ?? '')
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '');
}

export function normalizeHistoryBodyLines(body: string | null | undefined): string[] {
  return (body ?? '').replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n');
}

function countHistoryBodyLines(body: string | null | undefined): number {
  const safe = body ?? '';
  return safe.trim() ? normalizeHistoryBodyLines(safe).length : 0;
}

function isMachineHistoryKind(kind: HistoryKind): boolean {
  return kind === 'tool' || kind === 'reasoning' || kind === 'plan' || kind === 'diff';
}

export function hasInlineCommandPresentation(
  entry: Pick<AppServerControlHistoryEntry, 'commandOutputTail' | 'commandText'>,
): boolean {
  return (entry.commandText?.trim() ?? '').length > 0 || (entry.commandOutputTail?.length ?? 0) > 0;
}

export function isCommandExecutionHistoryEntry(entry: AppServerControlHistoryEntry): boolean {
  const normalized = normalizeHistoryItemType(entry.sourceItemType);
  return (
    entry.kind === 'tool' &&
    (normalized === 'commandexecution' ||
      normalized === 'command' ||
      normalized === 'commandcall' ||
      normalized === 'commandrun')
  );
}

export function isCommandOutputHistoryEntry(entry: AppServerControlHistoryEntry): boolean {
  return (
    entry.kind === 'tool' &&
    normalizeComparableHistoryText(entry.title) === normalizeComparableHistoryText('Command output')
  );
}

function isToolCommandPresentationEntry(entry: AppServerControlHistoryEntry): boolean {
  return (
    entry.kind === 'tool' &&
    (hasInlineCommandPresentation(entry) ||
      isCommandExecutionHistoryEntry(entry) ||
      isCommandOutputHistoryEntry(entry))
  );
}

function buildHistoryBodyPreview(body: string): string {
  const firstContentLine =
    body
      .replace(/\r\n/g, '\n')
      .replace(/\r/g, '\n')
      .split('\n')
      .map((line) => line.trim())
      .find((line) => line) ?? '';
  const singleLine = firstContentLine.replace(/\s+/g, ' ').trim();
  if (singleLine.length <= COLLAPSIBLE_HISTORY_BODY_PREVIEW_CHARS) {
    return singleLine;
  }

  return `${singleLine.slice(0, COLLAPSIBLE_HISTORY_BODY_PREVIEW_CHARS - 1)}…`;
}

export function extractCommandOutputTail(body: string): string[] {
  const lines = normalizeHistoryBodyLines(body)
    .map((line) => line.replace(/\s+$/g, ''))
    .filter(
      (line, index, array) =>
        line.length > 0 || array.slice(index + 1).some((next) => next.length > 0),
    );
  return lines.slice(Math.max(0, lines.length - MAX_TOOL_CALL_OUTPUT_LINES));
}

export function parseCommandOutputBody(
  body: string,
): { commandText: string; commandOutputTail: string[] } | null {
  const lines = normalizeHistoryBodyLines(body).map((line) => line.replace(/\s+$/g, ''));
  const firstContentIndex = lines.findIndex((line) => line.trim().length > 0);
  if (firstContentIndex < 0) {
    return null;
  }

  const commandText = lines[firstContentIndex]?.trim() ?? '';
  if (!commandText || isCommandOutputOmissionMarker(commandText)) {
    return null;
  }

  let outputStartIndex = firstContentIndex + 1;
  while (outputStartIndex < lines.length && lines[outputStartIndex]?.trim().length === 0) {
    outputStartIndex += 1;
  }

  const outputBody = lines.slice(outputStartIndex).join('\n');
  return {
    commandText,
    commandOutputTail: extractCommandOutputTail(outputBody),
  };
}

function isCommandOutputOmissionMarker(line: string): boolean {
  const normalized = line.trim().toLowerCase();
  return (
    normalized === '... earlier output omitted ...' ||
    /^\.\.\. \d+ earlier lines omitted \.\.\.$/.test(normalized) ||
    /^\.\.\. \d+ more lines omitted \.\.\.$/.test(normalized)
  );
}

export function usesMarkdownPresentation(entry: AppServerControlHistoryEntry): boolean {
  return (
    entry.kind === 'user' || entry.kind === 'assistant' || entry.sourceItemType === 'proposed_plan'
  );
}

function shouldCollapseHistoryBody(
  entry: AppServerControlHistoryEntry,
  mode: HistoryBodyPresentation['mode'],
  lineCount: number,
): boolean {
  return (
    !isHistoryError(entry) &&
    (mode === 'diff' ||
      (mode === 'monospace' &&
        !entry.live &&
        !entry.pending &&
        (lineCount >= COLLAPSIBLE_HISTORY_BODY_MIN_LINES ||
          entry.body.length >= COLLAPSIBLE_HISTORY_BODY_MIN_CHARS)))
  );
}
export function resolveHistoryBodyPresentation(
  entry: AppServerControlHistoryEntry,
): HistoryBodyPresentation {
  if (usesMarkdownPresentation(entry)) {
    return {
      mode: 'markdown',
      collapsedByDefault: false,
      lineCount: countHistoryBodyLines(entry.body),
      preview: '',
    };
  }

  if (entry.kind === 'tool' && entry.toolPresentation) {
    const evidenceLines = countHistoryBodyLines(entry.toolPresentation.evidence ?? '');
    return {
      mode: 'tool',
      collapsedByDefault:
        !!entry.toolPresentation.mcp ||
        entry.toolPresentation.category === 'command' ||
        (isFileChangeHistoryEntry(entry) && !isHistoryError(entry)),
      lineCount: Math.max(1, evidenceLines + 1),
      preview: '',
    };
  }

  if (isToolCommandPresentationEntry(entry)) {
    return {
      mode: 'command',
      collapsedByDefault: true,
      lineCount: 1 + (entry.commandOutputTail?.length ?? 0),
      preview: '',
    };
  }

  const mode =
    entry.kind === 'diff' ? 'diff' : isMachineHistoryKind(entry.kind) ? 'monospace' : 'plain';
  const lineCount = countHistoryBodyLines(entry.body);
  const collapsedByDefault = shouldCollapseHistoryBody(entry, mode, lineCount);

  return {
    mode,
    collapsedByDefault,
    lineCount,
    preview: collapsedByDefault && mode !== 'diff' ? buildHistoryBodyPreview(entry.body) : '',
  };
}

interface ParsedDiffSection {
  oldPath: string;
  newPath: string;
  lines: string[];
  lineState: DiffLineState;
}

interface DiffLineState {
  oldLineNumber: number | null;
  newLineNumber: number | null;
}

function createParsedDiffSection(): ParsedDiffSection {
  return {
    oldPath: '',
    newPath: '',
    lines: [],
    lineState: {
      oldLineNumber: null,
      newLineNumber: null,
    },
  };
}

function isDiffMetadataLine(line: string): boolean {
  return (
    line.startsWith('index ') ||
    line.startsWith('new file mode ') ||
    line.startsWith('deleted file mode ') ||
    line.startsWith('old mode ') ||
    line.startsWith('new mode ') ||
    line.startsWith('similarity index ') ||
    line.startsWith('rename from ') ||
    line.startsWith('rename to ') ||
    line.startsWith('copy from ') ||
    line.startsWith('copy to ')
  );
}

function isDiffBinaryLine(line: string): boolean {
  return (
    line.startsWith('Binary files ') ||
    line.startsWith('GIT binary patch') ||
    line.startsWith('literal ') ||
    line.startsWith('delta ')
  );
}

function resolveDiffLineClassName(line: string): string {
  if (line.startsWith('+++') || line.startsWith('---') || line.startsWith('diff --git')) {
    return 'agent-history-diff-line-header';
  }

  if (line.startsWith('@@')) {
    return 'agent-history-diff-line-hunk';
  }

  if (line.startsWith('+')) {
    return 'agent-history-diff-line-add';
  }

  if (line.startsWith('-')) {
    return 'agent-history-diff-line-delete';
  }

  return 'agent-history-diff-line-context';
}

function parseDiffSections(lines: readonly string[]): ParsedDiffSection[] {
  const sections: ParsedDiffSection[] = [];
  let current: ParsedDiffSection | null = null;
  let seenHunk = false;

  const ensureCurrent = (): ParsedDiffSection => {
    if (current) {
      return current;
    }

    current = createParsedDiffSection();
    sections.push(current);
    return current;
  };

  for (const line of lines) {
    if (line.startsWith('diff --git ')) {
      current = createParsedDiffSection();
      current.oldPath = extractDiffGitPath(line, 'a/');
      current.newPath = extractDiffGitPath(line, 'b/');
      sections.push(current);
      seenHunk = false;
      continue;
    }

    const section = ensureCurrent();
    if (line.startsWith('--- ')) {
      section.oldPath = normalizeDiffPath(line.slice(4));
      continue;
    }

    if (line.startsWith('+++ ')) {
      section.newPath = normalizeDiffPath(line.slice(4));
      continue;
    }

    if (isDiffMetadataLine(line)) {
      continue;
    }

    if (line.startsWith('@@')) {
      seenHunk = true;
      section.lines.push(line);
      continue;
    }

    if (isDiffBinaryLine(line)) {
      section.lines.push(line);
      continue;
    }

    if (!seenHunk && !section.lines.length) {
      continue;
    }

    section.lines.push(line);
  }

  return sections;
}

export interface HistoryChangedFile {
  path: string;
  diff: string;
  added?: number;
  removed?: number;
}

export function countDiffLineStats(diff: string): { added: number; removed: number } | null {
  if (!diff) return null;
  let added = 0;
  let removed = 0;
  for (const line of diff.replace(/\r\n/g, '\n').split('\n')) {
    if (line.startsWith('+') && !line.startsWith('+++')) added += 1;
    else if (line.startsWith('-') && !line.startsWith('---')) removed += 1;
  }
  return added > 0 || removed > 0 ? { added, removed } : null;
}

interface DiffLineCounts {
  added: number;
  removed: number;
}

function extractInlineEditDiffCounts(
  text: string,
  sessionCwd?: string | null,
): {
  byPath: Map<string, DiffLineCounts>;
  fallback: DiffLineCounts | null;
} {
  const byPath = new Map<string, { added: number; removed: number }>();
  if (!text) return { byPath, fallback: null };
  const addCount = (key: string, added: number, removed: number) => {
    const prev = byPath.get(key);
    byPath.set(key, { added: (prev?.added ?? 0) + added, removed: (prev?.removed ?? 0) + removed });
  };
  const withPath = /in\s+(.+?)\s+starting at line\s+\d+\s+\(\+(\d+)\/-(\d+)\s+lines?\)/gi;
  let match: RegExpExecArray | null;
  while ((match = withPath.exec(text)) !== null) {
    const rawPath = (match[1] ?? '').trim();
    const absolute = resolveDisplayDiffPath(rawPath, sessionCwd);
    if (!absolute) continue;
    const key = /^[a-z]:/i.test(absolute) ? absolute.replace(/\\/g, '/').toLowerCase() : absolute;
    addCount(key, Number(match[2] ?? 0), Number(match[3] ?? 0));
  }
  if (byPath.size > 0) return { byPath, fallback: null };
  const generic = /\(\+(\d+)\/-(\d+)\s+lines?\)/gi;
  let totalAdded = 0;
  let totalRemoved = 0;
  let found = false;
  while ((match = generic.exec(text)) !== null) {
    found = true;
    totalAdded += Number(match[1] ?? 0);
    totalRemoved += Number(match[2] ?? 0);
  }
  return { byPath, fallback: found ? { added: totalAdded, removed: totalRemoved } : null };
}

function extractToolNameFilePath(toolName: string | null | undefined): string {
  const trimmed = (toolName ?? '').trim();
  if (!trimmed) return '';
  const prefixed = trimmed.match(/^(?:File|Edit|Write|Create|Delete|Update)\s+(.+)$/i);
  const candidate = (prefixed?.[1] ?? '').trim();
  if (!candidate || !/[\\/]/.test(candidate)) return '';
  return candidate;
}

function changedFileKey(absolutePath: string): string {
  return /^[a-z]:/i.test(absolutePath)
    ? absolutePath.replace(/\\/g, '/').toLowerCase()
    : absolutePath;
}

function mergeChangedFile(
  previous: HistoryChangedFile | undefined,
  absolutePath: string,
  diff: string,
  stats?: DiffLineCounts | null,
): HistoryChangedFile {
  const nextEntry: HistoryChangedFile = {
    path: absolutePath,
    diff: diff || previous?.diff || '',
  };
  if (stats) {
    nextEntry.added = (previous?.added ?? 0) + stats.added;
    nextEntry.removed = (previous?.removed ?? 0) + stats.removed;
  } else {
    if (previous?.added !== undefined) nextEntry.added = previous.added;
    if (previous?.removed !== undefined) nextEntry.removed = previous.removed;
  }
  return nextEntry;
}

function applyInlineDiffStats(
  files: Map<string, HistoryChangedFile>,
  entry: AppServerControlHistoryEntry,
  sessionCwd?: string | null,
): void {
  const summaryText = [
    entry.body,
    entry.toolPresentation?.outcome ?? '',
    entry.toolPresentation?.evidence ?? '',
  ]
    .filter(Boolean)
    .join('\n');
  const inlineStats = extractInlineEditDiffCounts(summaryText, sessionCwd);
  for (const [key, counts] of inlineStats.byPath) {
    const existing = files.get(key);
    if (existing && existing.added === undefined && existing.removed === undefined) {
      existing.added = counts.added;
      existing.removed = counts.removed;
    }
  }
  if (inlineStats.fallback && files.size === 1) {
    const only = [...files.values()][0];
    if (only && only.added === undefined && only.removed === undefined) {
      only.added = inlineStats.fallback.added;
      only.removed = inlineStats.fallback.removed;
    }
  }
}

export function getHistoryChangedFiles(
  entry: AppServerControlHistoryEntry,
  sessionCwd?: string | null,
): HistoryChangedFile[] {
  const files = new Map<string, HistoryChangedFile>();
  const add = (path: string, diff = '', stats?: DiffLineCounts | null) => {
    if (/[\\/]$/.test(path.trim())) return;
    const absolute = resolveDisplayDiffPath(path, sessionCwd);
    if (!absolute || absolute === '/dev/null') return;
    const key = changedFileKey(absolute);
    files.set(key, mergeChangedFile(files.get(key), absolute, diff, stats));
  };
  for (const section of parseDiffSections(entry.body.replace(/\r\n/g, '\n').split('\n'))) {
    const path =
      section.newPath && section.newPath !== '/dev/null' ? section.newPath : section.oldPath;
    if (!path) continue;
    const diffText = section.lines.length
      ? `--- ${section.oldPath}\n+++ ${section.newPath}\n${section.lines.join('\n')}`
      : '';
    add(path, diffText, countDiffLineStats(diffText));
  }
  for (const path of entry.toolPresentation?.paths ?? []) add(path);
  if (entry.toolPresentation?.category === 'edit') {
    const toolPath = extractToolNameFilePath(entry.toolPresentation.toolName);
    if (toolPath) add(toolPath);
  }
  applyInlineDiffStats(files, entry, sessionCwd);
  // Inline mentions describe text, including paths inside added/removed source.
  // Only patch headers and structured change paths establish a changed file.
  return [...files.values()];
}

function buildDiffSections(lines: readonly string[], sessionCwd?: string | null): DiffRenderLine[] {
  const sections = parseDiffSections(lines);
  const rendered: DiffRenderLine[] = [];
  for (const section of sections) {
    if (section.lines.length === 0) {
      continue;
    }

    const sectionHeader = formatDiffSectionHeader(section.oldPath, section.newPath, sessionCwd);
    if (sectionHeader) {
      rendered.push({
        text: sectionHeader,
        className: 'agent-history-diff-line-file',
      });
    }

    for (const line of section.lines) {
      rendered.push(...buildRenderedDiffChunk(section, line));
    }
  }

  return rendered;
}

function buildFallbackDiffLines(lines: readonly string[]): DiffRenderLine[] {
  const trimmedLines = lines.filter(
    (line) =>
      line.trim().length > 0 &&
      !line.startsWith('diff --git ') &&
      !line.startsWith('index ') &&
      !line.startsWith('new file mode ') &&
      !line.startsWith('deleted file mode ') &&
      !line.startsWith('old mode ') &&
      !line.startsWith('new mode '),
  );
  const source = trimmedLines.length > 0 ? trimmedLines : lines;
  return source.map((line) => ({
    text: line || ' ',
    className: resolveDiffLineClassName(line),
  }));
}

function buildRenderedDiffChunk(section: ParsedDiffSection, line: string): DiffRenderLine[] {
  const state = section.lineState;

  if (line.startsWith('@@')) {
    applyDiffHunkHeader(state, line);
    return [createPlainDiffRenderLine(line)];
  }

  if (state.oldLineNumber === null && state.newLineNumber === null) {
    return [createPlainDiffRenderLine(line || ' ')];
  }

  if (line.startsWith('+')) {
    return [createAddedDiffRenderLine(line, state)];
  }

  if (line.startsWith('-')) {
    return [createRemovedDiffRenderLine(line, state)];
  }

  if (line.startsWith('\\')) {
    return [createPlainDiffRenderLine(line)];
  }

  return [createContextDiffRenderLine(line || ' ', state)];
}

function createPlainDiffRenderLine(text: string): DiffRenderLine {
  return {
    text,
    className: resolveDiffLineClassName(text),
  };
}

function createAddedDiffRenderLine(line: string, state: DiffLineState): DiffRenderLine {
  const rendered = createDiffRenderLine(
    line,
    resolveDiffLineClassName(line),
    undefined,
    state.newLineNumber ?? undefined,
  );
  if (state.newLineNumber !== null) {
    state.newLineNumber += 1;
  }
  return rendered;
}

function createRemovedDiffRenderLine(line: string, state: DiffLineState): DiffRenderLine {
  const rendered = createDiffRenderLine(
    line,
    resolveDiffLineClassName(line),
    state.oldLineNumber ?? undefined,
  );
  if (state.oldLineNumber !== null) {
    state.oldLineNumber += 1;
  }
  return rendered;
}

function createContextDiffRenderLine(line: string, state: DiffLineState): DiffRenderLine {
  const rendered = createDiffRenderLine(
    line,
    resolveDiffLineClassName(line),
    state.oldLineNumber ?? undefined,
    state.newLineNumber ?? undefined,
  );
  if (state.newLineNumber !== null) {
    state.newLineNumber += 1;
  }
  if (state.oldLineNumber !== null) {
    state.oldLineNumber += 1;
  }
  return rendered;
}

function applyDiffHunkHeader(state: DiffLineState, line: string): void {
  const match = line.match(/^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@/);
  if (!match) {
    state.oldLineNumber = null;
    state.newLineNumber = null;
    return;
  }

  state.oldLineNumber = Number.parseInt(match[1] || '0', 10);
  state.newLineNumber = Number.parseInt(match[2] || '0', 10);
}

function createDiffRenderLine(
  text: string,
  className: string,
  oldLineNumber?: number,
  newLineNumber?: number,
): DiffRenderLine {
  const line: DiffRenderLine = {
    text,
    className,
  };
  if (typeof oldLineNumber === 'number') {
    line.oldLineNumber = oldLineNumber;
  }

  if (typeof newLineNumber === 'number') {
    line.newLineNumber = newLineNumber;
  }

  return line;
}

function extractDiffGitPath(line: string, prefix: 'a/' | 'b/'): string {
  const match = line.match(/^diff --git a\/(.+?) b\/(.+)$/);
  if (!match) {
    return '';
  }

  return normalizeDiffPath(prefix === 'a/' ? `a/${match[1]}` : `b/${match[2]}`);
}

function normalizeDiffPath(value: string): string {
  const trimmed = value.trim();
  if (!trimmed) {
    return '';
  }

  if (trimmed === '/dev/null') {
    return trimmed;
  }

  return trimmed.replace(/^["']|["']$/g, '').replace(/^[ab]\//, '');
}

function formatDiffSectionHeader(
  oldPath: string,
  newPath: string,
  sessionCwd?: string | null,
): string {
  const normalizedOld = normalizeDiffPath(oldPath);
  const normalizedNew = normalizeDiffPath(newPath);
  const preferredPath =
    normalizedNew && normalizedNew !== '/dev/null' ? normalizedNew : normalizedOld;
  const displayPath = resolveDisplayDiffPath(preferredPath, sessionCwd);
  if (!normalizedOld && !normalizedNew) {
    return '';
  }

  if (normalizedOld === '/dev/null') {
    return displayPath ? `Edited ${displayPath}` : '';
  }

  if (normalizedNew === '/dev/null') {
    return appServerControlFormat('appServerControl.diff.deletedFile', 'Edited {path} (deleted)', {
      path: resolveDisplayDiffPath(normalizedOld, sessionCwd),
    });
  }

  if (!normalizedOld || normalizedOld === normalizedNew) {
    return displayPath ? `Edited ${displayPath}` : '';
  }

  return appServerControlFormat('appServerControl.diff.renamedFile', 'Edited {to} (from {from})', {
    from: resolveDisplayDiffPath(normalizedOld, sessionCwd),
    to: resolveDisplayDiffPath(normalizedNew, sessionCwd),
  });
}

function resolveDisplayDiffPath(path: string, sessionCwd?: string | null): string {
  const normalizedPath = normalizeDiffPath(path);
  if (!normalizedPath || normalizedPath === '/dev/null') {
    return normalizedPath;
  }

  const posixWinMatch = normalizedPath.match(/^\/([A-Za-z]:[\\/].*)$/);
  if (posixWinMatch?.[1]) {
    return posixWinMatch[1].replace(/\//g, '\\');
  }

  if (/^[A-Za-z]:[\\/]/.test(normalizedPath)) {
    return normalizedPath.replace(/\//g, '\\');
  }

  if (normalizedPath.startsWith('/') || normalizedPath.startsWith('\\\\')) {
    return normalizedPath;
  }

  const cwd = (sessionCwd ?? '').trim();
  if (!cwd) {
    return normalizedPath;
  }

  const separator = cwd.startsWith('/') ? '/' : '\\';
  return `${cwd.replace(/[\\/]+$/g, '')}${separator}${normalizedPath.replace(/[\\/]/g, separator)}`;
}

export function buildRenderedDiffLines(
  bodyText: string,
  sessionCwd?: string | null,
): DiffRenderLine[] {
  const normalizedLines = normalizeHistoryBodyLines(bodyText);
  if (normalizedLines.length === 0) {
    return [];
  }

  const rendered = buildDiffSections(normalizedLines, sessionCwd);
  const lines = rendered.length > 0 ? rendered : buildFallbackDiffLines(normalizedLines);
  if (lines.length <= MAX_VISIBLE_DIFF_LINES) {
    return lines;
  }

  return [
    ...lines.slice(0, MAX_VISIBLE_DIFF_LINES),
    {
      text: appServerControlFormat(
        'appServerControl.diff.omittedLines',
        '... {count} more diff lines omitted ...',
        {
          count: lines.length - MAX_VISIBLE_DIFF_LINES,
        },
      ),
      className: 'agent-history-diff-line-ellipsis',
    },
  ];
}

function usesCompactHistoryChrome(kind: HistoryKind): boolean {
  return (
    kind === 'tool' ||
    kind === 'reasoning' ||
    kind === 'plan' ||
    kind === 'diff' ||
    kind === 'request' ||
    kind === 'system' ||
    kind === 'notice'
  );
}

function resolveHistoryHorizontalChrome(kind: HistoryKind): number {
  if (kind === 'user') {
    return 72;
  }

  return usesCompactHistoryChrome(kind) ? 56 : 28;
}

function resolveHistoryAverageCharWidth(kind: HistoryKind): number {
  return usesCompactHistoryChrome(kind) ? 7.4 : 8.1;
}

function estimateWrappedTextLines(body: string | null | undefined, charsPerLine: number): number {
  return Math.max(
    1,
    (body ?? '')
      .split('\n')
      .reduce(
        (sum, line) => sum + Math.max(1, Math.ceil(Math.max(1, line.length) / charsPerLine)),
        0,
      ),
  );
}

function resolveHistoryEntryBaseHeight(kind: HistoryKind): number {
  switch (kind) {
    case 'tool':
    case 'reasoning':
    case 'diff':
    case 'plan':
      return 84;
    case 'request':
      return 108;
    case 'user':
      return 68;
    case 'assistant':
      return 52;
    case 'system':
    case 'notice':
    default:
      return 64;
  }
}

function estimateMcpHistoryHeight(entry: AppServerControlHistoryEntry): number {
  return hasMcpParameters(entry.toolPresentation?.mcp?.parameters) ? 56 : 36;
}

function estimateFileChangeHistoryHeight(
  entry: AppServerControlHistoryEntry,
  charsPerLine: number,
): number {
  const files = getHistoryChangedFiles(entry);
  const fileLines = files.reduce(
    (count, file) => count + Math.max(1, Math.ceil(file.path.length / charsPerLine)),
    0,
  );
  const errorLines = isHistoryError(entry)
    ? estimateWrappedTextLines(entry.toolPresentation?.evidence || entry.body, charsPerLine)
    : 0;
  // Only filenames occupy the timeline; diff hunks are mounted in the viewer on click.
  return 17 + Math.max(1, fileLines) * 20 + Math.min(420, errorLines * 18);
}

function estimateHistoryImageHeight(entry: AppServerControlHistoryEntry): number {
  const imageAttachmentCount = (entry.attachments ?? []).filter(
    (attachment) =>
      attachment.kind.toLowerCase() === 'image' ||
      (attachment.mimeType ?? '').toLowerCase().startsWith('image/') ||
      /\.(png|jpe?g|gif|bmp|webp|svg|tiff?|heic|heif|avif)$/i.test(attachment.path),
  ).length;
  const imageCount = Math.max(imageAttachmentCount, entry.imagePreviews?.length ?? 0);
  return imageCount > 0 ? Math.min(540, Math.ceil(imageCount / 2) * 188) : 0;
}

function estimateProseBodyHeight(body: string | null | undefined, charsPerLine: number): number {
  const normalized = (body ?? '').replace(/\r\n/g, '\n');
  if (!normalized) {
    return 26;
  }

  let height = 0;
  let inCodeFence = false;
  for (const rawLine of normalized.split('\n')) {
    const trimmed = rawLine.trim();
    if (trimmed.startsWith('```')) {
      inCodeFence = !inCodeFence;
      height += inCodeFence ? 20 : 16;
      continue;
    }
    if (trimmed.length === 0) {
      height += 12;
      continue;
    }

    const lineChars = inCodeFence ? Math.max(18, Math.floor(charsPerLine * 0.9)) : charsPerLine;
    const wrapped = Math.max(1, Math.ceil(rawLine.length / lineChars));
    if (inCodeFence) {
      height += wrapped * 20;
    } else if (/^#{1,6}\s/.test(trimmed)) {
      height += wrapped * 30 + 12;
    } else if (/^(?:[-*+]|\d+\.)\s/.test(trimmed)) {
      height += wrapped * 26 + 4;
    } else {
      height += wrapped * 26;
    }
  }

  return Math.max(26, Math.min(6000, Math.round(height)));
}

function estimateHistoryBodyHeight(
  entry: AppServerControlHistoryEntry,
  charsPerLine: number,
): number {
  const presentation = resolveHistoryBodyPresentation(entry);
  if (presentation.mode === 'command') {
    return 24 + Math.min(MAX_TOOL_CALL_OUTPUT_LINES, entry.commandOutputTail?.length ?? 0) * 15;
  }
  if (presentation.collapsedByDefault) {
    return 40;
  }
  if (entry.kind === 'user' || entry.kind === 'assistant') {
    return estimateProseBodyHeight(entry.body, charsPerLine);
  }
  const textLines =
    entry.kind === 'diff'
      ? Math.max(1, buildRenderedDiffLines(entry.body).length)
      : estimateWrappedTextLines(entry.body, charsPerLine);
  return Math.min(420, 18 * textLines);
}

export function estimateHistoryEntryHeight(
  entry: AppServerControlHistoryEntry,
  viewportWidth = 960,
): number {
  if (entry.toolActivityCount != null) return 36;
  if (entry.toolPresentation?.mcp) return estimateMcpHistoryHeight(entry);
  if (entry.busyIndicator) {
    return 52;
  }

  const effectiveWidth = Math.max(220, Math.min(viewportWidth, 960));
  const horizontalChrome = resolveHistoryHorizontalChrome(entry.kind);
  const contentWidth = Math.max(140, effectiveWidth - horizontalChrome);
  const avgCharWidthPx = resolveHistoryAverageCharWidth(entry.kind);
  const charsPerLine = Math.max(18, Math.floor(contentWidth / avgCharWidthPx));
  if (isFileChangeHistoryEntry(entry)) {
    return estimateFileChangeHistoryHeight(entry, charsPerLine);
  }
  const presentation = resolveHistoryBodyPresentation(entry);
  if (presentation.collapsedByDefault && entry.kind === 'tool') {
    return 40;
  }

  return (
    resolveHistoryEntryBaseHeight(entry.kind) +
    estimateHistoryBodyHeight(entry, charsPerLine) +
    estimateHistoryImageHeight(entry)
  );
}
