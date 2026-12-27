import { getGlobalConversations, resumeGlobalConversation } from '../../api/client';
import type {
  AgentHarnessCatalogEntryDto,
  GlobalHistoryEntryDto,
  SessionInfoDto,
} from '../../api/types';
import { $actionGraphsOpen, $globalHistoryOpen, $operatorOpen, $settingsOpen } from '../../stores';
import { getCurrentLocale, t } from '../i18n';
import { formatRelativeAge } from '../history/inputHistoryPanel';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { showDropToast } from '../terminal/fileDrop';

export interface GlobalHistoryViewHandlers {
  onSelectSession: (sessionId: string) => void;
  onResumedSession: (session: SessionInfoDto) => Promise<void> | void;
  onCloseOtherViews?: () => void;
}

class GlobalHistoryWorkspace {
  private readonly root = document.createElement('section');
  private readonly titleEl = document.createElement('h2');
  private readonly subtitleEl = document.createElement('p');
  private readonly searchInput = document.createElement('input');
  private readonly filterBar = document.createElement('div');
  private readonly statusLine = document.createElement('div');
  private readonly listContainer = document.createElement('div');
  private readonly refreshBtn = document.createElement('button');
  private readonly closeBtn = document.createElement('button');

  private handlers: GlobalHistoryViewHandlers | null = null;
  private entries: GlobalHistoryEntryDto[] = [];
  private harnesses: AgentHarnessCatalogEntryDto[] = [];
  private selectedProvider = '';
  private query = '';
  private resumingId: string | null = null;
  private loadSeq = 0;
  private searchTimer: ReturnType<typeof setTimeout> | null = null;
  private removeBackLayer: (() => void) | null = null;

  constructor() {
    this.root.className = 'global-history-workspace';
    this.root.setAttribute('role', 'region');
    this.root.hidden = true;

    const shell = document.createElement('div');
    shell.className = 'global-history-shell';

    const header = document.createElement('header');
    header.className = 'global-history-header';

    const titleGroup = document.createElement('div');
    titleGroup.className = 'global-history-title-group';
    this.titleEl.className = 'global-history-title';
    this.subtitleEl.className = 'global-history-subtitle';
    titleGroup.append(this.titleEl, this.subtitleEl);

    const actions = document.createElement('div');
    actions.className = 'global-history-header-actions';

    this.refreshBtn.type = 'button';
    this.refreshBtn.className = 'global-history-action-btn';
    this.refreshBtn.addEventListener('click', () => {
      void this.load();
    });

    this.closeBtn.type = 'button';
    this.closeBtn.className = 'global-history-action-btn global-history-close-btn';
    this.closeBtn.addEventListener('click', () => {
      this.close();
    });

    actions.append(this.refreshBtn, this.closeBtn);
    header.append(titleGroup, actions);

    const toolbar = document.createElement('div');
    toolbar.className = 'global-history-toolbar';

    this.searchInput.type = 'search';
    this.searchInput.className = 'global-history-search';
    this.searchInput.addEventListener('input', () => {
      this.query = this.searchInput.value;
      if (this.searchTimer !== null) {
        clearTimeout(this.searchTimer);
      }
      this.searchTimer = setTimeout(() => {
        this.searchTimer = null;
        void this.load();
      }, 160);
    });
    this.searchInput.addEventListener('keydown', (event) => {
      if (event.key === 'Escape') {
        event.stopPropagation();
        if (this.searchInput.value) {
          this.searchInput.value = '';
          this.query = '';
          void this.load();
        } else {
          this.close();
        }
      }
    });

    this.filterBar.className = 'global-history-filters';
    this.filterBar.setAttribute('role', 'tablist');
    toolbar.append(this.searchInput, this.filterBar);

    this.statusLine.className = 'global-history-status';
    this.statusLine.setAttribute('role', 'status');

    this.listContainer.className = 'global-history-list';
    this.listContainer.setAttribute('role', 'list');

    shell.append(header, toolbar, this.statusLine, this.listContainer);
    this.root.appendChild(shell);
    this.syncTranslations();
  }

  private syncTranslations(): void {
    this.root.setAttribute('aria-label', t('globalHistory.title'));
    this.titleEl.textContent = t('globalHistory.title');
    this.subtitleEl.textContent = t('globalHistory.subtitle');
    this.refreshBtn.textContent = t('globalHistory.refresh');
    this.closeBtn.textContent = t('globalHistory.close');
    const searchPlaceholder = t('globalHistory.searchPlaceholder');
    this.searchInput.placeholder = searchPlaceholder;
    this.searchInput.setAttribute('aria-label', searchPlaceholder);
  }

  mount(handlers: GlobalHistoryViewHandlers): void {
    this.handlers = handlers;
    const host = document.querySelector('.terminals-area');
    if (host && !this.root.parentElement) {
      host.appendChild(this.root);
    }

    const navBtn = document.getElementById('btn-global-history');
    navBtn?.addEventListener('click', () => {
      if ($globalHistoryOpen.get()) {
        this.close();
      } else {
        this.open();
      }
    });

    $globalHistoryOpen.subscribe((open) => {
      navBtn?.classList.toggle('active', open);
    });

    for (const store of [$settingsOpen, $operatorOpen, $actionGraphsOpen]) {
      store.subscribe((open) => {
        if (open && $globalHistoryOpen.get()) {
          this.close();
        }
      });
    }
  }

  open(): void {
    this.handlers?.onCloseOtherViews?.();
    this.syncTranslations();
    $globalHistoryOpen.set(true);
    this.root.hidden = false;
    this.root.parentElement?.classList.add('global-history-open');
    const emptyState = document.getElementById('empty-state');
    if (emptyState) {
      emptyState.classList.add('hidden');
    }

    this.removeBackLayer?.();
    this.removeBackLayer = registerBackButtonLayer(() => {
      if (!$globalHistoryOpen.get()) return false;
      this.close();
      return true;
    });

    void this.load();
    requestAnimationFrame(() => {
      this.searchInput.focus();
    });
  }

  close(): void {
    this.loadSeq++;
    if (this.searchTimer !== null) clearTimeout(this.searchTimer);
    this.searchTimer = null;
    if (!$globalHistoryOpen.get() && this.root.hidden) {
      return;
    }
    $globalHistoryOpen.set(false);
    this.root.hidden = true;
    this.root.parentElement?.classList.remove('global-history-open');
    this.removeBackLayer?.();
    this.removeBackLayer = null;
  }

  private async load(): Promise<void> {
    const seq = ++this.loadSeq;
    this.refreshBtn.disabled = true;
    this.statusLine.textContent = t('globalHistory.loading');

    try {
      const response = await getGlobalConversations({
        q: this.query || null,
        provider: this.selectedProvider || null,
        includeExternal: true,
        limit: 120,
      });
      if (seq !== this.loadSeq) {
        return;
      }
      this.entries = response.entries;
      this.harnesses = response.harnesses;
      this.renderFilters();
      this.renderList();
      this.statusLine.textContent =
        this.entries.length === 1
          ? t('globalHistory.countSingle')
          : t('globalHistory.countMany').replace('{count}', String(this.entries.length));
    } catch (error) {
      if (seq !== this.loadSeq) {
        return;
      }
      const message = error instanceof Error ? error.message : t('globalHistory.loadError');
      this.statusLine.textContent = message;
      this.listContainer.replaceChildren();
    } finally {
      if (seq === this.loadSeq) {
        this.refreshBtn.disabled = false;
      }
    }
  }

  private renderFilters(): void {
    this.filterBar.replaceChildren();

    const makeChip = (profile: string, label: string) => {
      const chip = document.createElement('button');
      chip.type = 'button';
      chip.className = 'global-history-filter-chip';
      chip.classList.toggle('active', this.selectedProvider === profile);
      chip.setAttribute('role', 'tab');
      chip.setAttribute('aria-selected', String(this.selectedProvider === profile));
      chip.textContent = label;
      chip.addEventListener('click', () => {
        if (this.selectedProvider === profile) return;
        this.selectedProvider = profile;
        this.renderFilters();
        void this.load();
      });
      return chip;
    };

    this.filterBar.appendChild(makeChip('', t('globalHistory.filterAll')));
    for (const harness of this.harnesses) {
      this.filterBar.appendChild(makeChip(harness.profile, harness.name));
    }
  }

  private renderList(): void {
    this.listContainer.replaceChildren();

    if (this.entries.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'global-history-empty';
      empty.textContent = this.query ? t('globalHistory.emptySearch') : t('globalHistory.empty');
      this.listContainer.appendChild(empty);
      return;
    }

    const absFormatter = new Intl.DateTimeFormat(getCurrentLocale(), {
      dateStyle: 'medium',
      timeStyle: 'short',
    });

    for (const entry of this.entries) {
      this.listContainer.appendChild(this.renderEntryRow(entry, absFormatter));
    }
  }

  private renderEntryRow(
    entry: GlobalHistoryEntryDto,
    absFormatter: Intl.DateTimeFormat,
  ): HTMLButtonElement {
    const row = document.createElement('button');
    row.type = 'button';
    row.className = 'global-history-row';
    row.setAttribute('role', 'listitem');
    const isResuming = this.resumingId === entry.conversationId;
    row.disabled = this.resumingId !== null;
    row.classList.toggle('is-resuming', isResuming);

    const top = document.createElement('div');
    top.className = 'global-history-row-top';
    top.append(this.buildEntryBadges(entry), this.buildEntryTime(entry, absFormatter));

    const bottom = document.createElement('div');
    bottom.className = 'global-history-row-bottom';
    const cwdEl = document.createElement('span');
    cwdEl.className = 'global-history-cwd';
    cwdEl.textContent = entry.workingDirectory || '—';
    cwdEl.title = entry.workingDirectory || '';

    const actionLabel = document.createElement('span');
    actionLabel.className = 'global-history-row-cta';
    actionLabel.textContent = isResuming
      ? t('globalHistory.resuming')
      : entry.activeSessionId
        ? t('globalHistory.openActive')
        : t('globalHistory.resumeAction');

    bottom.append(cwdEl, actionLabel);
    row.append(top, this.buildEntryTopics(entry), bottom);
    row.addEventListener('click', () => {
      void this.handleSelectEntry(entry);
    });
    return row;
  }

  private buildEntryBadges(entry: GlobalHistoryEntryDto): HTMLElement {
    const badges = document.createElement('div');
    badges.className = 'global-history-badges';

    const harnessBadge = document.createElement('span');
    harnessBadge.className = 'global-history-harness-badge';
    harnessBadge.textContent = entry.resumeProviderName || entry.resumeProvider;
    badges.appendChild(harnessBadge);

    if (entry.resumeModel) {
      const modelBadge = document.createElement('span');
      modelBadge.className = 'global-history-model-badge';
      modelBadge.textContent = entry.resumeModel;
      badges.appendChild(modelBadge);
    }

    const trail = buildSegmentTrail(entry);
    if (trail) {
      const trailEl = document.createElement('span');
      trailEl.className = 'global-history-trail-badge';
      trailEl.textContent = trail;
      trailEl.title = t('globalHistory.handoffTrailTooltip').replace(
        '{count}',
        String(entry.segments.length),
      );
      badges.appendChild(trailEl);
    }

    if (entry.activeSessionId) {
      const active = document.createElement('span');
      active.className = 'global-history-active-badge';
      active.textContent = t('globalHistory.activeBadge');
      badges.appendChild(active);
    }

    return badges;
  }

  private buildEntryTime(
    entry: GlobalHistoryEntryDto,
    absFormatter: Intl.DateTimeFormat,
  ): HTMLElement {
    const timeEl = document.createElement('span');
    timeEl.className = 'global-history-time';
    const updatedMs = Date.parse(entry.updatedAtUtc);
    if (Number.isFinite(updatedMs)) {
      timeEl.textContent = formatRelativeAge(entry.updatedAtUtc);
      timeEl.title = absFormatter.format(new Date(updatedMs));
    }
    return timeEl;
  }

  private buildEntryTopics(entry: GlobalHistoryEntryDto): HTMLElement {
    const topics = document.createElement('div');
    topics.className = 'global-history-topics';

    const tlbxTopic = entry.tlbxTopic?.trim() || '';
    const agentTopic = entry.agentTopic?.trim() || '';
    const preview = entry.previewText?.trim() || '';
    const showBothTopics =
      Boolean(tlbxTopic) &&
      Boolean(agentTopic) &&
      agentTopic.toLowerCase() !== tlbxTopic.toLowerCase();

    const primaryLine = document.createElement('div');
    primaryLine.className = 'global-history-topic-primary';
    if (showBothTopics) {
      const tag = document.createElement('span');
      tag.className = 'global-history-topic-tag global-history-topic-tag-tlbx';
      tag.textContent = 'tlbx';
      primaryLine.appendChild(tag);
    }
    const primaryText = document.createElement('span');
    primaryText.textContent = tlbxTopic || agentTopic || preview || t('globalHistory.untitled');
    primaryLine.appendChild(primaryText);
    topics.appendChild(primaryLine);

    if (showBothTopics) {
      const secondaryLine = document.createElement('div');
      secondaryLine.className = 'global-history-topic-secondary';
      const tag = document.createElement('span');
      tag.className = 'global-history-topic-tag global-history-topic-tag-agent';
      tag.textContent = t('globalHistory.agentTopicLabel');
      const text = document.createElement('span');
      text.textContent = agentTopic;
      secondaryLine.append(tag, text);
      topics.appendChild(secondaryLine);
    }

    return topics;
  }

  private async handleSelectEntry(entry: GlobalHistoryEntryDto): Promise<void> {
    if (this.resumingId !== null) {
      return;
    }

    if (entry.activeSessionId) {
      this.close();
      this.handlers?.onSelectSession(entry.activeSessionId);
      return;
    }

    this.resumingId = entry.conversationId;
    this.renderList();
    try {
      const result = await resumeGlobalConversation({
        conversationId: entry.conversationId,
        provider: entry.resumeProvider,
        resumeThreadId: entry.resumeThreadId,
        workingDirectory: entry.workingDirectory,
        tlbxTopic: entry.tlbxTopic ?? null,
        model: entry.resumeModel ?? null,
        effort: entry.resumeEffort ?? null,
        permissionMode: entry.resumePermissionMode ?? null,
        fastMode: entry.resumeFastMode ?? null,
      });

      this.close();
      if (result.alreadyOpen) {
        this.handlers?.onSelectSession(result.session.id);
      } else {
        await this.handlers?.onResumedSession(result.session);
      }
    } catch (error) {
      const message = error instanceof Error ? error.message : t('globalHistory.resumeError');
      showDropToast(message);
    } finally {
      this.resumingId = null;
      if ($globalHistoryOpen.get()) {
        this.renderList();
      }
    }
  }
}

function buildSegmentTrail(entry: GlobalHistoryEntryDto): string | null {
  if (entry.segments.length <= 1) return null;
  const names: string[] = [];
  for (const seg of entry.segments) {
    const name = seg.providerName || seg.provider;
    if (names[names.length - 1] !== name) {
      names.push(name);
    }
  }
  return names.length > 1 ? names.join(' → ') : null;
}

let workspace: GlobalHistoryWorkspace | null = null;

function ensureWorkspace(): GlobalHistoryWorkspace {
  workspace ??= new GlobalHistoryWorkspace();
  return workspace;
}

export function initGlobalHistoryView(
  onSelectSession: (sessionId: string) => void,
  onResumedSession: (session: SessionInfoDto) => Promise<void> | void,
): void {
  ensureWorkspace().mount({ onSelectSession, onResumedSession });
}

export function openGlobalHistoryView(): void {
  ensureWorkspace().open();
}

export function closeGlobalHistoryView(): void {
  workspace?.close();
}
