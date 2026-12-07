export interface LauncherBrowserDefaults {
  path: string;
  homePath: string;
  startPath: string;
}

export interface LauncherBrowserPathState<TEntry> {
  homePath: string;
  startPath: string;
  currentPath: string;
  pathDraft: string;
  pathDirty: boolean;
  pathHistory: string[];
  parentPath: string | null;
  entries: TEntry[];
}

/**
 * Applies the asynchronously resolved home/start defaults and returns the directory to load.
 * A path the user typed or navigated to after opening wins over both the opening preset
 * (`requestedPath`) and the late home/start default.
 */
export function applyLauncherBrowserDefaults<TEntry>(
  state: LauncherBrowserPathState<TEntry>,
  defaults: LauncherBrowserDefaults,
  requestedPath?: string | null,
): string {
  const homePath = defaults.homePath || defaults.path;
  const startPath = defaults.startPath || homePath;
  state.homePath = homePath;
  state.startPath = startPath;
  if (state.pathDirty) return state.pathDraft.trim();
  state.currentPath = startPath;
  state.pathDraft = startPath;
  state.pathHistory = [];
  state.parentPath = null;
  state.entries = [];

  return requestedPath?.trim() || startPath;
}

export interface LauncherPathCommitContext {
  getPathDraft: () => string;
  getCurrentPath: () => string;
  getTargetId: () => string;
  loadDirectory: (path: string) => Promise<boolean>;
  setError: (message: string) => void;
}

/**
 * Validates the typed path before a create/resume action uses it. Returns null when the path is
 * missing or unreachable, the target changed, or the user kept typing while it was validated.
 */
export async function commitLauncherPathForAction(
  context: LauncherPathCommitContext,
  requiredMessage: string,
): Promise<string | null> {
  const targetId = context.getTargetId();
  const candidatePath = context.getPathDraft().trim();
  if (!candidatePath) {
    context.setError(requiredMessage);
    return null;
  }

  if (candidatePath !== context.getCurrentPath() && !(await context.loadDirectory(candidatePath))) {
    return null;
  }

  const committedPath = context.getCurrentPath();
  return context.getTargetId() === targetId && context.getPathDraft().trim() === committedPath
    ? committedPath
    : null;
}

export function resolveLauncherProviderChoice(current: string, selectedValue: string): string {
  return selectedValue.trim() ? selectedValue : current;
}

export interface LauncherBreadcrumbSegment {
  label: string;
  fullPath: string;
}

/**
 * Splits a Windows, UNC, or POSIX directory path into clickable breadcrumb segments.
 */
export function parsePathBreadcrumbs(rawPath: string): LauncherBreadcrumbSegment[] {
  const trimmed = rawPath.trim();
  if (!trimmed) {
    return [];
  }

  // UNC path: \\server\share\dir
  if (trimmed.startsWith('\\\\')) {
    const parts = trimmed.slice(2).split('\\').filter(Boolean);
    if (parts.length < 2) {
      return [{ label: trimmed, fullPath: trimmed }];
    }
    const shareRoot = `\\\\${parts[0]}\\${parts[1]}`;
    const segments: LauncherBreadcrumbSegment[] = [{ label: shareRoot, fullPath: shareRoot }];
    let acc = shareRoot;
    for (let i = 2; i < parts.length; i += 1) {
      const part = parts[i];
      if (!part) continue;
      acc = `${acc}\\${part}`;
      segments.push({ label: part, fullPath: acc });
    }
    return segments;
  }

  // Windows drive path: C:\repos\tlbx-1 or C:
  const driveMatch = trimmed.match(/^([A-Za-z]:)(?:[\\/](.*))?$/);
  if (driveMatch?.[1]) {
    const drive = driveMatch[1].toUpperCase();
    const driveRoot = `${drive}\\`;
    const rest = (driveMatch[2] ?? '').split(/[\\/]+/).filter(Boolean);
    const segments: LauncherBreadcrumbSegment[] = [{ label: drive, fullPath: driveRoot }];
    let acc = drive;
    for (const part of rest) {
      acc = `${acc}\\${part}`;
      segments.push({ label: part, fullPath: acc });
    }
    return segments;
  }

  // POSIX path: /home/user/repos
  if (trimmed.startsWith('/')) {
    const parts = trimmed.split('/').filter(Boolean);
    const segments: LauncherBreadcrumbSegment[] = [{ label: '/', fullPath: '/' }];
    let acc = '';
    for (const part of parts) {
      acc = `${acc}/${part}`;
      segments.push({ label: part, fullPath: acc });
    }
    return segments;
  }

  return [{ label: trimmed, fullPath: trimmed }];
}

const KNOWN_TUI_COMMANDS: Record<string, string> = {
  codex: 'codex',
  claude: 'claude',
  antigravity: 'agy',
  grok: 'grok',
  opencode: 'opencode',
  gemini: 'gemini',
  copilot: 'copilot',
};

export function resolveTuiCommandForProfile(
  profile: string,
  command?: string | null,
): string | null {
  const normalized = profile.trim().toLowerCase();
  if (!normalized || normalized === 'terminal') {
    return null;
  }

  if (KNOWN_TUI_COMMANDS[normalized]) {
    return KNOWN_TUI_COMMANDS[normalized];
  }

  const firstToken = (command ?? '').trim().split(/\s+/)[0]?.trim();
  return firstToken || null;
}

export function normalizeLauncherPathKey(path: string): string {
  const trimmed = path.trim();
  if (!trimmed) {
    return '';
  }

  if (/^[A-Za-z]:[\\/]?$/.test(trimmed)) {
    return `${trimmed.charAt(0).toUpperCase()}:\\`;
  }

  if (trimmed === '/') {
    return '/';
  }

  const stripped = trimmed.replace(/[\\/]+$/, '');
  return /^[A-Za-z]:/.test(stripped) ? stripped.replace(/\//g, '\\').toLowerCase() : stripped;
}

export function getLauncherPathLeafName(path: string): string {
  const trimmed = path.trim().replace(/[\\/]+$/, '');
  if (!trimmed) {
    return path.trim();
  }
  if (/^[A-Za-z]:$/.test(trimmed)) {
    return `${trimmed.toUpperCase()}\\`;
  }
  const parts = trimmed.split(/[\\/]/).filter(Boolean);
  return parts[parts.length - 1] ?? trimmed;
}

export interface LauncherPlaceItem {
  label: string;
  path: string;
  kind: 'bookmark' | 'recent';
  providerHint?: string | null;
}

export interface BuildLauncherPlacesInput {
  bookmarks: ReadonlyArray<{ label: string; path: string; providerHint?: string | null }>;
  recentPaths: ReadonlyArray<{ path: string; label?: string | null; providerHint?: string | null }>;
  maxBookmarks?: number;
  maxRecent?: number;
}

function collectUniquePlaces(
  source: ReadonlyArray<{ path: string; label?: string | null; providerHint?: string | null }>,
  kind: 'bookmark' | 'recent',
  seen: Set<string>,
  limit: number,
): LauncherPlaceItem[] {
  const result: LauncherPlaceItem[] = [];
  for (const item of source) {
    const path = item.path.trim();
    const key = normalizeLauncherPathKey(path);
    if (!key || seen.has(key)) continue;
    seen.add(key);
    result.push({
      label: item.label?.trim() || getLauncherPathLeafName(path),
      path,
      kind,
      providerHint: item.providerHint ?? null,
    });
    if (result.length >= limit) break;
  }
  return result;
}

export function buildLauncherPlaces(input: BuildLauncherPlacesInput): {
  bookmarks: LauncherPlaceItem[];
  recent: LauncherPlaceItem[];
} {
  const seen = new Set<string>();
  const bookmarks = collectUniquePlaces(
    input.bookmarks,
    'bookmark',
    seen,
    input.maxBookmarks ?? 12,
  );
  const recent = collectUniquePlaces(input.recentPaths, 'recent', seen, input.maxRecent ?? 8);
  return { bookmarks, recent };
}

export function filterLauncherDirectoryEntries<T extends { name: string }>(
  entries: ReadonlyArray<T>,
  filterQuery: string,
): T[] {
  const query = filterQuery.trim().toLowerCase();
  if (!query) {
    return [...entries];
  }
  return entries.filter((entry) => entry.name.toLowerCase().includes(query));
}
