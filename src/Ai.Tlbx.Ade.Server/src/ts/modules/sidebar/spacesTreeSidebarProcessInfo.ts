import { t } from '../i18n';
import { getCachedGitReposForSession } from '../git';
import type { GitRepoBinding, GitStatusResponse } from '../git/types';
import { getForegroundInfo } from '../process';
import { isAgentSurfaceSession } from '../sessionSurface';

const GIT_MONITOR_ICON =
  '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.85" stroke-linecap="round" stroke-linejoin="round">' +
  '<circle cx="7" cy="6" r="1.75"></circle>' +
  '<circle cx="7" cy="18" r="1.75"></circle>' +
  '<circle cx="17" cy="12" r="1.75"></circle>' +
  '<path d="M8.75 6h3a4 4 0 0 1 4 4v2"></path>' +
  '<path d="M8.75 18h3a4 4 0 0 0 4-4v-2"></path>' +
  '</svg>';

export interface SpacesTreeSidebarSessionProcessEntry {
  id: string;
  session: {
    currentDirectory?: string | null;
    workspacePath?: string | null;
    shellType?: string | null;
    appServerControlOnly?: boolean | null;
    profileHint?: string | null;
    supervisor?: {
      profile?: string | null;
    } | null;
  };
}

interface ForegroundDisplayState {
  isAgent: boolean;
  cwd: string | null;
  commandLine: string | null;
  processName: string;
  displayName: string | null;
}

function formatShellProcessName(shellType: string | null | undefined): string {
  const trimmed = shellType?.trim();
  if (!trimmed) return 'pwsh';
  const lower = trimmed.toLowerCase();
  if (lower === 'shell') return 'pwsh';
  return lower;
}

function cleanTerminalToken(value: string | null | undefined): string | null {
  const trimmed = value?.trim();
  if (!trimmed || trimmed.toLowerCase() === 'shell') return null;
  return trimmed;
}

function getForegroundDisplay(entry: SpacesTreeSidebarSessionProcessEntry): ForegroundDisplayState {
  const isAgent = isAgentSurfaceSession(entry.session);
  const foreground = getForegroundInfo(entry.id);
  const cwd =
    foreground.cwd || entry.session.currentDirectory || entry.session.workspacePath || null;

  if (isAgent) {
    return {
      isAgent: true,
      cwd,
      commandLine: null,
      processName: '',
      displayName: null,
    };
  }

  return {
    isAgent: false,
    cwd,
    commandLine: cleanTerminalToken(foreground.commandLine),
    processName:
      cleanTerminalToken(foreground.name) ?? formatShellProcessName(entry.session.shellType),
    displayName: cleanTerminalToken(foreground.displayName),
  };
}

function normalizePathForCompare(path: string | null | undefined): string {
  if (!path) return '';
  const normalized = path.replace(/\\/g, '/').trim().replace(/\/+$/, '');
  return normalized.toLowerCase();
}

function partitionGitRepos(
  cwd: string | null,
  repos: GitRepoBinding[],
): { cwdRepo: GitRepoBinding | null; extraRepos: GitRepoBinding[] } {
  if (repos.length === 0) {
    return { cwdRepo: null, extraRepos: [] };
  }

  const normCwd = normalizePathForCompare(cwd);
  let cwdRepoIndex = -1;

  if (normCwd) {
    cwdRepoIndex = repos.findIndex((r) => normalizePathForCompare(r.repoRoot) === normCwd);
    if (cwdRepoIndex === -1) {
      cwdRepoIndex = repos.findIndex((r) => {
        const root = normalizePathForCompare(r.repoRoot);
        return root !== '' && normCwd.startsWith(`${root}/`);
      });
    }
  }
  if (cwdRepoIndex === -1) {
    cwdRepoIndex = repos.findIndex((r) => r.isPrimary);
  }

  if (cwdRepoIndex === -1) {
    return { cwdRepo: null, extraRepos: repos };
  }

  const cwdRepo = repos[cwdRepoIndex] ?? null;
  const extraRepos = repos.filter((_, idx) => idx !== cwdRepoIndex);
  return { cwdRepo, extraRepos };
}

function getForegroundSignature(entry: SpacesTreeSidebarSessionProcessEntry): string {
  const display = getForegroundDisplay(entry);
  return [
    display.isAgent ? 'agent' : 'tui',
    display.cwd ?? '',
    display.commandLine ?? '',
    display.processName,
    display.displayName ?? '',
    getExtraGitRepoSignature(entry.id),
  ].join('\u001f');
}

function getExtraGitRepoSignature(sessionId: string): string {
  return getCachedGitReposForSession(sessionId).map(getExtraGitRepoSignaturePart).join('\u001e');
}

function getExtraGitRepoSignaturePart(repo: GitRepoBinding): string {
  const statusParts = getExtraGitRepoStatusSignatureParts(repo.status ?? null);
  return [
    repo.repoRoot,
    repo.label,
    repo.role,
    repo.isPrimary ? 'primary' : 'extra',
    ...statusParts,
  ].join(':');
}

function getExtraGitRepoStatusSignatureParts(
  status: GitStatusResponse | null,
): Array<string | number> {
  if (!status) {
    return ['', 0, 0, 0, 0, 0, 0, 0, 0];
  }

  return [
    status.branch,
    status.totalAdditions,
    status.totalDeletions,
    status.ahead,
    status.behind,
    status.staged.length,
    status.modified.length,
    status.untracked.length,
    status.conflicted.length,
  ];
}

function createGitIconEl(): HTMLSpanElement {
  const icon = document.createElement('span');
  icon.className = 'session-extra-git-icon';
  icon.setAttribute('aria-hidden', 'true');
  icon.innerHTML = GIT_MONITOR_ICON;
  return icon;
}

function createInlineGitBranchEl(status: GitStatusResponse | null): HTMLSpanElement {
  const gitInline = document.createElement('span');
  gitInline.className = 'session-inline-git';

  const separator = document.createElement('span');
  separator.className = 'session-extra-git-separator';
  separator.textContent = '-';

  const branch = document.createElement('span');
  branch.className = 'session-extra-git-branch';
  branch.textContent = status?.branch || 'HEAD';

  gitInline.append(separator, branch);
  return gitInline;
}

function createCombinedRow(
  display: ForegroundDisplayState,
  cwdRepo: GitRepoBinding | null,
): HTMLElement {
  const row = document.createElement('div');
  row.className = 'session-foreground session-cwd-git-row';

  const status = cwdRepo?.status ?? null;
  const cmdDisplay = display.isAgent
    ? ''
    : display.displayName || display.commandLine || display.processName;

  const titleParts = [
    display.cwd,
    cmdDisplay ? (display.commandLine ?? display.processName) : null,
    cwdRepo ? buildExtraGitRepoTitle(cwdRepo, status) : null,
  ].filter((part): part is string => Boolean(part));
  row.title = titleParts.join('\n');

  if (cwdRepo) {
    row.appendChild(createGitIconEl());
  }

  if (display.cwd) {
    const cwdSpan = document.createElement('span');
    cwdSpan.className = 'fg-cwd';
    cwdSpan.textContent = display.cwd;
    row.appendChild(cwdSpan);
  }

  if (cmdDisplay) {
    if (display.cwd) {
      const separator = document.createElement('span');
      separator.className = 'fg-separator';
      separator.textContent = '>';
      row.appendChild(separator);
    }
    const processSpan = document.createElement('span');
    processSpan.className = 'fg-process';
    processSpan.textContent = cmdDisplay;
    row.appendChild(processSpan);
  }

  if (cwdRepo) {
    row.append(createInlineGitBranchEl(status), createGitStatsEl(status));
  }

  return row;
}

function createGitStatsEl(status: GitStatusResponse | null): HTMLSpanElement {
  const additions = document.createElement('span');
  additions.className = 'session-extra-git-stat-additions';
  additions.textContent = `+${status?.totalAdditions ?? 0}`;

  const deletions = document.createElement('span');
  deletions.className = 'session-extra-git-stat-deletions';
  deletions.textContent = `-${status?.totalDeletions ?? 0}`;

  const stats = document.createElement('span');
  stats.className = 'session-extra-git-stats';
  stats.append(additions, deletions);
  return stats;
}

export function syncSpacesTreeSidebarSessionProcessInfoElement(
  processInfo: HTMLElement,
  entry: SpacesTreeSidebarSessionProcessEntry,
): void {
  const signature = getForegroundSignature(entry);
  if (processInfo.dataset.foregroundSignature === signature) {
    return;
  }

  const display = getForegroundDisplay(entry);
  const repos = getCachedGitReposForSession(entry.id);
  const { cwdRepo, extraRepos } = partitionGitRepos(display.cwd, repos);

  const children: HTMLElement[] = [];
  if (display.cwd || !display.isAgent || cwdRepo) {
    children.push(createCombinedRow(display, cwdRepo));
  }
  children.push(...extraRepos.map(createExtraGitRepoLine));
  processInfo.dataset.foregroundSignature = signature;
  processInfo.replaceChildren(...children);
}

function createExtraGitRepoLine(repo: GitRepoBinding): HTMLElement {
  const status = repo.status ?? null;
  const line = document.createElement('div');
  line.className = 'session-extra-git';
  line.title = buildExtraGitRepoTitle(repo, status);

  const icon = document.createElement('span');
  icon.className = 'session-extra-git-icon';
  icon.setAttribute('aria-hidden', 'true');
  icon.innerHTML = GIT_MONITOR_ICON;

  const details = document.createElement('span');
  details.className = 'session-extra-git-details';

  const repoName = document.createElement('span');
  repoName.className = 'session-extra-git-repo';
  appendMiddleEllipsizedPath(repoName, getExtraGitRepoDisplayName(repo, status));

  const branchSeparator = document.createElement('span');
  branchSeparator.className = 'session-extra-git-separator';
  branchSeparator.textContent = '-';

  const branch = document.createElement('span');
  branch.className = 'session-extra-git-branch';
  branch.textContent = status?.branch || 'HEAD';

  details.append(repoName, branchSeparator, branch);
  line.append(icon, details, createGitStatsEl(status));
  return line;
}

function getExtraGitRepoDisplayName(
  repo: GitRepoBinding,
  status: GitStatusResponse | null,
): string {
  return repo.label || status?.label || getRepoNameFromRoot(repo.repoRoot) || repo.role || 'repo';
}

function buildExtraGitRepoTitle(repo: GitRepoBinding, status: GitStatusResponse | null): string {
  const repoName = getExtraGitRepoDisplayName(repo, status);
  const branch = status?.branch || 'HEAD';
  const sync =
    status && (status.ahead > 0 || status.behind > 0)
      ? `, ${t('git.aheadBehind')
          .replace('{ahead}', String(status.ahead))
          .replace('{behind}', String(status.behind))}`
      : '';
  return `${repoName} - ${branch} - +${status?.totalAdditions ?? 0} -${status?.totalDeletions ?? 0}${sync}\n${repo.repoRoot}`;
}

function getRepoNameFromRoot(repoRoot: string): string {
  const trimmed = repoRoot.replace(/[\\/]+$/, '');
  return trimmed.split(/[\\/]/).pop() ?? trimmed;
}

function appendMiddleEllipsizedPath(host: HTMLElement, path: string): void {
  const parts = splitPathForMiddleEllipsis(path);
  const root = document.createElement('span');
  root.className = 'session-extra-git-path-root';
  root.textContent = parts.root;

  const middle = document.createElement('span');
  middle.className = 'session-extra-git-path-middle';
  middle.textContent = parts.middle;

  const tail = document.createElement('span');
  tail.className = 'session-extra-git-path-tail';
  tail.textContent = parts.tail;

  host.append(root, middle, tail);
}

function splitPathForMiddleEllipsis(path: string): { root: string; middle: string; tail: string } {
  const trimmed = path.replace(/[\\/]+$/, '');
  const separator = trimmed.includes('\\') ? '\\' : '/';
  const rootMatch = /^[A-Za-z]:[\\/]/.exec(trimmed);
  let root = rootMatch ? trimmed.slice(0, rootMatch[0].length) : '';
  let rest = root ? trimmed.slice(root.length) : trimmed;

  if (!root && trimmed.startsWith('\\\\')) {
    const parts = trimmed.slice(2).split(/[\\/]/);
    if (parts.length >= 2) {
      root = `\\\\${parts[0]}\\${parts[1]}\\`;
      rest = parts.slice(2).join('\\');
    }
  } else if (!root && trimmed.startsWith('/')) {
    root = '/';
    rest = trimmed.slice(1);
  }

  const segments = rest.split(/[\\/]/).filter(Boolean);
  if (segments.length === 0) {
    return { root: '', middle: '', tail: trimmed };
  }

  const tail = segments[segments.length - 1] ?? trimmed;
  const middle = segments.length > 1 ? `${segments.slice(0, -1).join(separator)}${separator}` : '';
  return { root, middle, tail };
}

export function syncSpacesTreeSidebarSessionProcessInfo(
  host: HTMLElement,
  entries: SpacesTreeSidebarSessionProcessEntry[],
  sessionId: string,
): boolean {
  const entry = entries.find((candidate) => candidate.id === sessionId);
  if (!entry) {
    return true;
  }

  const items = Array.from(
    host.querySelectorAll<HTMLElement>('.session-item[data-session-id]'),
  ).filter((item) => item.dataset.sessionId === sessionId);
  if (items.length === 0) {
    return true;
  }

  for (const item of items) {
    const processInfo = item.querySelector<HTMLElement>('.session-process-info');
    if (!processInfo) {
      return false;
    }
    syncSpacesTreeSidebarSessionProcessInfoElement(processInfo, entry);
  }

  return true;
}
