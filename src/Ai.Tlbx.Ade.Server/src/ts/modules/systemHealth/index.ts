import { bootstrapWorker } from '../../api/client';
import { $activeSessionId, $sessions, setSession } from '../../stores';
import type { Session } from '../../types';
import {
  createAppServerControlTurnRequest,
  submitAppServerControlTurn,
} from '../appServerControl/input';
import {
  buildSelfHealPrompt,
  didUpdateLeaveVersionUnchanged,
  resolveLastUsedAgentProfile,
  type SelfHealContext,
} from './selfHeal';

interface HarnessMcpWiring {
  status: string;
  detail: string;
  configPath?: string | null;
  commandPath?: string | null;
  canRepair: boolean;
}

interface HarnessHealth {
  profile: string;
  name: string;
  protocol: string;
  installed: boolean;
  executablePath?: string | null;
  installedVersion?: string | null;
  latestVersion?: string | null;
  updateAvailable: boolean;
  updateCommand?: string | null;
  dependencyIssue?: string | null;
  mcp: HarnessMcpWiring;
}

interface SystemHealthReport {
  overallStatus: string;
  tlbxVersion: string;
  tlbxLauncherPath: string;
  tlbxUpdateAvailable: boolean;
  tlbxLatestVersion?: string | null;
  workspace?: string | null;
  checkedAtUtc: string;
  harnesses: HarnessHealth[];
}

interface SystemHealthRepairResponse {
  success: boolean;
  message: string;
  configPath?: string | null;
  backupPath?: string | null;
  report?: SystemHealthReport | null;
}

interface SystemHealthUpdateResponse {
  success: boolean;
  message: string;
  command?: string | null;
  output?: string | null;
  beforeVersion?: string | null;
  afterVersion?: string | null;
  executablePath?: string | null;
  versionUnchanged?: boolean;
  report?: SystemHealthReport | null;
}

interface ActiveAction {
  key: string;
  profile: string;
  name: string;
  kind: 'update' | 'repair' | 'self-heal';
  label: string;
}

interface RowFeedback {
  tone: 'ok' | 'warn' | 'error';
  text: string;
  selfHeal?: SelfHealContext;
  selfHealSession?: Session;
  selfHealProfile?: string;
}

const AUTO_SELF_HEAL_STORAGE_KEY = 'tlbx:system-health:auto-self-heal';

let dialogEl: HTMLDialogElement | null = null;
let triggerBtn: HTMLButtonElement | null = null;
let statusDotEl: HTMLSpanElement | null = null;
let refreshBtnEl: HTMLButtonElement | null = null;
let progressBarEl: HTMLDivElement | null = null;
let lastReport: SystemHealthReport | null = null;
let loading = false;
const activeActions = new Map<string, ActiveAction>();
const rowFeedback = new Map<string, RowFeedback>();

function isAutoSelfHealEnabled(): boolean {
  try {
    return localStorage.getItem(AUTO_SELF_HEAL_STORAGE_KEY) !== 'false';
  } catch {
    return true;
  }
}

function setAutoSelfHealEnabled(enabled: boolean): void {
  try {
    localStorage.setItem(AUTO_SELF_HEAL_STORAGE_KEY, enabled ? 'true' : 'false');
  } catch {
    // Ignore storage quota / privacy mode failures.
  }
}

function actionKey(profile: string, kind: ActiveAction['kind']): string {
  return `${profile}:${kind}`;
}

function isActionRunning(profile: string, kind: ActiveAction['kind']): boolean {
  return activeActions.has(actionKey(profile, kind));
}

function hasAnyProfileAction(profile: string): boolean {
  for (const action of activeActions.values()) {
    if (action.profile === profile) return true;
  }
  return false;
}

function hasRunningActions(): boolean {
  return activeActions.size > 0;
}

function getActiveWorkspace(): string | null {
  const activeId = $activeSessionId.get();
  if (!activeId) return null;
  const session = $sessions.get()[activeId];
  return session?.currentDirectory ?? null;
}

function updateTriggerDot(status: string): void {
  if (!statusDotEl || !triggerBtn) return;
  const runningCount = activeActions.size;
  statusDotEl.dataset.status = status;
  statusDotEl.dataset.running = runningCount > 0 ? 'true' : 'false';
  const label =
    runningCount > 0
      ? `System Health: ${runningCount} operation${runningCount === 1 ? '' : 's'} running in background`
      : status === 'error'
        ? 'System Health: issues detected'
        : status === 'warning'
          ? 'System Health: updates or warnings available'
          : 'System Health: all systems healthy';
  triggerBtn.title = label;
  triggerBtn.setAttribute('aria-label', label);
}

function updateHeaderBusyState(): void {
  const busy = loading || hasRunningActions();
  if (progressBarEl) {
    progressBarEl.classList.toggle('is-active', busy);
  }
  if (refreshBtnEl) {
    refreshBtnEl.disabled = loading;
    refreshBtnEl.textContent = loading ? 'Checking…' : 'Refresh';
  }
  updateTriggerDot(lastReport?.overallStatus ?? 'healthy');
}

function applyReport(report: SystemHealthReport): void {
  lastReport = report;
  updateTriggerDot(report.overallStatus);
}

async function fetchHealth(refresh: boolean): Promise<SystemHealthReport | null> {
  const params = new URLSearchParams();
  const ws = getActiveWorkspace();
  if (ws) params.set('workspace', ws);
  if (refresh) params.set('refresh', 'true');
  const qs = params.toString();
  const url = qs ? `/api/system-health?${qs}` : '/api/system-health';

  try {
    const res = await fetch(url, { credentials: 'same-origin' });
    if (!res.ok) return null;
    const report = (await res.json()) as SystemHealthReport;
    applyReport(report);
    return report;
  } catch {
    return null;
  }
}

function openSessionInWorkspace(session: Session): void {
  if (dialogEl?.open) dialogEl.close();
  window.dispatchEvent(new CustomEvent('tlbx:activate-agent-session', { detail: { session } }));
}

async function launchSelfHealSession(
  ctx: SelfHealContext,
  options: { focusSession: boolean },
): Promise<void> {
  const key = actionKey(ctx.profile, 'self-heal');
  if (activeActions.has(key)) return;

  const targetAgent = resolveLastUsedAgentProfile(
    $sessions.get(),
    $activeSessionId.get(),
    lastReport?.harnesses ?? [],
  );
  activeActions.set(key, {
    key,
    profile: ctx.profile,
    name: ctx.harnessName,
    kind: 'self-heal',
    label: `Starting ${targetAgent} self-heal for ${ctx.harnessName}…`,
  });
  renderDialogBody();

  try {
    const { data } = await bootstrapWorker({
      cols: 120,
      rows: 30,
      shell: null,
      workingDirectory: ctx.workspace ?? getActiveWorkspace(),
      agentControlled: false,
      injectGuidance: false,
      profile: targetAgent,
      appServerControlOnly: true,
      launchCommand: null,
      launchDelayMs: 0,
      slashCommands: [],
      slashCommandDelayMs: 0,
    });
    const session = data?.session;
    if (!session) throw new Error('Could not create self-heal agent session.');

    setSession(session);
    const prompt = buildSelfHealPrompt(ctx);
    rowFeedback.set(ctx.profile, {
      tone: 'warn',
      text: `${ctx.message} — Self-Heal started in ${targetAgent}.`,
      selfHeal: ctx,
      selfHealSession: session,
      selfHealProfile: targetAgent,
    });
    if (options.focusSession) {
      openSessionInWorkspace(session);
    }

    // Dispatch the diagnostic prompt immediately (waits for runtime readiness internally if needed).
    void submitAppServerControlTurn(
      session.id,
      createAppServerControlTurnRequest(prompt, [], session.id),
    ).catch((err: unknown) => {
      const reason = err instanceof Error ? err.message : 'Failed to dispatch self-heal prompt.';
      rowFeedback.set(ctx.profile, {
        tone: 'error',
        text: `${ctx.message} — ${reason}`,
        selfHeal: ctx,
        selfHealSession: session,
        selfHealProfile: targetAgent,
      });
      renderDialogBody();
    });
  } catch (err) {
    const reason = err instanceof Error ? err.message : 'Self-Heal launch failed.';
    rowFeedback.set(ctx.profile, {
      tone: 'error',
      text: `${ctx.message} — Self-Heal failed: ${reason}`,
      selfHeal: ctx,
    });
  } finally {
    activeActions.delete(key);
    renderDialogBody();
  }
}

async function repairHarnessMcp(harness: HarnessHealth): Promise<void> {
  const key = actionKey(harness.profile, 'repair');
  if (activeActions.has(key)) return;
  const ws = lastReport?.workspace ?? getActiveWorkspace();

  rowFeedback.delete(harness.profile);
  activeActions.set(key, {
    key,
    profile: harness.profile,
    name: harness.name,
    kind: 'repair',
    label: `Repairing MCP for ${harness.name}…`,
  });
  renderDialogBody();

  try {
    const res = await fetch('/api/system-health/repair-mcp', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ profile: harness.profile, workspace: ws }),
    });
    const data = (await res.json()) as SystemHealthRepairResponse;
    rowFeedback.set(harness.profile, {
      tone: data.success ? 'ok' : 'error',
      text: data.message || (data.success ? 'MCP configuration repaired.' : 'MCP repair failed.'),
    });
    if (data.report) {
      applyReport(data.report);
    } else {
      await fetchHealth(true);
    }
  } catch (err) {
    rowFeedback.set(harness.profile, {
      tone: 'error',
      text: err instanceof Error ? err.message : 'Repair request failed.',
    });
  } finally {
    activeActions.delete(key);
    renderDialogBody();
  }
}

function firstNonNull(...values: Array<string | null | undefined>): string | null {
  for (const value of values) {
    if (value) return value;
  }
  return null;
}

function buildUpdateFailureContext(args: {
  harness: HarnessHealth;
  beforeVersion: string | null;
  expectedLatest: string | null;
  ws: string | null;
  data?: SystemHealthUpdateResponse;
  afterHarness?: HarnessHealth;
  message: string;
  reason: 'failed' | 'version_unchanged';
}): SelfHealContext {
  const { harness, beforeVersion, expectedLatest, ws, data, afterHarness, message, reason } = args;
  return {
    profile: harness.profile,
    harnessName: harness.name,
    beforeVersion: firstNonNull(data?.beforeVersion, beforeVersion),
    afterVersion: firstNonNull(data?.afterVersion, afterHarness?.installedVersion, beforeVersion),
    latestVersion: firstNonNull(afterHarness?.latestVersion, expectedLatest),
    executablePath: firstNonNull(
      data?.executablePath,
      afterHarness?.executablePath,
      harness.executablePath,
    ),
    updateCommand: firstNonNull(data?.command, harness.updateCommand),
    message,
    output: data?.output,
    workspace: ws,
    reason,
  };
}

function formatUpdateFailureMessage(
  data: SystemHealthUpdateResponse,
  versionUnchanged: boolean,
  afterVersion: string | null,
): string {
  if (data.message) return data.message;
  if (versionUnchanged) {
    return `Version is still ${afterVersion ?? 'unchanged'} after update.`;
  }
  return 'Update failed.';
}

function handleUpdateResponse(
  harness: HarnessHealth,
  data: SystemHealthUpdateResponse,
  beforeVersion: string | null,
  expectedLatest: string | null,
  ws: string | null,
): SelfHealContext | null {
  const afterHarness = lastReport?.harnesses.find((h) => h.profile === harness.profile);
  const afterVersion = firstNonNull(data.afterVersion, afterHarness?.installedVersion);
  const versionUnchanged = didUpdateLeaveVersionUnchanged({
    backendFlag: data.versionUnchanged,
    beforeVersion: firstNonNull(data.beforeVersion, beforeVersion),
    afterVersion,
    afterUpdateAvailable: afterHarness?.updateAvailable ?? false,
  });

  if (data.success && !versionUnchanged) {
    rowFeedback.set(harness.profile, {
      tone: 'ok',
      text: data.message || `${harness.name} updated.`,
    });
    return null;
  }

  const message = formatUpdateFailureMessage(data, versionUnchanged, afterVersion);
  const ctx = buildUpdateFailureContext({
    harness,
    beforeVersion,
    expectedLatest,
    ws,
    data,
    ...(afterHarness ? { afterHarness } : {}),
    message,
    reason: versionUnchanged ? 'version_unchanged' : 'failed',
  });
  rowFeedback.set(harness.profile, {
    tone: versionUnchanged ? 'warn' : 'error',
    text: message,
    selfHeal: ctx,
  });
  return isAutoSelfHealEnabled() ? ctx : null;
}

async function updateHarness(harness: HarnessHealth): Promise<void> {
  const key = actionKey(harness.profile, 'update');
  if (activeActions.has(key)) return;
  const ws = lastReport?.workspace ?? getActiveWorkspace();
  const beforeVersion = harness.installedVersion ?? null;
  const expectedLatest = harness.latestVersion ?? null;

  rowFeedback.delete(harness.profile);
  activeActions.set(key, {
    key,
    profile: harness.profile,
    name: harness.name,
    kind: 'update',
    label: `Updating ${harness.name}…`,
  });
  renderDialogBody();

  let autoHealTarget: SelfHealContext | null = null;
  try {
    const res = await fetch('/api/system-health/update-harness', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ profile: harness.profile, workspace: ws }),
    });
    const data = (await res.json()) as SystemHealthUpdateResponse;
    if (data.report) {
      applyReport(data.report);
    } else {
      await fetchHealth(true);
    }
    autoHealTarget = handleUpdateResponse(harness, data, beforeVersion, expectedLatest, ws);
  } catch (err) {
    const message = err instanceof Error ? err.message : 'Update request failed.';
    const ctx = buildUpdateFailureContext({
      harness,
      beforeVersion,
      expectedLatest,
      ws,
      message,
      reason: 'failed',
    });
    rowFeedback.set(harness.profile, { tone: 'error', text: message, selfHeal: ctx });
    if (isAutoSelfHealEnabled()) autoHealTarget = ctx;
  } finally {
    activeActions.delete(key);
    renderDialogBody();
  }

  if (autoHealTarget) {
    void launchSelfHealSession(autoHealTarget, { focusSession: false });
  }
}

function formatMcpStatus(status: string): { text: string; tone: string } {
  switch (status) {
    case 'ok':
      return { text: 'MCP OK', tone: 'ok' };
    case 'auto':
      return { text: 'MCP Auto', tone: 'ok' };
    case 'outdated':
      return { text: 'MCP Outdated', tone: 'warn' };
    case 'warning':
      return { text: 'MCP Warning', tone: 'warn' };
    case 'broken':
      return { text: 'MCP Broken', tone: 'error' };
    case 'not_configured':
      return { text: 'MCP Not Set', tone: 'warn' };
    default:
      return { text: 'MCP N/A', tone: 'muted' };
  }
}

function createSpinnerEl(): HTMLSpanElement {
  const spin = document.createElement('span');
  spin.className = 'system-health-spinner';
  spin.setAttribute('aria-hidden', 'true');
  return spin;
}

function createActionButton(
  label: string,
  className: string,
  spinning: boolean,
  disabled: boolean,
  onClick: () => void,
  title?: string,
): HTMLButtonElement {
  const btn = document.createElement('button');
  btn.type = 'button';
  btn.className = className;
  btn.disabled = disabled;
  if (title) btn.title = title;
  if (spinning) {
    btn.append(createSpinnerEl());
  }
  const text = document.createElement('span');
  text.textContent = label;
  btn.append(text);
  btn.addEventListener('click', onClick);
  return btn;
}

function appendSelfHealAction(actions: HTMLElement, harness: HarnessHealth): void {
  const feedback = rowFeedback.get(harness.profile);
  const isHealing = isActionRunning(harness.profile, 'self-heal');
  if (feedback?.selfHealSession) {
    const session = feedback.selfHealSession;
    actions.append(
      createActionButton(
        'Open Self-Heal',
        'system-health-action-btn is-primary',
        false,
        false,
        () => {
          openSessionInWorkspace(session);
        },
        `Open ${feedback.selfHealProfile ?? 'agent'} self-heal session`,
      ),
    );
    return;
  }
  if (!feedback?.selfHeal) return;
  const ctx = feedback.selfHeal;
  actions.append(
    createActionButton(
      isHealing ? 'Starting…' : 'Self-Heal',
      'system-health-action-btn is-primary',
      isHealing,
      isHealing,
      () => {
        void launchSelfHealSession(ctx, { focusSession: true });
      },
      'Start last-used agent session to diagnose and fix this update failure',
    ),
  );
}

function createHarnessActions(harness: HarnessHealth): HTMLElement {
  const actions = document.createElement('div');
  actions.className = 'system-health-row-actions';

  appendSelfHealAction(actions, harness);

  if (harness.mcp.canRepair && harness.mcp.status !== 'ok' && harness.mcp.status !== 'auto') {
    const isRepairing = isActionRunning(harness.profile, 'repair');
    const label = isRepairing
      ? 'Repairing…'
      : harness.mcp.status === 'not_configured'
        ? 'Setup MCP'
        : 'Repair MCP';
    actions.append(
      createActionButton(
        label,
        'system-health-action-btn is-primary',
        isRepairing,
        isRepairing,
        () => {
          void repairHarnessMcp(harness);
        },
        harness.mcp.configPath ?? undefined,
      ),
    );
  }

  if (harness.installed && harness.updateCommand) {
    const isUpdating = isActionRunning(harness.profile, 'update');
    const label = isUpdating ? 'Updating…' : 'Update';
    const cls = harness.updateAvailable
      ? 'system-health-action-btn is-accent'
      : 'system-health-action-btn';
    actions.append(
      createActionButton(
        label,
        cls,
        isUpdating,
        isUpdating,
        () => {
          void updateHarness(harness);
        },
        harness.updateCommand,
      ),
    );
  }

  return actions;
}

function createHarnessRow(harness: HarnessHealth): HTMLElement {
  const row = document.createElement('div');
  row.className = 'system-health-row';
  if (!harness.installed) row.classList.add('is-uninstalled');
  if (hasAnyProfileAction(harness.profile)) row.classList.add('is-busy');

  const main = document.createElement('div');
  main.className = 'system-health-row-main';

  const titleLine = document.createElement('div');
  titleLine.className = 'system-health-row-title';

  const nameEl = document.createElement('span');
  nameEl.className = 'system-health-name';
  nameEl.textContent = harness.name;
  titleLine.append(nameEl);

  const protoEl = document.createElement('span');
  protoEl.className = 'system-health-proto';
  protoEl.textContent = harness.protocol;
  titleLine.append(protoEl);

  const verEl = document.createElement('span');
  verEl.className = 'system-health-version';
  if (!harness.installed) {
    verEl.textContent = 'Not installed';
  } else if (harness.updateAvailable && harness.latestVersion) {
    verEl.classList.add('has-update');
    const cur = harness.installedVersion ? `v${harness.installedVersion}` : 'Installed';
    verEl.textContent = `${cur} → v${harness.latestVersion}`;
  } else {
    verEl.textContent = harness.installedVersion ? `v${harness.installedVersion}` : 'Installed';
  }
  titleLine.append(verEl);

  const mcpStatus = formatMcpStatus(harness.mcp.status);
  const mcpEl = document.createElement('span');
  mcpEl.className = `system-health-status is-${mcpStatus.tone}`;
  const dot = document.createElement('span');
  dot.className = 'system-health-status-dot';
  const mcpLabel = document.createElement('span');
  mcpLabel.textContent = mcpStatus.text;
  mcpEl.append(dot, mcpLabel);
  titleLine.append(mcpEl);

  main.append(titleLine);

  const detailEl = document.createElement('div');
  detailEl.className = 'system-health-row-detail';
  detailEl.textContent = harness.dependencyIssue || harness.mcp.detail;
  if (harness.dependencyIssue || harness.mcp.status === 'broken') {
    detailEl.classList.add('is-error');
  }
  main.append(detailEl);

  const feedback = rowFeedback.get(harness.profile);
  if (feedback) {
    const feedbackEl = document.createElement('div');
    feedbackEl.className = `system-health-row-feedback is-${feedback.tone}`;
    feedbackEl.textContent = feedback.text;
    main.append(feedbackEl);
  }

  row.append(main);

  const actions = createHarnessActions(harness);
  if (actions.childElementCount > 0) {
    row.append(actions);
  }

  return row;
}

function formatCheckedTime(iso: string): string | null {
  const parsed = new Date(iso);
  if (Number.isNaN(parsed.getTime())) return null;
  return parsed.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

function renderStatusBanner(body: HTMLElement): void {
  if (activeActions.size === 0) return;
  const actions = Array.from(activeActions.values());
  const banner = document.createElement('div');
  banner.className = 'system-health-banner is-progress';
  banner.append(createSpinnerEl());
  const text = document.createElement('span');
  const firstAction = actions[0];
  text.textContent =
    actions.length === 1 && firstAction
      ? `${firstAction.label} You can close this dialog — it will keep running in the background.`
      : `${actions.length} operations running in parallel (${actions.map((a) => a.name).join(', ')}). You can close this dialog safely.`;
  banner.append(text);
  body.append(banner);
}

function renderDialogBody(): void {
  updateHeaderBusyState();
  if (!dialogEl) return;
  const body = dialogEl.querySelector<HTMLElement>('.system-health-body');
  const meta = dialogEl.querySelector<HTMLElement>('.system-health-meta');
  if (!body || !meta) return;

  body.replaceChildren();

  if (loading && !lastReport) {
    meta.textContent = 'Checking harnesses & MCP wiring…';
    const spinner = document.createElement('div');
    spinner.className = 'system-health-empty';
    spinner.append(createSpinnerEl());
    const text = document.createElement('span');
    text.textContent = 'Inspecting installed harnesses and MCP configuration…';
    spinner.append(text);
    body.append(spinner);
    return;
  }

  if (!lastReport) {
    meta.textContent = 'Unavailable';
    const empty = document.createElement('div');
    empty.className = 'system-health-empty';
    empty.textContent = 'Could not load system health report.';
    body.append(empty);
    return;
  }

  const parts = [`tlbx v${lastReport.tlbxVersion}`];
  if (lastReport.tlbxUpdateAvailable && lastReport.tlbxLatestVersion) {
    parts.push(`Update: v${lastReport.tlbxLatestVersion}`);
  }
  if (lastReport.workspace) {
    parts.push(lastReport.workspace);
  }
  const checkedAt = formatCheckedTime(lastReport.checkedAtUtc);
  if (checkedAt) {
    parts.push(`Checked ${checkedAt}`);
  }
  meta.textContent = parts.join(' · ');

  renderStatusBanner(body);

  const list = document.createElement('div');
  list.className = 'system-health-list';
  for (const harness of lastReport.harnesses) {
    list.append(createHarnessRow(harness));
  }
  body.append(list);
}

function createAutoSelfHealToggle(): HTMLLabelElement {
  const wrap = document.createElement('label');
  wrap.className = 'system-health-autoheal-toggle';
  wrap.title =
    'Automatically launch a self-heal agent session if an update fails or leaves the version unchanged';

  const checkbox = document.createElement('input');
  checkbox.type = 'checkbox';
  checkbox.checked = isAutoSelfHealEnabled();
  checkbox.addEventListener('change', () => {
    setAutoSelfHealEnabled(checkbox.checked);
  });

  const label = document.createElement('span');
  label.textContent = 'Auto Self-Heal';

  wrap.append(checkbox, label);
  return wrap;
}

function ensureDialog(): HTMLDialogElement {
  if (dialogEl) return dialogEl;
  const dialog = document.createElement('dialog');
  dialog.id = 'system-health-modal';
  dialog.className = 'system-health-dialog';

  const header = document.createElement('div');
  header.className = 'system-health-header';

  const headingWrap = document.createElement('div');
  headingWrap.className = 'system-health-heading-wrap';

  const title = document.createElement('h2');
  title.className = 'system-health-title';
  title.textContent = 'System Health';

  const meta = document.createElement('div');
  meta.className = 'system-health-meta';
  headingWrap.append(title, meta);

  const headerActions = document.createElement('div');
  headerActions.className = 'system-health-header-actions';

  const refreshBtn = document.createElement('button');
  refreshBtn.type = 'button';
  refreshBtn.className = 'system-health-action-btn';
  refreshBtn.textContent = 'Refresh';
  refreshBtn.addEventListener('click', () => {
    if (!loading) {
      void refreshDialog(true);
    }
  });
  refreshBtnEl = refreshBtn;

  const closeBtn = document.createElement('button');
  closeBtn.type = 'button';
  closeBtn.className = 'system-health-close-btn';
  closeBtn.setAttribute('aria-label', 'Close (runs in background)');
  closeBtn.title = 'Close (running updates continue in background)';
  closeBtn.textContent = '×';
  closeBtn.addEventListener('click', () => {
    dialog.close();
  });

  headerActions.append(createAutoSelfHealToggle(), refreshBtn, closeBtn);
  header.append(headingWrap, headerActions);

  const progress = document.createElement('div');
  progress.className = 'system-health-progress';
  progressBarEl = progress;

  const body = document.createElement('div');
  body.className = 'system-health-body';

  dialog.append(header, progress, body);
  dialog.addEventListener('click', (event) => {
    if (event.target === dialog) dialog.close();
  });

  document.body.append(dialog);
  dialogEl = dialog;
  return dialog;
}

async function refreshDialog(forceRefresh: boolean): Promise<void> {
  loading = true;
  renderDialogBody();
  await fetchHealth(forceRefresh);
  loading = false;
  renderDialogBody();
}

export function openSystemHealthModal(): void {
  const dialog = ensureDialog();
  if (!dialog.open) dialog.showModal();
  renderDialogBody();
  if (!lastReport || !hasRunningActions()) {
    void refreshDialog(false);
  }
}

export function initSystemHealth(): void {
  triggerBtn = document.getElementById('btn-system-health') as HTMLButtonElement | null;
  statusDotEl = triggerBtn?.querySelector<HTMLSpanElement>('.system-health-dot') ?? null;

  if (triggerBtn && triggerBtn.dataset.systemHealthBound !== 'true') {
    triggerBtn.dataset.systemHealthBound = 'true';
    triggerBtn.addEventListener('click', () => {
      openSystemHealthModal();
    });
  }

  // Quiet background check after initial render so startup stays instant.
  setTimeout(() => {
    void fetchHealth(false);
  }, 2000);
}
