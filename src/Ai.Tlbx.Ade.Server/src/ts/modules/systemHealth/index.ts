import { $activeSessionId, $sessions } from '../../stores';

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
  report?: SystemHealthReport | null;
}

let dialogEl: HTMLDialogElement | null = null;
let triggerBtn: HTMLButtonElement | null = null;
let statusDotEl: HTMLSpanElement | null = null;
let lastReport: SystemHealthReport | null = null;
let loading = false;
let bannerMessage: { tone: 'ok' | 'error'; text: string } | null = null;

function getActiveWorkspace(): string | null {
  const activeId = $activeSessionId.get();
  if (!activeId) return null;
  const session = $sessions.get()[activeId];
  return session?.currentDirectory ?? null;
}

function updateTriggerDot(status: string): void {
  if (!statusDotEl || !triggerBtn) return;
  statusDotEl.dataset.status = status;
  const label =
    status === 'error'
      ? 'System Health: issues detected'
      : status === 'warning'
        ? 'System Health: updates or warnings available'
        : 'System Health: all systems healthy';
  triggerBtn.title = label;
  triggerBtn.setAttribute('aria-label', label);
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
    lastReport = report;
    updateTriggerDot(report.overallStatus);
    return report;
  } catch {
    return null;
  }
}

async function repairHarnessMcp(profile: string): Promise<void> {
  const ws = lastReport?.workspace ?? getActiveWorkspace();
  bannerMessage = null;
  renderDialogBody();

  try {
    const res = await fetch('/api/system-health/repair-mcp', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ profile, workspace: ws }),
    });
    const data = (await res.json()) as SystemHealthRepairResponse;
    bannerMessage = {
      tone: data.success ? 'ok' : 'error',
      text: data.message || (data.success ? 'MCP configuration repaired.' : 'MCP repair failed.'),
    };
    if (data.report) {
      lastReport = data.report;
      updateTriggerDot(data.report.overallStatus);
    } else {
      await fetchHealth(false);
    }
  } catch (err) {
    bannerMessage = {
      tone: 'error',
      text: err instanceof Error ? err.message : 'Repair request failed.',
    };
  }
  renderDialogBody();
}

async function updateHarness(profile: string): Promise<void> {
  const ws = lastReport?.workspace ?? getActiveWorkspace();
  bannerMessage = null;
  renderDialogBody();

  try {
    const res = await fetch('/api/system-health/update-harness', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ profile, workspace: ws }),
    });
    const data = (await res.json()) as SystemHealthUpdateResponse;
    const outputHint = !data.success && data.output ? ` — ${data.output.slice(-240)}` : '';
    bannerMessage = {
      tone: data.success ? 'ok' : 'error',
      text: `${data.message || (data.success ? 'Harness updated.' : 'Update failed.')}${outputHint}`,
    };
    if (data.report) {
      lastReport = data.report;
      updateTriggerDot(data.report.overallStatus);
    } else {
      await fetchHealth(true);
    }
  } catch (err) {
    bannerMessage = {
      tone: 'error',
      text: err instanceof Error ? err.message : 'Update request failed.',
    };
  }
  renderDialogBody();
}

function formatMcpBadge(status: string): { text: string; tone: string } {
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
      return { text: 'MCP Not Set', tone: 'muted' };
    default:
      return { text: 'N/A', tone: 'muted' };
  }
}

function createHarnessActions(harness: HarnessHealth): HTMLElement {
  const actions = document.createElement('div');
  actions.className = 'system-health-row-actions';

  if (harness.mcp.canRepair && harness.mcp.status !== 'ok') {
    const repairBtn = document.createElement('button');
    repairBtn.type = 'button';
    repairBtn.className = 'system-health-action-btn is-primary';
    repairBtn.textContent =
      harness.mcp.status === 'broken' || harness.mcp.status === 'outdated'
        ? 'Repair MCP'
        : 'Wire MCP';
    repairBtn.addEventListener('click', () => {
      repairBtn.disabled = true;
      repairBtn.textContent = 'Repairing…';
      void repairHarnessMcp(harness.profile);
    });
    actions.append(repairBtn);
  }

  if (harness.installed && harness.updateCommand) {
    const updateBtn = document.createElement('button');
    updateBtn.type = 'button';
    updateBtn.className = harness.updateAvailable
      ? 'system-health-action-btn is-warn'
      : 'system-health-action-btn';
    updateBtn.textContent =
      harness.updateAvailable && harness.latestVersion
        ? `Update → v${harness.latestVersion}`
        : 'Update';
    updateBtn.title = harness.updateCommand;
    updateBtn.addEventListener('click', () => {
      updateBtn.disabled = true;
      updateBtn.textContent = 'Updating…';
      void updateHarness(harness.profile);
    });
    actions.append(updateBtn);
  }

  return actions;
}

function createHarnessRow(harness: HarnessHealth): HTMLElement {
  const row = document.createElement('div');
  row.className = 'system-health-row';
  if (!harness.installed) row.classList.add('is-uninstalled');

  const main = document.createElement('div');
  main.className = 'system-health-row-main';

  const titleLine = document.createElement('div');
  titleLine.className = 'system-health-row-title';

  const nameEl = document.createElement('span');
  nameEl.className = 'system-health-name';
  nameEl.textContent = harness.name;
  titleLine.append(nameEl);

  const protoEl = document.createElement('span');
  protoEl.className = 'system-health-pill is-muted';
  protoEl.textContent = harness.protocol;
  titleLine.append(protoEl);

  if (harness.installed) {
    const verEl = document.createElement('span');
    verEl.className = 'system-health-pill is-ok';
    verEl.textContent = harness.installedVersion ? `v${harness.installedVersion}` : 'Installed';
    titleLine.append(verEl);

    if (harness.updateAvailable && harness.latestVersion) {
      const updEl = document.createElement('span');
      updEl.className = 'system-health-pill is-warn';
      updEl.textContent = `Update → v${harness.latestVersion}`;
      titleLine.append(updEl);
    }
  } else {
    const missingEl = document.createElement('span');
    missingEl.className = 'system-health-pill is-muted';
    missingEl.textContent = 'Not installed';
    titleLine.append(missingEl);
  }

  const mcpBadge = formatMcpBadge(harness.mcp.status);
  const mcpEl = document.createElement('span');
  mcpEl.className = `system-health-pill is-${mcpBadge.tone}`;
  mcpEl.textContent = mcpBadge.text;
  titleLine.append(mcpEl);

  main.append(titleLine);

  const detailEl = document.createElement('div');
  detailEl.className = 'system-health-row-detail';
  detailEl.textContent = harness.dependencyIssue || harness.mcp.detail;
  if (harness.dependencyIssue || harness.mcp.status === 'broken') {
    detailEl.classList.add('is-error');
  }
  main.append(detailEl);

  row.append(main);

  const actions = createHarnessActions(harness);
  if (actions.childElementCount > 0) {
    row.append(actions);
  }

  return row;
}

function renderDialogBody(): void {
  if (!dialogEl) return;
  const body = dialogEl.querySelector<HTMLElement>('.system-health-body');
  const meta = dialogEl.querySelector<HTMLElement>('.system-health-meta');
  if (!body || !meta) return;

  body.replaceChildren();

  if (loading && !lastReport) {
    meta.textContent = 'Checking harnesses & MCP wiring…';
    const spinner = document.createElement('div');
    spinner.className = 'system-health-empty';
    spinner.textContent = 'Inspecting installed harnesses and MCP configuration…';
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
    parts.push(`Update available: v${lastReport.tlbxLatestVersion}`);
  }
  if (lastReport.workspace) {
    parts.push(`Workspace: ${lastReport.workspace}`);
  }
  meta.textContent = parts.join(' · ');

  if (bannerMessage) {
    const banner = document.createElement('div');
    banner.className = `system-health-banner is-${bannerMessage.tone}`;
    banner.textContent = bannerMessage.text;
    body.append(banner);
  }

  const list = document.createElement('div');
  list.className = 'system-health-list';
  for (const harness of lastReport.harnesses) {
    list.append(createHarnessRow(harness));
  }
  body.append(list);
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
    void refreshDialog(true);
  });

  const closeBtn = document.createElement('button');
  closeBtn.type = 'button';
  closeBtn.className = 'system-health-close-btn';
  closeBtn.setAttribute('aria-label', 'Close');
  closeBtn.textContent = '×';
  closeBtn.addEventListener('click', () => {
    dialog.close();
  });

  headerActions.append(refreshBtn, closeBtn);
  header.append(headingWrap, headerActions);

  const body = document.createElement('div');
  body.className = 'system-health-body';

  dialog.append(header, body);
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
  bannerMessage = null;
  const dialog = ensureDialog();
  if (!dialog.open) dialog.showModal();
  void refreshDialog(false);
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
