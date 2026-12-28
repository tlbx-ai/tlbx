import type {
  AppServerControlHistorySnapshot,
  AppServerControlUsageSummary,
  UsageHistoryResponse,
} from '../../api/types';
import { getAppServerControlUsage, getUsageHistory } from '../../api/client';
import { $activeSessionId, getSession } from '../../stores';
import { reconcileKeyedChildren } from '../../utils/domReconcile';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { getCurrentLocale, t } from '../i18n';
import { renderUsageHistoryView, renderUsageView } from './usageView';

export type SessionDetailsSection = 'status' | 'usage' | 'history' | 'help';
export type SessionTool =
  | 'status'
  | 'usage'
  | 'history'
  | 'resume'
  | 'compact'
  | 'goal'
  | 'help'
  | 'handoff'
  | 'automate'
  | 'fork'
  | 'btw'
  | 'rewind'
  | 'rename'
  | 'clear'
  | 'model'
  | 'effort'
  | 'fast';
export interface AgentCommand {
  name: string;
  description: string;
  inputHint?: string | null | undefined;
  local: boolean;
  acceptsArgs?: boolean;
  requiresArgs?: boolean;
}
interface SessionView {
  snapshot: AppServerControlHistorySnapshot;
  connected: boolean;
  suggestion?: string | undefined;
  dismissed?: boolean;
  suggestionTurnId?: string | null | undefined;
  activity?: AppServerControlUsageSummary['activity'];
  refreshing: boolean;
  error: string;
}
interface DetailRow {
  key: string;
  label: string;
  value: string;
}
const views = new Map<string, SessionView>();
const triggers = new Map<string, HTMLButtonElement>();
let actionHandler:
  ((sessionId: string, action: SessionTool, args?: string) => void | Promise<void>) | null = null;
let opened: {
  sessionId: string;
  section: SessionDetailsSection;
  dialog: HTMLDialogElement;
  release: () => void;
} | null = null;
type UsageHistoryState =
  | { days: number; phase: 'loading' }
  | { days: number; phase: 'ready'; data: UsageHistoryResponse }
  | { days: number; phase: 'failed'; error: string };

export function createUsageHistoryLoader(render: () => void) {
  let current: UsageHistoryState = { days: 30, phase: 'loading' };
  return {
    get state(): UsageHistoryState {
      return current;
    },
    async load(days = current.days): Promise<void> {
      const request = { days, phase: 'loading' } as const;
      current = request;
      render();
      try {
        const data = await getUsageHistory(days);
        if (current !== request) return;
        current = { days, phase: 'ready', data };
      } catch (error) {
        if (current !== request) return;
        current = {
          days,
          phase: 'failed',
          error: error instanceof Error ? error.message : String(error),
        };
      }
      render();
    },
  };
}

const usageHistory = createUsageHistoryLoader(renderDetails);

export function releaseHiddenAgentSessionToolSnapshot(sessionId: string): void {
  if (opened?.sessionId === sessionId) return;
  views.delete(sessionId);
}

export function sessionToolText(key: string): string {
  return t(`agentSession.${key}`);
}

export function setAgentSessionActionHandler(handler: typeof actionHandler): void {
  actionHandler = handler;
}

export function selectOpenAgentSession(
  provider: string,
  threadId: string,
  select: (sessionId: string) => void,
): boolean {
  for (const [sessionId, view] of views) {
    if (
      view.snapshot.provider === provider &&
      view.snapshot.thread.threadId === threadId &&
      getSession(sessionId)
    ) {
      select(sessionId);
      return true;
    }
  }
  return false;
}

export function hasNativeMidTurnSteer(sessionId: string): boolean {
  return views.get(sessionId)?.snapshot.session.supportsNativeMidTurnSteer === true;
}

export function getAgentSessionResumeCapability(sessionId: string): {
  supported: boolean;
  agentName: string | null;
} {
  const snapshot = views.get(sessionId)?.snapshot;
  const provider = snapshot?.provider;
  const agentName = snapshot?.session.agentName?.trim() || null;
  if (provider === 'codex' || provider === 'claude' || provider === 'opencode') {
    return { supported: true, agentName };
  }
  const supported = Boolean(
    snapshot?.session.supportsSessionList && snapshot.session.supportsSessionResume,
  );
  return { supported, agentName };
}

function appendBuiltinProviderCommands(
  commands: AgentCommand[],
  sessionId: string,
  snapshot: AppServerControlHistorySnapshot | undefined,
): void {
  if (snapshot?.provider === 'codex' || snapshot?.provider === 'claude') {
    commands.push(
      { name: 'resume', description: sessionToolText('command.resume'), local: true },
      {
        name: 'compact',
        description: sessionToolText('command.compact'),
        inputHint: '[focus instructions]',
        local: true,
        acceptsArgs: true,
      },
      { name: 'goal', description: sessionToolText('command.goal'), local: true },
    );
    return;
  }
  if (getAgentSessionResumeCapability(sessionId).supported) {
    commands.push({
      name: 'resume',
      description: sessionToolText('command.resume'),
      local: true,
    });
  }
  const supportsCompact =
    snapshot?.provider === 'opencode' ||
    Boolean(
      snapshot?.session.availableCommands?.some(
        (c) => c.name.replace(/^\/+/, '').toLowerCase() === 'compact',
      ),
    );
  if (supportsCompact) {
    commands.push({
      name: 'compact',
      description: sessionToolText('command.compact'),
      inputHint: '[focus instructions]',
      local: true,
      acceptsArgs: true,
    });
  }
}

function appendProviderCommands(
  commands: AgentCommand[],
  sessionId: string,
  snapshot: AppServerControlHistorySnapshot | undefined,
): void {
  appendBuiltinProviderCommands(commands, sessionId, snapshot);
  for (const command of snapshot?.session.availableCommands ?? []) {
    const name = command.name.replace(/^\/+/, '');
    if (!commands.some((entry) => entry.name.toLowerCase() === name.toLowerCase())) {
      commands.push({
        name,
        description: command.description ?? '',
        inputHint: command.inputHint,
        local: snapshot?.provider === 'grok' && name.toLowerCase() === 'context',
      });
    }
  }
}

export function getAgentSessionCommands(sessionId: string): AgentCommand[] {
  const snapshot = views.get(sessionId)?.snapshot;
  const commands: AgentCommand[] = [
    {
      name: 'btw',
      description: sessionToolText('command.btw'),
      inputHint: '<question>',
      local: true,
      acceptsArgs: true,
      requiresArgs: true,
    },
    {
      name: 'fork',
      description: sessionToolText('command.fork'),
      inputHint: '[title]',
      local: true,
      acceptsArgs: true,
    },
    { name: 'usage', description: sessionToolText('command.usage'), local: true },
    { name: 'history', description: sessionToolText('command.history'), local: true },
    { name: 'status', description: sessionToolText('command.status'), local: true },
    { name: 'help', description: sessionToolText('command.help'), local: true },
    { name: 'handoff', description: sessionToolText('command.handoff'), local: true },
    { name: 'automate', description: sessionToolText('command.automate'), local: true },
    {
      name: 'rename',
      description: sessionToolText('command.rename'),
      inputHint: '<title>',
      local: true,
      acceptsArgs: true,
      requiresArgs: true,
    },
    { name: 'clear', description: sessionToolText('command.clear'), local: true },
    {
      name: 'rewind',
      description: sessionToolText('command.rewind'),
      inputHint: '[redo]',
      local: true,
      acceptsArgs: true,
    },
    {
      name: 'model',
      description: sessionToolText('command.model'),
      inputHint: '[model]',
      local: true,
      acceptsArgs: true,
    },
    {
      name: 'effort',
      description: sessionToolText('command.effort'),
      inputHint: '[low|medium|high|max]',
      local: true,
      acceptsArgs: true,
    },
    {
      name: 'fast',
      description: sessionToolText('command.fast'),
      inputHint: '[on|off]',
      local: true,
      acceptsArgs: true,
    },
  ];
  appendProviderCommands(commands, sessionId, snapshot);
  return commands;
}

let suggestionChanged: ((sessionId: string) => void) | undefined;

export function onPromptSuggestionChanged(handler: (sessionId: string) => void): void {
  suggestionChanged = handler;
}

export function getPromptSuggestion(sessionId: string): string | undefined {
  const view = views.get(sessionId);
  return view?.connected && !view.dismissed ? view.suggestion : undefined;
}

export function dismissPromptSuggestion(sessionId: string): void {
  const view = views.get(sessionId);
  if (view) view.dismissed = true;
}

export function syncAgentSessionTools(
  snapshot: AppServerControlHistorySnapshot,
  connected: boolean,
): void {
  const id = snapshot.sessionId;
  const previous = getPromptSuggestion(id);
  const view: SessionView = views.get(id) ?? { snapshot, connected, refreshing: false, error: '' };
  if (view.snapshot.thread.threadId !== snapshot.thread.threadId) view.activity = null;
  view.snapshot = snapshot;
  view.connected = connected;
  const suggestion =
    snapshot.session.state === 'ready' &&
    snapshot.currentTurn.state !== 'running' &&
    !snapshot.requests.some((request) => request.state === 'open')
      ? snapshot.session.promptSuggestion?.trim() || undefined
      : undefined;
  if (suggestion !== view.suggestion || view.suggestionTurnId !== snapshot.currentTurn.turnId)
    view.dismissed = false;
  view.suggestion = suggestion;
  view.suggestionTurnId = snapshot.currentTurn.turnId;
  views.set(id, view);
  if (previous !== getPromptSuggestion(id)) suggestionChanged?.(id);
  updateTrigger(snapshot.sessionId);
  if (opened?.sessionId === snapshot.sessionId) renderDetails();
}

export function removeAgentSessionTools(sessionId: string): void {
  views.delete(sessionId);
  suggestionChanged?.(sessionId);
  triggers.get(sessionId)?.remove();
  triggers.delete(sessionId);
  if (opened?.sessionId === sessionId) closeAgentSessionDetails();
}

export function createAgentSessionInfoButton(sessionId: string): HTMLButtonElement {
  let button = triggers.get(sessionId);
  if (!button) {
    button = document.createElement('button');
    button.type = 'button';
    button.className = 'agent-session-info-trigger';
    button.setAttribute('aria-haspopup', 'dialog');
    button.addEventListener('click', () => {
      openAgentSessionDetails(sessionId, 'usage');
    });
    triggers.set(sessionId, button);
  }
  updateTrigger(sessionId);
  return button;
}

function updateTrigger(sessionId: string): void {
  const button = triggers.get(sessionId);
  if (!button) return;
  const view = views.get(sessionId);
  const usage = view?.snapshot.session.usage;
  const percent = contextPercent(usage);
  button.textContent = `${sessionToolText('context')}${percent === null ? '' : ` ${percent}%`} ⓘ`;
  button.title = sessionToolText('title');
  button.setAttribute('aria-label', sessionToolText('title'));
  button.disabled = !view;
  button.setAttribute('aria-expanded', String(opened?.sessionId === sessionId));
}

function contextPercent(usage: AppServerControlUsageSummary | null | undefined): number | null {
  if (usage?.contextUsedTokens == null || !usage.contextWindowTokens) return null;
  return Math.round((usage.contextUsedTokens / usage.contextWindowTokens) * 100);
}

export function closeAgentSessionDetails(): void {
  if (!opened) return;
  const { dialog, release, sessionId } = opened;
  opened = null;
  release();
  dialog.close();
  dialog.remove();
  updateTrigger(sessionId);
}

export function openAgentSessionDetails(
  sessionId: string,
  section: SessionDetailsSection = 'usage',
): void {
  if ($activeSessionId.get() !== sessionId || !views.has(sessionId)) return;
  if (opened?.sessionId === sessionId) {
    opened.section = section;
    renderDetails();
    if (section === 'usage') void refreshUsage(sessionId);
    else if (section === 'history') void usageHistory.load();
    return;
  }
  closeAgentSessionDetails();
  const dialog = document.createElement('dialog');
  dialog.className = 'agent-session-details';
  dialog.setAttribute('aria-labelledby', 'agent-session-details-title');
  const title = document.createElement('h2');
  title.id = 'agent-session-details-title';
  title.textContent = sessionToolText('title');
  const close = document.createElement('button');
  close.type = 'button';
  close.className = 'agent-session-close';
  close.textContent = '×';
  close.setAttribute('aria-label', sessionToolText('close'));
  close.addEventListener('click', closeAgentSessionDetails);
  const header = document.createElement('header');
  header.append(title, close);
  const tabs = document.createElement('div');
  tabs.className = 'agent-session-tabs';
  tabs.setAttribute('role', 'tablist');
  for (const tab of ['usage', 'history', 'status', 'help'] as const) {
    const button = document.createElement('button');
    button.type = 'button';
    button.dataset.section = tab;
    button.setAttribute('role', 'tab');
    button.id = `agent-session-tab-${tab}`;
    button.setAttribute('aria-controls', 'agent-session-detail-panel');
    button.textContent = sessionToolText(`tab.${tab}`);
    button.addEventListener('click', () => {
      openAgentSessionDetails(sessionId, tab);
    });
    tabs.append(button);
  }
  tabs.addEventListener('keydown', (event) => {
    const buttons = [...tabs.querySelectorAll<HTMLButtonElement>('button')];
    const index = buttons.indexOf(document.activeElement as HTMLButtonElement);
    const next = {
      ArrowRight: (index + 1) % buttons.length,
      ArrowLeft: (index + buttons.length - 1) % buttons.length,
      Home: 0,
      End: buttons.length - 1,
    }[event.key];
    if (next === undefined) return;
    event.preventDefault();
    buttons[next]?.click();
    buttons[next]?.focus();
  });
  const content = document.createElement('div');
  content.className = 'agent-session-content';
  content.setAttribute('role', 'tabpanel');
  content.id = 'agent-session-detail-panel';
  const rows = document.createElement('dl');
  rows.className = 'agent-session-rows';
  const usageView = document.createElement('div');
  usageView.className = 'agent-usage-view';
  const commands = document.createElement('div');
  commands.className = 'agent-session-command-list';
  const notice = document.createElement('p');
  notice.className = 'agent-session-notice';
  notice.setAttribute('role', 'status');
  content.append(rows, usageView, commands, notice);
  const footer = document.createElement('footer');
  const footerMeta = document.createElement('span');
  footerMeta.className = 'agent-session-footer-meta';
  const refresh = document.createElement('button');
  refresh.type = 'button';
  refresh.className = 'agent-session-refresh-btn';
  refresh.dataset.action = 'refresh';
  refresh.innerHTML = `<svg class="agent-session-refresh-icon" viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M13.5 8a5.5 5.5 0 1 1-1.4-3.67"/><path d="M13.5 2.5v3h-3"/></svg><span>${sessionToolText('refresh')}</span>`;
  refresh.addEventListener('click', () => {
    if (opened?.section === 'history') void usageHistory.load();
    else void refreshUsage(sessionId);
  });
  footer.append(footerMeta, refresh);
  dialog.append(header, tabs, content, footer);
  dialog.addEventListener('cancel', (event) => {
    event.preventDefault();
    closeAgentSessionDetails();
  });
  dialog.addEventListener('click', (event) => {
    if (event.target !== dialog) return;
    const bounds = dialog.getBoundingClientRect();
    if (
      event.clientX < bounds.left ||
      event.clientX > bounds.right ||
      event.clientY < bounds.top ||
      event.clientY > bounds.bottom
    )
      closeAgentSessionDetails();
  });
  document.body.append(dialog);
  opened = {
    sessionId,
    section,
    dialog,
    release: registerBackButtonLayer(closeAgentSessionDetails),
  };
  dialog.showModal();
  renderDetails();
  updateTrigger(sessionId);
  tabs.querySelector<HTMLButtonElement>(`[data-section="${section}"]`)?.focus();
  if (section === 'usage') void refreshUsage(sessionId);
  else if (section === 'history') void usageHistory.load();
}

async function refreshUsage(sessionId: string): Promise<void> {
  const view = views.get(sessionId);
  if (!view || view.refreshing) return;
  const threadId = view.snapshot.thread.threadId;
  view.refreshing = true;
  view.error = '';
  renderDetails();
  try {
    const usage = await getAppServerControlUsage(sessionId);
    if (views.get(sessionId) !== view || view.snapshot.thread.threadId !== threadId) return;
    view.activity = usage.activity;
    view.snapshot = { ...view.snapshot, session: { ...view.snapshot.session, usage } };
    updateTrigger(sessionId);
  } catch (error) {
    if (views.get(sessionId) === view)
      view.error = error instanceof Error ? error.message : String(error);
  } finally {
    view.refreshing = false;
    if (opened?.sessionId === sessionId) renderDetails();
  }
}

function statusRows(view: SessionView): DetailRow[] {
  const snapshot = view.snapshot;
  const settings = snapshot.quickSettings;
  return [
    {
      key: 'provider',
      label: sessionToolText('provider'),
      value: snapshot.session.agentName || snapshot.provider,
    },
    {
      key: 'model',
      label: sessionToolText('model'),
      value: settings.model || sessionToolText('notReported'),
    },
    {
      key: 'effort',
      label: sessionToolText('effort'),
      value: settings.effort || sessionToolText('notReported'),
    },
    { key: 'permissions', label: sessionToolText('permissions'), value: settings.permissionMode },
    { key: 'plan', label: sessionToolText('plan'), value: settings.planMode },
    {
      key: 'fast',
      label: sessionToolText('fast'),
      value: settings.fastMode ?? sessionToolText('notReported'),
    },
    {
      key: 'directory',
      label: sessionToolText('directory'),
      value: getSession(snapshot.sessionId)?.currentDirectory || sessionToolText('notReported'),
    },
    {
      key: 'connection',
      label: sessionToolText('connection'),
      value: sessionToolText(view.connected ? 'connected' : 'reconnecting'),
    },
    {
      key: 'state',
      label: sessionToolText('state'),
      value: snapshot.session.stateLabel || snapshot.session.state,
    },
    { key: 'thread', label: sessionToolText('conversation'), value: snapshot.thread.threadId },
  ];
}

function patchDetailRow(element: HTMLElement, row: DetailRow): void {
  const label = element.querySelector('dt');
  const value = element.querySelector('dd');
  if (label) label.textContent = row.label;
  if (value) value.textContent = row.value;
  element.dataset.field = row.key;
}

function detailNotice(view: SessionView, section: string): string {
  if (section === 'usage') return view.error;
  if (view.error) return view.error;
  return '';
}

function syncUsageFooter(dialog: HTMLDialogElement, view: SessionView, isUsage: boolean): void {
  const refresh = dialog.querySelector<HTMLButtonElement>('[data-action="refresh"]');
  const footerMeta = dialog.querySelector<HTMLElement>('.agent-session-footer-meta');
  if (refresh) {
    refresh.hidden = !isUsage;
    refresh.disabled = view.refreshing;
    refresh.dataset.loading = view.refreshing ? 'true' : 'false';
  }
  if (footerMeta) {
    const checkedAt = view.snapshot.session.usage?.limitsCheckedAt;
    footerMeta.hidden = !isUsage;
    footerMeta.textContent =
      isUsage && checkedAt
        ? `${sessionToolText('checked')} · ${new Date(checkedAt).toLocaleTimeString(getCurrentLocale())}`
        : '';
  }
}

function renderUsageOrHistory(
  usageHost: HTMLElement,
  section: SessionDetailsSection,
  view: SessionView,
): void {
  if (section === 'usage') {
    renderUsageView(
      usageHost,
      { ...view.snapshot.session.usage, activity: view.activity ?? null },
      view.refreshing,
      view.error,
      sessionToolText,
      view.snapshot.quickSettings,
    );
    return;
  }
  if (section === 'history') {
    const history = usageHistory.state;
    renderUsageHistoryView(
      usageHost,
      history.phase === 'ready' ? history.data : null,
      history.phase === 'loading',
      history.phase === 'failed' ? history.error : '',
      history.days,
      (nextDays) => {
        if (usageHistory.state.days !== nextDays) void usageHistory.load(nextDays);
      },
      sessionToolText,
    );
    return;
  }
  usageHost.replaceChildren();
}

function renderDetails(): void {
  if (!opened) return;
  const { sessionId, section, dialog } = opened;
  const view = views.get(sessionId);
  if (!view) {
    closeAgentSessionDetails();
    return;
  }
  for (const button of dialog.querySelectorAll<HTMLButtonElement>('[data-section]')) {
    const selected = button.dataset.section === section;
    button.setAttribute('aria-selected', String(selected));
    button.tabIndex = selected ? 0 : -1;
  }
  const panel = dialog.querySelector('[role=tabpanel]');
  if (panel) panel.setAttribute('aria-labelledby', `agent-session-tab-${section}`);
  const host = dialog.querySelector<HTMLDListElement>('.agent-session-rows');
  const usageHost = dialog.querySelector<HTMLElement>('.agent-usage-view');
  const commands = dialog.querySelector<HTMLElement>('.agent-session-command-list');
  const notice = dialog.querySelector<HTMLElement>('.agent-session-notice');
  if (!host || !usageHost || !commands || !notice) return;

  const isUsageOrHistory = section === 'usage' || section === 'history';
  host.hidden = section !== 'status';
  usageHost.hidden = !isUsageOrHistory;
  commands.hidden = section !== 'help';

  reconcileKeyedChildren(host, section === 'status' ? statusRows(view) : [], {
    key: (row) => row.key,
    create: () => {
      const row = document.createElement('div');
      row.append(document.createElement('dt'), document.createElement('dd'));
      return row;
    },
    patch: patchDetailRow,
  });

  renderUsageOrHistory(usageHost, section, view);

  reconcileKeyedChildren(commands, section === 'help' ? getAgentSessionCommands(sessionId) : [], {
    key: (command) => command.name,
    create: (command) => {
      const button = document.createElement('button');
      button.type = 'button';
      button.addEventListener('click', () => {
        closeAgentSessionDetails();
        if (command.local && !command.requiresArgs) {
          void actionHandler?.(sessionId, command.name as SessionTool);
        } else {
          window.dispatchEvent(
            new CustomEvent('tlbx:insert-agent-command', {
              detail: { sessionId, text: `/${command.name} ` },
            }),
          );
        }
      });
      return button;
    },
    patch: (button, command) => {
      button.textContent = `/${command.name} — ${command.description}`;
    },
  });
  syncUsageFooter(dialog, view, isUsageOrHistory);
  notice.textContent = detailNotice(view, section);
}

if (typeof window !== 'undefined')
  $activeSessionId.subscribe((sessionId) => {
    if (opened && opened.sessionId !== sessionId) closeAgentSessionDetails();
  });
