import { getProviderResumeCandidates, listAppServerControlSessions } from '../../api/client';
import type { ProviderResumeCatalogEntryDto } from '../../api/types';
import { escapeHtml } from '../../utils/dom';
import { formatRelativeAge } from '../history/inputHistoryPanel';
import { getCurrentLocale, t } from '../i18n';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';

export type ResumeProvider = string;
export type ProviderResumeScope = 'current' | 'all';

export interface OpenProviderResumePickerOptions {
  provider: ResumeProvider;
  providerLabel?: string | null;
  sessionId?: string | null;
  workingDirectory?: string | null;
  initialScope?: ProviderResumeScope;
}

const LIST_KEY_STEPS: Readonly<Record<string, number>> = {
  ArrowDown: 1,
  ArrowUp: -1,
  PageDown: 8,
  PageUp: -8,
};

let activeResumePickerPromise: Promise<ProviderResumeCatalogEntryDto | null> | null = null;

export async function openProviderResumePicker(
  options: OpenProviderResumePickerOptions,
): Promise<ProviderResumeCatalogEntryDto | null> {
  if (activeResumePickerPromise) {
    return activeResumePickerPromise;
  }

  activeResumePickerPromise = openProviderResumePickerInternal(options);
  try {
    return await activeResumePickerPromise;
  } finally {
    activeResumePickerPromise = null;
  }
}

function openProviderResumePickerInternal(
  options: OpenProviderResumePickerOptions,
): Promise<ProviderResumeCatalogEntryDto | null> {
  return new Promise((resolve) => {
    const returnFocus = document.activeElement;
    const providerLabel = getProviderLabel(options.provider, options.providerLabel);
    const dateFormatter = new Intl.DateTimeFormat(getCurrentLocale(), {
      dateStyle: 'medium',
      timeStyle: 'short',
    });
    const hasFolder = Boolean(options.workingDirectory?.trim());
    const overlay = document.createElement('div');
    overlay.className = 'modal-overlay provider-resume-picker-overlay';
    overlay.innerHTML = `
      <div class="modal provider-resume-picker-modal" role="dialog" aria-modal="true" aria-labelledby="provider-resume-picker-title">
        <div class="modal-content provider-resume-picker-content">
          <div class="modal-header">
            <div>
              <div class="provider-resume-picker-kicker">${escapeHtml(providerLabel)}</div>
              <h3 id="provider-resume-picker-title">${escapeHtml(t('providerResume.title'))}</h3>
            </div>
            <button class="modal-close" type="button" data-role="cancel" aria-label="${escapeHtml(t('dialog.cancel'))}">&times;</button>
          </div>
          <div class="modal-body provider-resume-picker-body">
            <div class="provider-resume-picker-toolbar">
              <input
                type="search"
                class="provider-resume-picker-search"
                data-role="search"
                role="combobox"
                aria-expanded="true"
                aria-controls="provider-resume-picker-list"
                aria-autocomplete="list"
                autocomplete="off"
                spellcheck="false"
                aria-label="${escapeHtml(t('providerResume.search'))}"
                placeholder="${escapeHtml(t('providerResume.search'))}"
              >
              <div class="provider-resume-picker-scope" data-role="scope" role="group">
                <button type="button" class="provider-resume-picker-scope-btn" data-scope="current"${hasFolder ? '' : ' disabled'}>${escapeHtml(t('providerResume.scopeFolder'))}</button>
                <button type="button" class="provider-resume-picker-scope-btn" data-scope="all">${escapeHtml(t('providerResume.scopeAll'))}</button>
              </div>
              <button type="button" class="btn-secondary provider-resume-picker-refresh" data-role="refresh">${escapeHtml(t('providerResume.refresh'))}</button>
            </div>
            <div class="provider-resume-picker-status" data-role="status" role="status" aria-live="polite"></div>
            <div class="provider-resume-picker-list" id="provider-resume-picker-list" data-role="list" role="listbox" aria-label="${escapeHtml(t('providerResume.title'))}"></div>
          </div>
          <div class="modal-footer provider-resume-picker-footer">
            <span class="provider-resume-picker-hint">${escapeHtml(t('providerResume.keyboardHint'))}</span>
            <button type="button" class="btn-secondary" data-role="cancel">${escapeHtml(t('dialog.cancel'))}</button>
          </div>
        </div>
      </div>
    `;

    const searchEl = overlay.querySelector<HTMLInputElement>('[data-role="search"]');
    const statusEl = overlay.querySelector<HTMLElement>('[data-role="status"]');
    const listEl = overlay.querySelector<HTMLElement>('[data-role="list"]');
    const scopeEl = overlay.querySelector<HTMLElement>('[data-role="scope"]');
    const refreshButton = overlay.querySelector<HTMLButtonElement>('[data-role="refresh"]');
    if (!searchEl || !statusEl || !listEl || !scopeEl || !refreshButton) {
      resolve(null);
      return;
    }

    const search = searchEl;
    const status = statusEl;
    const list = listEl;
    const scope = scopeEl;
    const refresh = refreshButton;
    let loading = false;
    let errorMessage: string | null = null;
    let entries: ProviderResumeCatalogEntryDto[] = [];
    let visible: ProviderResumeCatalogEntryDto[] = [];
    let activeIndex = 0;
    let activeScope: ProviderResumeScope = hasFolder ? (options.initialScope ?? 'current') : 'all';
    let requestToken = 0;
    const releaseBackButtonLayer = registerBackButtonLayer(() => {
      close(null);
    });

    function close(result: ProviderResumeCatalogEntryDto | null): void {
      requestToken += 1;
      document.removeEventListener('keydown', onKeyDown, true);
      releaseBackButtonLayer();
      overlay.remove();
      if (returnFocus instanceof HTMLElement && returnFocus.isConnected) {
        returnFocus.focus({ preventScroll: true });
      }
      resolve(result);
    }

    function applyFilter(): void {
      const terms = search.value.trim().toLocaleLowerCase().split(/\s+/).filter(Boolean);
      if (terms.length === 0) {
        visible = entries;
        activeIndex = Math.min(activeIndex, Math.max(0, visible.length - 1));
        return;
      }
      visible = entries.filter((entry) => {
        const haystack = [entry.title, entry.previewText ?? '', entry.workingDirectory]
          .join('\n')
          .toLocaleLowerCase();
        return terms.every((term) => haystack.includes(term));
      });
      activeIndex = Math.min(activeIndex, Math.max(0, visible.length - 1));
    }

    function renderStatus(): void {
      let text: string;
      if (loading) {
        text = t('providerResume.loading');
      } else if (errorMessage) {
        text = t('providerResume.loadFailed').replace('{error}', errorMessage);
      } else if (entries.length === 0) {
        text = t(activeScope === 'current' ? 'providerResume.emptyFolder' : 'providerResume.empty');
      } else if (visible.length === 0) {
        text = t('providerResume.noMatches');
      } else {
        text = t('providerResume.count').replace('{count}', String(visible.length));
      }

      status.textContent = text;
      status.classList.toggle('error', Boolean(errorMessage));
      list.setAttribute('aria-busy', loading ? 'true' : 'false');
      list.inert = loading;
      refresh.disabled = loading;
      for (const button of scope.querySelectorAll<HTMLElement>('[data-scope]')) {
        const isActive = button.dataset.scope === activeScope;
        button.classList.toggle('active', isActive);
        button.setAttribute('aria-pressed', isActive ? 'true' : 'false');
      }
    }

    function render(): void {
      renderStatus();
      const now = Date.now();
      list.innerHTML = visible
        .map((entry, index) => {
          const absoluteTime = formatAbsolute(entry.updatedAtUtc, dateFormatter);
          return `
            <div
              class="provider-resume-picker-row${index === activeIndex ? ' is-active' : ''}"
              id="provider-resume-option-${index}"
              role="option"
              aria-selected="${index === activeIndex ? 'true' : 'false'}"
              data-index="${index}"
            >
              <span class="provider-resume-picker-row-head">
                <span class="provider-resume-picker-row-title">${escapeHtml(entry.title)}</span>
                <time class="provider-resume-picker-row-time" datetime="${escapeHtml(entry.updatedAtUtc)}" title="${escapeHtml(absoluteTime)}">${escapeHtml(formatRelativeAge(entry.updatedAtUtc, now))}</time>
              </span>
              ${
                entry.previewText
                  ? `<span class="provider-resume-picker-row-preview">${escapeHtml(entry.previewText)}</span>`
                  : ''
              }
              <span class="provider-resume-picker-row-meta">
                <span>${escapeHtml(providerLabel)}</span>
                <span class="provider-resume-picker-row-path" title="${escapeHtml(entry.workingDirectory)}">${escapeHtml(entry.workingDirectory)}</span>
                <span>${escapeHtml(absoluteTime)}</span>
              </span>
            </div>
          `;
        })
        .join('');
      syncActiveOption();
    }

    function syncActiveOption(): void {
      list.children[activeIndex]?.scrollIntoView({ block: 'nearest' });

      if (visible.length > 0) {
        search.setAttribute('aria-activedescendant', `provider-resume-option-${activeIndex}`);
      } else {
        search.removeAttribute('aria-activedescendant');
      }
    }

    async function loadEntries(): Promise<void> {
      const currentToken = ++requestToken;
      loading = true;
      errorMessage = null;
      renderStatus();
      try {
        const nextEntries =
          options.sessionId && options.provider !== 'codex' && options.provider !== 'claude'
            ? await loadAgentSessionEntries(
                options.sessionId,
                options.provider,
                options.workingDirectory ?? null,
                activeScope,
              )
            : await getProviderResumeCandidates(options.provider, {
                workingDirectory: options.workingDirectory ?? null,
                scope: activeScope,
              });
        if (currentToken !== requestToken) {
          return;
        }

        entries = nextEntries;
      } catch (error) {
        if (currentToken !== requestToken) {
          return;
        }

        entries = [];
        errorMessage = error instanceof Error ? error.message : String(error);
      }

      loading = false;
      activeIndex = 0;
      applyFilter();
      render();
    }

    function moveSelection(step: number): void {
      const nextIndex = Math.min(Math.max(activeIndex + step, 0), visible.length - 1);
      if (nextIndex === activeIndex) return;
      const previous = list.children[activeIndex];
      previous?.classList.remove('is-active');
      previous?.setAttribute('aria-selected', 'false');
      activeIndex = nextIndex;
      const next = list.children[activeIndex];
      next?.classList.add('is-active');
      next?.setAttribute('aria-selected', 'true');
      syncActiveOption();
    }

    function onKeyDown(event: KeyboardEvent): void {
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        close(null);
        return;
      }

      const target = event.target as Node | null;
      if (target !== search && target !== document.body && !list.contains(target)) {
        return;
      }

      if (loading) {
        if (event.key === 'Enter' || LIST_KEY_STEPS[event.key] !== undefined) {
          event.preventDefault();
          event.stopPropagation();
        }
        return;
      }

      const step = LIST_KEY_STEPS[event.key];
      if (step !== undefined && visible.length > 0) {
        event.preventDefault();
        event.stopPropagation();
        moveSelection(step);
        return;
      }

      if (event.key === 'Enter' && visible[activeIndex]) {
        event.preventDefault();
        event.stopPropagation();
        close(visible[activeIndex] ?? null);
      }
    }

    search.addEventListener('input', () => {
      activeIndex = 0;
      applyFilter();
      render();
    });

    scope.addEventListener('click', (event) => {
      const nextScope = (event.target as HTMLElement | null)?.closest<HTMLElement>('[data-scope]')
        ?.dataset.scope as ProviderResumeScope | undefined;
      if (!nextScope || nextScope === activeScope) {
        return;
      }

      activeScope = nextScope;
      entries = [];
      activeIndex = 0;
      applyFilter();
      render();
      void loadEntries();
    });

    refresh.addEventListener('click', () => {
      void loadEntries();
    });

    list.addEventListener('click', (event) => {
      if (loading) return;
      const row = (event.target as HTMLElement | null)?.closest<HTMLElement>('[role="option"]');
      const entry = row ? visible[Number(row.dataset.index)] : undefined;
      if (entry) {
        close(entry);
      }
    });

    overlay.addEventListener('click', (event) => {
      const target = event.target as HTMLElement | null;
      if (target === overlay || target?.closest('[data-role="cancel"]')) {
        close(null);
      }
    });

    document.addEventListener('keydown', onKeyDown, true);
    document.body.appendChild(overlay);
    search.focus();
    void loadEntries();
  });
}

function getProviderLabel(provider: ResumeProvider, customLabel?: string | null): string {
  if (provider === 'claude') return t('sessionLauncher.claudeTitle');
  if (provider === 'codex') return t('sessionLauncher.codexTitle');
  return customLabel?.trim() || provider;
}

function normalizeComparableDirectory(path: string): string {
  let normalized = path.trim().replace(/\\/g, '/');
  if (/^\/[A-Za-z]:(?:\/|$)/.test(normalized)) {
    normalized = normalized.slice(1);
  }
  return normalized.replace(/\/+$/, '').toLowerCase();
}

function normalizeDisplayDirectory(path: string): string {
  const trimmed = path.trim();
  if (/^\/[A-Za-z]:(?:\/|\\|$)/.test(trimmed)) {
    return trimmed.slice(1).replace(/\//g, '\\');
  }
  return trimmed;
}

function mapAgentSessionEntry(
  item: { sessionId: string; cwd: string; title?: string | null; updatedAt?: string | null },
  provider: string,
  workingDirectory: string | null,
  targetDir: string | null,
): ProviderResumeCatalogEntryDto | null {
  if (!item.sessionId) return null;
  const itemDir = normalizeDisplayDirectory(item.cwd);
  if (targetDir && itemDir && normalizeComparableDirectory(itemDir) !== targetDir) {
    return null;
  }
  return {
    provider,
    sessionId: item.sessionId,
    workingDirectory: itemDir || workingDirectory || '',
    title: item.title?.trim() || item.sessionId,
    previewText: null,
    updatedAtUtc: item.updatedAt ?? '',
  };
}

function parseEntryTimestamp(value: string): number {
  const parsed = value ? Date.parse(value) : 0;
  return Number.isNaN(parsed) ? 0 : parsed;
}

async function loadAgentSessionEntries(
  sessionId: string,
  provider: string,
  workingDirectory: string | null,
  scope: ProviderResumeScope,
): Promise<ProviderResumeCatalogEntryDto[]> {
  const targetDir =
    scope === 'current' && workingDirectory ? normalizeComparableDirectory(workingDirectory) : null;
  const collected: ProviderResumeCatalogEntryDto[] = [];
  const seen = new Set<string>();
  let cursor: string | null = null;
  for (let page = 0; page < 4 && collected.length < 60; page += 1) {
    const response = await listAppServerControlSessions(sessionId, {
      cwd: scope === 'current' ? workingDirectory : null,
      cursor,
    });
    for (const item of response.sessions) {
      if (seen.has(item.sessionId)) continue;
      const mapped = mapAgentSessionEntry(item, provider, workingDirectory, targetDir);
      if (!mapped) continue;
      seen.add(item.sessionId);
      collected.push(mapped);
      if (collected.length >= 60) break;
    }
    if (!response.nextCursor) break;
    cursor = response.nextCursor;
  }

  return collected.sort(
    (a, b) => parseEntryTimestamp(b.updatedAtUtc) - parseEntryTimestamp(a.updatedAtUtc),
  );
}

function formatAbsolute(value: string, formatter: Intl.DateTimeFormat): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? '' : formatter.format(date);
}
