import { escapeHtml } from '../utils/dom';
import { reconcileKeyedChildren } from '../utils/domReconcile';
import { addressBarHtml } from './fileAddress';
import { fileBrowserIcon } from './fileBrowser/icons';
import { t } from './i18n';
import { normalizeLauncherPathKey } from './filePaths';
import { buildLauncherPlaces } from './sessionLauncher/launcherInit';
import {
  getRememberedLauncherRecentPaths,
  getCachedConversationDirs,
  getCachedHistoryEntries,
} from './sessionLauncher/launcherCache';
import { $sessionList } from '../stores';

const CLOCK_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="10" cy="10" r="7.2"/><path d="M10 6.2V10l2.6 1.6"/></svg>';
const HOME_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3 9.5 10 3.5l7 6V16a1 1 0 0 1-1 1h-4v-4.5H8V17H4a1 1 0 0 1-1-1V9.5Z"/></svg>';
const DRIVE_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="3" y="5" width="14" height="10" rx="2"/><circle cx="13.8" cy="10" r="1" fill="currentColor" stroke="none"/></svg>';
const PLAY_SVG =
  '<svg viewBox="0 0 16 16" width="12" height="12" fill="currentColor" aria-hidden="true"><path d="M4.5 3.2 12.6 8l-8.1 4.8V3.2Z"/></svg>';

export const historyActions = ['back', 'forward', 'up'] as const;
type PickerAction = (typeof historyActions)[number] | 'cwd' | 'refresh';

export function historyButton(action: (typeof historyActions)[number]): HTMLButtonElement {
  const template = document.createElement('template');
  template.innerHTML = actionButton(action);
  return template.content.firstElementChild as HTMLButtonElement;
}

function actionButton(action: PickerAction): string {
  const label = escapeHtml(
    t(
      action === 'cwd'
        ? 'fileBrowser.toCwd'
        : action === 'refresh'
          ? 'fileBrowser.refresh'
          : `fileViewer.${action}`,
    ),
  );
  return `<button type="button" class="sl-icon-btn" data-action="${action}" title="${label}" aria-label="${label}">${fileBrowserIcon(action, 15)}</button>`;
}

export function pickerHtml(mode: 'folders' | 'files'): string {
  const folders = mode === 'folders';
  const actions = folders
    ? `<input type="search" class="sl-filter-input" data-role="filter" placeholder="${escapeHtml(t('sessionLauncher.filterFolders'))}" aria-label="${escapeHtml(t('sessionLauncher.filterFolders'))}" spellcheck="false" autocomplete="off" />
                  <button type="button" class="sl-icon-btn" data-action="new-folder" title="${escapeHtml(t('sessionLauncher.newFolder'))}" aria-label="${escapeHtml(t('sessionLauncher.newFolder'))}">
                    <svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2.5 5.5A1.5 1.5 0 0 1 4 4h3.4l1.6 1.8H16A1.5 1.5 0 0 1 17.5 7.3v7.2A1.5 1.5 0 0 1 16 16H4a1.5 1.5 0 0 1-1.5-1.5V5.5Z"/><path d="M10 8.5v4.5M7.75 10.75h4.5"/></svg>
                  </button>
                  <button type="button" class="sl-icon-btn" data-action="clone-repo" title="${escapeHtml(t('sessionLauncher.cloneRepo'))}" aria-label="${escapeHtml(t('sessionLauncher.cloneRepo'))}">
                    <svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="6" cy="5.5" r="1.8"/><circle cx="14" cy="5.5" r="1.8"/><circle cx="10" cy="14.5" r="1.8"/><path d="M6 7.3v1.5a2 2 0 0 0 2 2h4a2 2 0 0 0 2-2V7.3M10 10.8v1.9"/></svg>
                  </button>`
    : actionButton('refresh');
  const controls: PickerAction[] = folders ? ['back', 'up'] : [...historyActions, 'cwd'];
  const navigation = controls.map(actionButton).join('');
  const content = folders
    ? `<div class="sl-status" data-role="status" hidden></div>
                  <div class="sl-folder-list" data-role="list" role="listbox"></div>`
    : '';
  return `<div class="sl-picker">
              <div class="sl-toolbar">
                <div class="sl-nav-group">${navigation}</div>
                ${addressBarHtml()}
                <div class="sl-toolbar-actions">
                  ${actions}
                </div>
              </div>
              <div class="sl-panes">
                <aside class="sl-places" data-role="places" aria-label="${escapeHtml(t('sessionLauncher.places'))}"></aside>
                <div class="sl-main">
                  ${content}
                </div>
              </div>
            </div>`;
}

export function pickerPart(root: HTMLElement, selector: string): HTMLElement {
  const element = root.querySelector<HTMLElement>(selector);
  if (!element) throw new Error('Missing file picker element ' + selector);
  return element;
}

export type PickerPathStyle = 'windows' | 'posix';

export function detectPickerPathStyle(path: string | null | undefined): PickerPathStyle | null {
  const trimmed = path?.trim() ?? '';
  if (!trimmed) return null;
  if (/^[a-zA-Z]:([\\/]|$)/.test(trimmed) || trimmed.startsWith('\\\\')) return 'windows';
  if (trimmed.startsWith('/')) return 'posix';
  return null;
}

function matchesPickerPathStyle(path: string, style: PickerPathStyle | null): boolean {
  if (!style) return true;
  const detected = detectPickerPathStyle(path);
  return detected === null || detected === style;
}

export interface CollectPickerPlacesOptions {
  peerNodeId?: string | null;
  pathStyle?: PickerPathStyle | null;
}

interface PickerRecentCandidate {
  path: string;
  label?: string | null;
  providerHint?: string | null;
}

function collectPeerSessionRecentPaths(
  peerNodeId: string,
  pathStyle: PickerPathStyle | null,
): PickerRecentCandidate[] {
  const recentItems: PickerRecentCandidate[] = [];
  for (const session of $sessionList.get()) {
    const dir = session.currentDirectory?.trim();
    if (session.originPeerNodeId === peerNodeId && dir && matchesPickerPathStyle(dir, pathStyle)) {
      recentItems.push({ path: dir, providerHint: session.profileHint });
    }
  }
  return recentItems;
}

function collectLocalSessionRecentPaths(
  pathStyle: PickerPathStyle | null,
): PickerRecentCandidate[] {
  const recentItems: PickerRecentCandidate[] = [];
  for (const session of $sessionList.get()) {
    const dir = session.currentDirectory?.trim();
    if (!session.originPeerNodeId && dir && matchesPickerPathStyle(dir, pathStyle)) {
      recentItems.push({ path: dir, providerHint: session.profileHint });
    }
  }
  return recentItems;
}

export function collectPickerPlaces(
  historyEntries = getCachedHistoryEntries() ?? [],
  conversationDirs = getCachedConversationDirs() ?? [],
  options: CollectPickerPlacesOptions = {},
) {
  const peerNodeId = options.peerNodeId?.trim() || null;
  const pathStyle = options.pathStyle ?? null;

  if (peerNodeId) {
    return buildLauncherPlaces({
      bookmarks: [],
      recentPaths: collectPeerSessionRecentPaths(peerNodeId, pathStyle),
    });
  }

  const bookmarkItems = historyEntries
    .filter(
      (entry) =>
        entry.isStarred &&
        entry.workingDirectory.trim().length > 0 &&
        matchesPickerPathStyle(entry.workingDirectory, pathStyle),
    )
    .sort((a, b) => a.order - b.order)
    .map((entry) => ({
      label: entry.label?.trim() || '',
      path: entry.workingDirectory.trim(),
    }));

  const recentItems: PickerRecentCandidate[] = [
    ...getRememberedLauncherRecentPaths()
      .filter((path) => matchesPickerPathStyle(path, pathStyle))
      .map((path) => ({ path })),
    ...collectLocalSessionRecentPaths(pathStyle),
    ...conversationDirs.filter((dir) => matchesPickerPathStyle(dir.path, pathStyle)),
    ...historyEntries
      .filter(
        (entry) =>
          !entry.isStarred &&
          entry.workingDirectory.trim().length > 0 &&
          matchesPickerPathStyle(entry.workingDirectory, pathStyle),
      )
      .map((entry) => ({ path: entry.workingDirectory.trim() })),
  ];

  return buildLauncherPlaces({ bookmarks: bookmarkItems, recentPaths: recentItems });
}

interface Place {
  label: string;
  path: string;
  icon: string;
  quick: boolean;
}

export function bindPickerActions(
  host: HTMLElement,
  navigate: (path: string) => void,
  launch: (path: string) => void,
): void {
  host.addEventListener('click', (event) => {
    const target = (event.target as Element).closest<HTMLElement>(
      '[data-quick-launch-path], [data-place-path], [data-open-path]',
    );
    if (!target) return;
    const { quickLaunchPath, placePath, openPath } = target.dataset;
    if (quickLaunchPath) launch(quickLaunchPath);
    else if (placePath || openPath) navigate(placePath || openPath || '');
  });
  host.addEventListener('dblclick', (event) => {
    const path = (event.target as Element).closest<HTMLElement>('[data-place-path]')?.dataset
      .placePath;
    if (path) launch(path);
  });
}

export function quickLaunchButton(): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'sl-quick-launch-btn';
  button.title = t('sessionLauncher.quickLaunchHere');
  button.setAttribute('aria-label', button.title);
  button.innerHTML = PLAY_SVG;
  return button;
}

export function renderPickerPlaces(
  host: HTMLElement,
  options: {
    recent: ReadonlyArray<{ label: string; path: string }>;
    homePath: string;
    roots: ReadonlyArray<{ name: string; fullPath: string; kind?: string }>;
    currentPath: string;
    isLocal: boolean;
  },
): void {
  const current = normalizeLauncherPathKey(options.currentPath);
  const recent = options.isLocal
    ? options.recent.map(({ label, path }) => ({ label, path, icon: CLOCK_SVG, quick: true }))
    : [];
  const locations: Place[] = [];
  if (options.homePath)
    locations.push({
      label: t('sessionLauncher.home'),
      path: options.homePath,
      icon: HOME_SVG,
      quick: false,
    });
  const paths = new Set(locations.map((item) => normalizeLauncherPathKey(item.path)));
  for (const root of options.roots) {
    const key = normalizeLauncherPathKey(root.fullPath);
    if (paths.has(key)) continue;
    paths.add(key);
    const icon =
      root.kind === 'repo'
        ? fileBrowserIcon('repo')
        : root.kind && root.kind !== 'drive'
          ? fileBrowserIcon('folder')
          : DRIVE_SVG;
    locations.push({ label: root.name, path: root.fullPath, icon, quick: false });
  }
  const groups = [
    { id: 'recent', title: t('sessionLauncher.recent'), rows: recent },
    { id: 'locations', title: t('sessionLauncher.locations'), rows: locations },
  ].filter((group) => group.rows.length);
  reconcileKeyedChildren(host, groups, {
    key: (group) => group.id,
    create: () => {
      const section = document.createElement('div');
      section.className = 'sl-places-group';
      section.innerHTML =
        '<div class="sl-places-heading"></div><div class="picker-place-rows"></div>';
      return section;
    },
    patch: (section, group) => {
      pickerPart(section, '.sl-places-heading').textContent = group.title;
      reconcileKeyedChildren(pickerPart(section, '.picker-place-rows'), group.rows, {
        key: (item) => item.path,
        create: (item) => {
          const row = document.createElement('div');
          row.className = 'sl-place-item';
          row.innerHTML =
            '<button type="button" class="sl-place-btn"><span class="sl-place-icon"></span><span class="sl-place-label"></span></button>';
          pickerPart(row, '.sl-place-icon').innerHTML = item.icon;
          if (item.quick) row.append(quickLaunchButton());
          return row;
        },
        patch: (row, item) => {
          const active = normalizeLauncherPathKey(item.path) === current;
          row.classList.toggle('active', active);
          const button = pickerPart(row, '.sl-place-btn');
          button.dataset.placePath = button.title = item.path;
          pickerPart(row, '.sl-place-label').textContent = item.label;
          if (item.quick)
            pickerPart(row, '.sl-quick-launch-btn').dataset.quickLaunchPath = item.path;
        },
      });
    },
  });
}
