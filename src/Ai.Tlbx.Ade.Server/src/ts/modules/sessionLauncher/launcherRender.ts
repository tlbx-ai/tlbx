import { escapeHtml } from '../../utils/dom';
import { t } from '../i18n';
import type { LaunchEntry } from '../history/historyDropdown';
import { getHistoryModeBadgeText } from '../history/launchMode';
import type { LauncherSurfaceMode } from './launcherCache';
import {
  normalizeLauncherPathKey,
  parsePathBreadcrumbs,
  type LauncherPlaceItem,
} from './launcherInit';

export interface LauncherRenderProviderDef {
  provider: string;
  title: string;
  description: string;
  launchLabel: string;
  supportsResume?: boolean;
  tuiCommand?: string | null;
}

export interface LauncherRenderEntry {
  name: string;
  fullPath: string;
  isRoot: boolean;
}

const FOLDER_SVG =
  '<svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2.5 5.5A1.5 1.5 0 0 1 4 4h3.4l1.6 1.8H16A1.5 1.5 0 0 1 17.5 7.3v7.2A1.5 1.5 0 0 1 16 16H4a1.5 1.5 0 0 1-1.5-1.5V5.5Z"/></svg>';
const STAR_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="currentColor" aria-hidden="true"><path d="M10 2.5l2.2 4.5 5 .7-3.6 3.5.9 5-4.5-2.4-4.5 2.4.9-5L2.8 7.7l5-.7L10 2.5Z"/></svg>';
const CLOCK_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="10" cy="10" r="7.2"/><path d="M10 6.2V10l2.6 1.6"/></svg>';
const HOME_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3 9.5 10 3.5l7 6V16a1 1 0 0 1-1 1h-4v-4.5H8V17H4a1 1 0 0 1-1-1V9.5Z"/></svg>';
const DRIVE_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="3" y="5" width="14" height="10" rx="2"/><circle cx="13.8" cy="10" r="1" fill="currentColor" stroke="none"/></svg>';
const PLAY_SVG =
  '<svg viewBox="0 0 16 16" width="12" height="12" fill="currentColor" aria-hidden="true"><path d="M4.5 3.2 12.6 8l-8.1 4.8V3.2Z"/></svg>';
const TERMINAL_SVG =
  '<svg viewBox="0 0 20 20" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m4.5 6.5 4 3.5-4 3.5M10.5 13.5h5"/></svg>';
const AGENT_SVG =
  '<svg viewBox="0 0 20 20" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M10 3.2 11.7 8l4.8 1.7-4.8 1.7-1.7 4.8-1.7-4.8L3.5 9.7 8.3 8 10 3.2Z"/></svg>';

export function buildProviderBarHtml(args: {
  definitions: ReadonlyArray<LauncherRenderProviderDef>;
  selectedProvider: string;
  surfaceMode: LauncherSurfaceMode;
  isProviderSupported: (provider: string) => boolean;
  providersLoading: boolean;
}): string {
  const { definitions, selectedProvider, surfaceMode, isProviderSupported, providersLoading } =
    args;
  const activeDef =
    definitions.find(
      (def) => def.provider === selectedProvider && isProviderSupported(def.provider),
    ) ?? definitions[0];
  const hasTuiToggle = Boolean(
    activeDef &&
    activeDef.provider !== 'terminal' &&
    activeDef.tuiCommand &&
    isProviderSupported(activeDef.provider),
  );

  const pillsHtml = definitions
    .map((def, idx) => {
      const supported = isProviderSupported(def.provider);
      const active = activeDef?.provider === def.provider;
      const icon = def.provider === 'terminal' ? TERMINAL_SVG : AGENT_SVG;
      const shortcutHint = idx < 9 ? ` [${idx + 1}]` : '';
      return `
        <button
          type="button"
          class="sl-provider-pill${active ? ' active' : ''}"
          data-select-provider="${escapeHtml(def.provider)}"
          title="${escapeHtml(def.description + shortcutHint)}"
          aria-pressed="${active ? 'true' : 'false'}"
          ${supported ? '' : 'disabled'}
        >
          <span class="sl-pill-icon">${icon}</span>
          <span class="sl-pill-label">${escapeHtml(def.title)}</span>
        </button>
      `;
    })
    .join('');

  const modeSwitchHtml = hasTuiToggle
    ? `
      <div class="sl-mode-switch" role="group" aria-label="${escapeHtml(t('sessionLauncher.surfaceMode'))}">
        <button
          type="button"
          class="sl-mode-btn${surfaceMode === 'acp' ? ' active' : ''}"
          data-surface-mode="acp"
          aria-pressed="${surfaceMode === 'acp' ? 'true' : 'false'}"
          title="${escapeHtml(t('sessionLauncher.modeAcpHint'))}"
        >ACP</button>
        <button
          type="button"
          class="sl-mode-btn${surfaceMode === 'tui' ? ' active' : ''}"
          data-surface-mode="tui"
          aria-pressed="${surfaceMode === 'tui' ? 'true' : 'false'}"
          title="${escapeHtml(t('sessionLauncher.modeTuiHint'))}"
        >TUI</button>
      </div>
    `
    : '';

  const loadingHint = providersLoading
    ? `<span class="sl-providers-loading" aria-busy="true"></span>`
    : '';

  return `
    <div class="sl-provider-strip">
      <div class="sl-provider-pills" role="tablist" aria-label="${escapeHtml(t('sessionLauncher.chooseProvider'))}">
        ${pillsHtml}
        ${loadingHint}
      </div>
      ${modeSwitchHtml}
    </div>
  `;
}

export function buildBookmarksPaneHtml(entries: ReadonlyArray<LaunchEntry>): string {
  const starred = entries.filter((entry) => entry.isStarred);
  const heading = `<div class="sl-bookmarks-heading">${STAR_SVG}<span>${escapeHtml(t('sessionLauncher.bookmarks'))}</span></div>`;

  if (starred.length === 0) {
    return `${heading}<div class="sl-bookmarks-empty">${escapeHtml(t('history.noBookmarks') || 'No bookmarks yet')}</div>`;
  }

  const rows = starred
    .map((entry) => {
      const label =
        entry.label?.trim() ||
        entry.commandLine?.trim() ||
        entry.workingDirectory.trim() ||
        t('session.terminal');
      const badge = getHistoryModeBadgeText(entry);
      const dir = entry.workingDirectory.trim();
      return `
        <div class="sl-bookmark-row" data-bookmark-id="${escapeHtml(entry.id)}">
          <button
            type="button"
            class="sl-bookmark-launch-btn"
            data-launch-bookmark-id="${escapeHtml(entry.id)}"
            title="${escapeHtml(dir || label)}"
          >
            <div class="sl-bookmark-title-line">
              <span class="sl-bookmark-label">${escapeHtml(label)}</span>
              ${badge ? `<span class="sl-bookmark-badge">${escapeHtml(badge)}</span>` : ''}
            </div>
            ${dir ? `<div class="sl-bookmark-dir">${escapeHtml(dir)}</div>` : ''}
          </button>
          <button
            type="button"
            class="sl-bookmark-delete-btn"
            data-delete-bookmark-id="${escapeHtml(entry.id)}"
            title="${escapeHtml(t('dialog.delete') || 'Delete')}"
            aria-label="${escapeHtml(t('dialog.delete') || 'Delete')}"
          >&times;</button>
        </div>
      `;
    })
    .join('');

  return `${heading}<div class="sl-bookmarks-list">${rows}</div>`;
}

export function buildPlacesSidebarHtml(args: {
  bookmarks: ReadonlyArray<LauncherPlaceItem>;
  recent: ReadonlyArray<LauncherPlaceItem>;
  homePath: string;
  roots: ReadonlyArray<LauncherRenderEntry>;
  currentPath: string;
  isLocal: boolean;
}): string {
  const { recent, homePath, roots, currentPath, isLocal } = args;
  const activeKey = normalizeLauncherPathKey(currentPath);

  const renderPlaceRow = (
    item: { label: string; path: string; subtitle?: string },
    iconSvg: string,
    allowQuickLaunch: boolean,
  ): string => {
    const active = Boolean(activeKey) && normalizeLauncherPathKey(item.path) === activeKey;
    const quickBtn = allowQuickLaunch
      ? `<button type="button" class="sl-quick-launch-btn" data-quick-launch-path="${escapeHtml(item.path)}" title="${escapeHtml(t('sessionLauncher.quickLaunchHere'))}" aria-label="${escapeHtml(t('sessionLauncher.quickLaunchHere'))}">${PLAY_SVG}</button>`
      : '';
    return `
      <div class="sl-place-item${active ? ' active' : ''}">
        <button
          type="button"
          class="sl-place-btn"
          data-place-path="${escapeHtml(item.path)}"
          title="${escapeHtml(item.path)}"
        >
          <span class="sl-place-icon">${iconSvg}</span>
          <span class="sl-place-label">${escapeHtml(item.label)}</span>
        </button>
        ${quickBtn}
      </div>
    `;
  };

  const sections: string[] = [];

  if (isLocal && recent.length > 0) {
    sections.push(`
      <div class="sl-places-group">
        <div class="sl-places-heading">${escapeHtml(t('sessionLauncher.recent'))}</div>
        ${recent.map((item) => renderPlaceRow(item, CLOCK_SVG, true)).join('')}
      </div>
    `);
  }

  const locationRows: string[] = [];
  if (homePath) {
    locationRows.push(
      renderPlaceRow({ label: t('sessionLauncher.home'), path: homePath }, HOME_SVG, false),
    );
  }
  for (const root of roots) {
    locationRows.push(renderPlaceRow({ label: root.name, path: root.fullPath }, DRIVE_SVG, false));
  }

  if (locationRows.length > 0) {
    sections.push(`
      <div class="sl-places-group">
        <div class="sl-places-heading">${escapeHtml(t('sessionLauncher.locations'))}</div>
        ${locationRows.join('')}
      </div>
    `);
  }

  return sections.join('');
}

export function buildBreadcrumbsHtml(currentPath: string): string {
  const segments = parsePathBreadcrumbs(currentPath);
  if (segments.length === 0) {
    return `<span class="sl-crumb-placeholder">${escapeHtml(t('sessionLauncher.loading'))}</span>`;
  }

  return segments
    .map((segment, index) => {
      const isLast = index === segments.length - 1;
      const sep = index > 0 ? '<span class="sl-crumb-sep" aria-hidden="true">/</span>' : '';
      return `${sep}<button type="button" class="sl-crumb${isLast ? ' current' : ''}" data-crumb-path="${escapeHtml(segment.fullPath)}" title="${escapeHtml(segment.fullPath)}">${escapeHtml(segment.label)}</button>`;
    })
    .join('');
}

export function buildFolderListHtml(args: {
  entries: ReadonlyArray<LauncherRenderEntry>;
  highlightedIndex: number;
  filterQuery: string;
}): string {
  const { entries, highlightedIndex, filterQuery } = args;
  if (entries.length === 0) {
    const emptyText = filterQuery.trim()
      ? t('sessionLauncher.noFilterMatches')
      : t('sessionLauncher.empty');
    return `<div class="sl-empty">${escapeHtml(emptyText)}</div>`;
  }

  return entries
    .map((entry, idx) => {
      const highlighted = idx === highlightedIndex ? ' highlighted' : '';
      return `
        <div class="sl-folder-row${highlighted}" data-row-index="${idx}" data-folder-path="${escapeHtml(entry.fullPath)}">
          <button
            type="button"
            class="sl-folder-open"
            data-open-path="${escapeHtml(entry.fullPath)}"
            title="${escapeHtml(entry.fullPath)}"
          >
            <span class="sl-folder-icon">${FOLDER_SVG}</span>
            <span class="sl-folder-name">${escapeHtml(entry.name)}</span>
          </button>
          <button
            type="button"
            class="sl-quick-launch-btn"
            data-quick-launch-path="${escapeHtml(entry.fullPath)}"
            title="${escapeHtml(t('sessionLauncher.quickLaunchHere'))}"
            aria-label="${escapeHtml(t('sessionLauncher.quickLaunchHere'))}"
          >${PLAY_SVG}</button>
        </div>
      `;
    })
    .join('');
}

export function formatPrimaryLaunchLabel(
  definition: LauncherRenderProviderDef | undefined,
  surfaceMode: LauncherSurfaceMode,
): string {
  if (!definition || definition.provider === 'terminal') {
    return t('sessionLauncher.startTerminal');
  }
  if (surfaceMode === 'tui' && definition.tuiCommand) {
    return `${definition.title} (TUI)`;
  }
  return `${definition.title} (ACP)`;
}
