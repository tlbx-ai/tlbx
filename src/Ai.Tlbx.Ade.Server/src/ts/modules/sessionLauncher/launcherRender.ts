import { pickerHtml } from '../filePicker';
import { escapeHtml } from '../../utils/dom';
import { t } from '../i18n';
import type { LaunchEntry } from '../history/historyDropdown';
import {
  getAgentDisplayName,
  isAppServerControlHistoryEntry,
  normalizeHistoryAppServerControlProfile,
} from '../history/launchMode';
import type { LauncherSurfaceMode } from './launcherCache';
import type { SidebarCloudDevice } from '../sidebar/cloudDevicesState';
import { getCloudEnvironmentFieldMeta } from '../sidebar/cloudDeviceActions';

export interface LauncherRenderProviderDef {
  provider: string;
  title: string;
  description: string;
  launchLabel: string;
  supportsResume?: boolean;
  tuiCommand?: string | null;
}

const STAR_SVG =
  '<svg viewBox="0 0 20 20" width="14" height="14" fill="currentColor" aria-hidden="true"><path d="M10 2.5l2.2 4.5 5 .7-3.6 3.5.9 5-4.5-2.4-4.5 2.4.9-5L2.8 7.7l5-.7L10 2.5Z"/></svg>';
const CLOUD_SVG =
  '<svg viewBox="0 0 20 20" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M5.5 15h9.2a3.3 3.3 0 0 0 .5-6.56A4.7 4.7 0 0 0 6.1 7.2 3.6 3.6 0 0 0 5.5 15Z"/></svg>';
const DRAG_SVG =
  '<svg viewBox="0 0 10 14" width="8" height="11" fill="currentColor" aria-hidden="true"><circle cx="2.5" cy="2.5" r="1.15"/><circle cx="7.5" cy="2.5" r="1.15"/><circle cx="2.5" cy="7" r="1.15"/><circle cx="7.5" cy="7" r="1.15"/><circle cx="2.5" cy="11.5" r="1.15"/><circle cx="7.5" cy="11.5" r="1.15"/></svg>';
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

export interface LauncherBookmarkItem {
  entry: LaunchEntry;
  originTargetId: string;
  originLabel: string;
  peerNodeId: string | null;
}

const TERMINAL_AGENT_MATCHERS: ReadonlyArray<[RegExp, () => string]> = [
  [/codex/, () => `${t('sessionLauncher.codexTitle')} in Terminal`],
  [/claude/, () => `${t('sessionLauncher.claudeTitle')} in Terminal`],
  [/antigravity|\bagy\b/, () => 'Antigravity in Terminal'],
  [/\bgrok\b/, () => 'Grok Build in Terminal'],
  [/opencode/, () => 'OpenCode in Terminal'],
  [/gemini/, () => 'Gemini CLI in Terminal'],
];

function formatBookmarkModeLabel(entry: LaunchEntry): string {
  const surface = entry.surfaceType.trim().toLowerCase();
  if (surface === 'cld') return `${t('sessionLauncher.claudeTitle')} ACP`;
  if (surface === 'cdx') return `${t('sessionLauncher.codexTitle')} ACP`;
  if (surface === 'grk') return 'Grok Build ACP';
  if (surface === 'acp' || isAppServerControlHistoryEntry(entry)) {
    return `${getAgentDisplayName(normalizeHistoryAppServerControlProfile(entry.profile))} ACP`;
  }

  const cmd = (entry.commandLine?.trim() || entry.executable.trim()).toLowerCase();
  const matched = TERMINAL_AGENT_MATCHERS.find(([pattern]) => pattern.test(cmd));
  return matched ? matched[1]() : t('session.terminal');
}

export function buildLauncherModalShellHtml(): string {
  return `
    <div class="modal session-launcher-modal" role="dialog" aria-modal="true" aria-labelledby="session-launcher-title">
      <div class="modal-content session-launcher-content">
        <div class="sl-header">
          <div class="sl-header-left">
            <h3 id="session-launcher-title">${escapeHtml(t('sessionLauncher.title'))}</h3>
            <div class="sl-targets" data-role="targets" hidden></div>
          </div>
          <div class="sl-header-right">
            <button
              type="button"
              class="sl-cloud-toggle"
              data-role="cloud-toggle"
              role="switch"
              aria-checked="false"
              title="${escapeHtml(t('sessionLauncher.cloudTargetsToggleHint'))}"
              hidden
            >
              ${CLOUD_SVG}
              <span class="sl-cloud-toggle-label">${escapeHtml(t('sessionLauncher.cloudTargetsToggle'))}</span>
              <span class="sl-cloud-toggle-track" aria-hidden="true"><span class="sl-cloud-toggle-thumb"></span></span>
            </button>
            <button class="modal-close" type="button" data-role="cancel" aria-label="${escapeHtml(t('dialog.cancel'))}">&times;</button>
          </div>
        </div>
        <div class="sl-dialog-split">
          <aside class="sl-bookmarks-pane" data-role="bookmarks-pane" aria-label="${escapeHtml(t('sessionLauncher.bookmarks'))}"></aside>
          <div class="sl-new-session-pane">
            <div class="sl-provider-bar" data-role="providers"></div>
            <div class="sl-provider-hint" data-role="provider-hint" hidden></div>
            ${pickerHtml('folders')}
            <div class="sl-footer">
              <div class="sl-footer-path" data-role="footer-path"></div>
              <div class="sl-footer-actions">
                <button type="button" class="sl-btn sl-btn-ghost" data-role="cancel">${escapeHtml(t('dialog.cancel'))}</button>
                <button type="button" class="sl-btn sl-btn-secondary" data-role="resume-btn" hidden>${escapeHtml(t('providerResume.title'))}</button>
                <button type="button" class="sl-btn sl-btn-primary" data-role="launch-btn">${escapeHtml(t('sessionLauncher.startTerminal'))}</button>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  `;
}

export function buildBookmarksPaneHtml(
  items: ReadonlyArray<LauncherBookmarkItem>,
  selectedTargetId: string,
  savedOrder: ReadonlyArray<string> = [],
): string {
  const starred = items.filter((item) => item.entry.isStarred);
  const heading = `<div class="sl-bookmarks-heading">${STAR_SVG}<span>${escapeHtml(t('sessionLauncher.bookmarks'))}</span></div>`;

  if (starred.length === 0) {
    return `${heading}<div class="sl-bookmarks-empty">${escapeHtml(t('history.noBookmarks') || 'No bookmarks yet')}</div>`;
  }

  const orderIndex = new Map<string, number>();
  savedOrder.forEach((key, idx) => orderIndex.set(key, idx));
  const hasSavedOrder = orderIndex.size > 0;

  const sorted = [...starred].sort((a, b) => {
    if (hasSavedOrder) {
      const aKey = `${a.originTargetId}:${a.entry.id}`;
      const bKey = `${b.originTargetId}:${b.entry.id}`;
      const aIdx = orderIndex.get(aKey);
      const bIdx = orderIndex.get(bKey);
      if (aIdx !== undefined && bIdx !== undefined) return aIdx - bIdx;
      if (aIdx !== undefined) return -1;
      if (bIdx !== undefined) return 1;
    }
    const aSelected = a.originTargetId === selectedTargetId ? 0 : 1;
    const bSelected = b.originTargetId === selectedTargetId ? 0 : 1;
    if (aSelected !== bSelected) return aSelected - bSelected;
    if (a.originTargetId !== b.originTargetId) {
      if (a.originTargetId === 'local') return -1;
      if (b.originTargetId === 'local') return 1;
      return a.originLabel.localeCompare(b.originLabel);
    }
    return 0;
  });

  const rows = sorted
    .map((item) => {
      const { entry } = item;
      const label =
        entry.label?.trim() ||
        entry.commandLine?.trim() ||
        entry.workingDirectory.trim() ||
        t('session.terminal');
      const modeLabel = formatBookmarkModeLabel(entry);
      const dir = entry.workingDirectory.trim();
      const isSelectedOrigin = item.originTargetId === selectedTargetId;
      const key = `${item.originTargetId}:${entry.id}`;
      return `
        <div class="sl-bookmark-row${isSelectedOrigin ? ' is-selected-origin' : ''}" data-bookmark-key="${escapeHtml(key)}" draggable="true">
          <span class="sl-bookmark-drag" aria-hidden="true">${DRAG_SVG}</span>
          <button
            type="button"
            class="sl-bookmark-launch-btn"
            data-launch-bookmark-key="${escapeHtml(key)}"
            title="${escapeHtml(dir ? `${item.originLabel} · ${modeLabel}\n${dir}` : `${item.originLabel} · ${modeLabel}`)}"
          >
            <div class="sl-bookmark-title-line">
              <span class="sl-bookmark-label">${escapeHtml(label)}</span>
              <span class="sl-bookmark-origin${isSelectedOrigin ? ' active' : ''}">${escapeHtml(item.originLabel)}</span>
            </div>
            <div class="sl-bookmark-meta">
              <span class="sl-bookmark-mode">${escapeHtml(modeLabel)}</span>${dir ? `<span class="sl-bookmark-sep" aria-hidden="true">&middot;</span><span class="sl-bookmark-dir">${escapeHtml(dir)}</span>` : ''}
            </div>
          </button>
          <button
            type="button"
            class="sl-bookmark-delete-btn"
            data-delete-bookmark-key="${escapeHtml(key)}"
            title="${escapeHtml(t('dialog.delete') || 'Delete')}"
            aria-label="${escapeHtml(t('dialog.delete') || 'Delete')}"
          >&times;</button>
        </div>
      `;
    })
    .join('');

  return `${heading}<div class="sl-bookmarks-list">${rows}</div>`;
}

export function buildCloudLaunchBarHtml(args: {
  device: SidebarCloudDevice;
  environmentValue: string;
}): string {
  const { device, environmentValue } = args;
  const envMeta = getCloudEnvironmentFieldMeta(device.id);
  const envListId = `sl-cloud-envs-${device.id}`;
  const envOptions = (device.environments ?? [])
    .map(
      (env) =>
        `<option value="${escapeHtml(env.id)}">${escapeHtml(env.repoFullName ? `${env.label} (${env.repoFullName})` : env.label)}</option>`,
    )
    .join('');
  const datalistHtml = envOptions ? `<datalist id="${envListId}">${envOptions}</datalist>` : '';

  return `
    <div class="sl-cloud-launch-bar" data-cloud-bar-provider="${escapeHtml(device.id)}">
      <input
        type="text"
        class="sl-cloud-input sl-cloud-input-env"
        data-cloud-input="environment"
        value="${escapeHtml(environmentValue)}"
        placeholder="${escapeHtml(envMeta.placeholder)}"
        aria-label="${escapeHtml(envMeta.label)}"
        ${envOptions ? `list="${envListId}"` : ''}
        autocomplete="off"
      />
      ${datalistHtml}
    </div>
  `;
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
