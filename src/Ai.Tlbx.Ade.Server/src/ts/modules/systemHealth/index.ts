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
import {
  canRepairHarnessMcp,
  canUpdateHarness,
  canUpdateTlbx,
  computeDeviceSeverity,
  computeFleetSeverity,
  deviceApiUrl,
  fetchDeviceHealthReport,
  fetchSwarmTopology,
  formatFleetActionLabel,
  LOCAL_DEVICE_ID,
  summarizeDeviceActions,
  summarizeDeviceHarnessActions,
  summarizeFleetActions,
  type FleetDeviceHealth,
  type HarnessHealth,
  type HealthSeverity,
  type SystemHealthRepairResponse,
  type SystemHealthReport,
  type SystemHealthUpdateResponse,
} from './fleet';
import { applyUpdate as applyLocalTlbxUpdate } from '../updating/checker';

interface ActiveAction {
  key: string;
  deviceId: string;
  deviceName: string;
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
const TLBX_SELF_PROFILE = '__tlbx__';
const REMOTE_TLBX_RESTART_POLL_MS = 3_000;
const REMOTE_TLBX_RESTART_TIMEOUT_MS = 90_000;

let dialogEl: HTMLDialogElement | null = null;
let triggerBtn: HTMLButtonElement | null = null;
let statusDotEl: HTMLSpanElement | null = null;
let refreshBtnEl: HTMLButtonElement | null = null;
let fleetFixBtnEl: HTMLButtonElement | null = null;
let progressBarEl: HTMLDivElement | null = null;
let fleetDevices: FleetDeviceHealth[] = [];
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

function feedbackKey(deviceId: string, profile: string): string {
  return `${deviceId}:${profile}`;
}

function actionKey(deviceId: string, profile: string, kind: ActiveAction['kind']): string {
  return `${deviceId}:${profile}:${kind}`;
}

function isActionRunning(deviceId: string, profile: string, kind: ActiveAction['kind']): boolean {
  return activeActions.has(actionKey(deviceId, profile, kind));
}

function hasAnyProfileAction(deviceId: string, profile: string): boolean {
  for (const action of activeActions.values()) {
    if (action.deviceId === deviceId && action.profile === profile) return true;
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

function getDeviceById(deviceId: string): FleetDeviceHealth | undefined {
  return fleetDevices.find((d) => d.deviceId === deviceId);
}

function getLocalReport(): SystemHealthReport | null {
  return getDeviceById(LOCAL_DEVICE_ID)?.report ?? null;
}

function updateTriggerDot(status: HealthSeverity): void {
  if (!statusDotEl || !triggerBtn) return;
  const runningCount = activeActions.size;
  statusDotEl.dataset.status = status;
  statusDotEl.dataset.running = runningCount > 0 ? 'true' : 'false';
  const label =
    runningCount > 0
      ? `System Health: ${runningCount} operation${runningCount === 1 ? '' : 's'} running in background`
      : status === 'error'
        ? 'System Health: MCP or system problems detected'
        : status === 'warning'
          ? 'System Health: updates or multiple installations detected'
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
  if (fleetFixBtnEl) {
    const summary = summarizeFleetActions(fleetDevices);
    const hasActions = summary.total > 0;
    fleetFixBtnEl.hidden = !hasActions;
    if (hasActions) {
      fleetFixBtnEl.disabled = hasRunningActions();
      fleetFixBtnEl.textContent = formatFleetActionLabel(summary, 'fleet');
    }
  }
  updateTriggerDot(computeFleetSeverity(fleetDevices));
}

function applyDeviceReport(
  deviceId: string,
  report: SystemHealthReport | null,
  error: string | null,
): void {
  const device = getDeviceById(deviceId);
  if (!device) return;
  if (report) {
    device.report = report;
    device.version = report.tlbxVersion || device.version;
    device.error = null;
  } else if (error) {
    device.error = error;
  }
  device.loading = false;
  updateTriggerDot(computeFleetSeverity(fleetDevices));
}

async function fetchSingleDevice(device: FleetDeviceHealth, refresh: boolean): Promise<void> {
  if (!device.online) return;
  device.loading = true;
  if (dialogEl?.open) renderDialogBody();
  const ws = device.isLocal ? getActiveWorkspace() : null;
  const { report, error } = await fetchDeviceHealthReport(device.deviceId, ws, refresh);
  applyDeviceReport(device.deviceId, report, error);
  if (dialogEl?.open) renderDialogBody();
}

async function fetchFleetHealth(refresh: boolean): Promise<void> {
  const topology = await fetchSwarmTopology();
  const prevById = new Map(fleetDevices.map((d) => [d.deviceId, d]));

  const nextDevices: FleetDeviceHealth[] = [];
  const prevLocal = prevById.get(LOCAL_DEVICE_ID);
  nextDevices.push({
    deviceId: LOCAL_DEVICE_ID,
    isLocal: true,
    name: topology.localName ? `Local (${topology.localName})` : 'Local',
    os: topology.localOs,
    online: true,
    version: prevLocal?.version ?? null,
    report: prevLocal?.report ?? null,
    error: null,
    loading: true,
  });

  const sortedPeers = [...topology.peers].sort((a, b) => {
    if (a.online !== b.online) return a.online ? -1 : 1;
    return a.name.localeCompare(b.name);
  });
  for (const peer of sortedPeers) {
    const prev = prevById.get(peer.nodeId);
    nextDevices.push({
      deviceId: peer.nodeId,
      isLocal: false,
      name: peer.name,
      os: peer.os,
      online: peer.online,
      version: peer.version ?? prev?.version ?? null,
      report: peer.online ? (prev?.report ?? null) : null,
      error: null,
      loading: peer.online,
    });
  }

  fleetDevices = nextDevices;
  if (dialogEl?.open) renderDialogBody();

  await Promise.allSettled(
    fleetDevices.filter((d) => d.online).map((device) => fetchSingleDevice(device, refresh)),
  );
  updateTriggerDot(computeFleetSeverity(fleetDevices));
}

function openSessionInWorkspace(session: Session): void {
  if (dialogEl?.open) dialogEl.close();
  window.dispatchEvent(new CustomEvent('tlbx:activate-agent-session', { detail: { session } }));
}

async function launchSelfHealSession(
  device: FleetDeviceHealth,
  ctx: SelfHealContext,
  options: { focusSession: boolean },
): Promise<void> {
  if (!device.isLocal) return;
  const key = actionKey(device.deviceId, ctx.profile, 'self-heal');
  if (activeActions.has(key)) return;

  const targetAgent = resolveLastUsedAgentProfile(
    $sessions.get(),
    $activeSessionId.get(),
    getLocalReport()?.harnesses ?? [],
  );
  activeActions.set(key, {
    key,
    deviceId: device.deviceId,
    deviceName: device.name,
    profile: ctx.profile,
    name: ctx.harnessName,
    kind: 'self-heal',
    label: `Starting ${targetAgent} self-heal for ${ctx.harnessName}…`,
  });
  renderDialogBody();

  const fbKey = feedbackKey(device.deviceId, ctx.profile);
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
    rowFeedback.set(fbKey, {
      tone: 'warn',
      text: `${ctx.message} — Self-Heal started in ${targetAgent}.`,
      selfHeal: ctx,
      selfHealSession: session,
      selfHealProfile: targetAgent,
    });
    if (options.focusSession) {
      openSessionInWorkspace(session);
    }

    void submitAppServerControlTurn(
      session.id,
      createAppServerControlTurnRequest(prompt, [], session.id),
    ).catch((err: unknown) => {
      const reason = err instanceof Error ? err.message : 'Failed to dispatch self-heal prompt.';
      rowFeedback.set(fbKey, {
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
    rowFeedback.set(fbKey, {
      tone: 'error',
      text: `${ctx.message} — Self-Heal failed: ${reason}`,
      selfHeal: ctx,
    });
  } finally {
    activeActions.delete(key);
    renderDialogBody();
  }
}

async function repairHarnessMcp(device: FleetDeviceHealth, harness: HarnessHealth): Promise<void> {
  const key = actionKey(device.deviceId, harness.profile, 'repair');
  if (activeActions.has(key)) return;
  const ws = device.isLocal ? (device.report?.workspace ?? getActiveWorkspace()) : null;
  const fbKey = feedbackKey(device.deviceId, harness.profile);

  rowFeedback.delete(fbKey);
  activeActions.set(key, {
    key,
    deviceId: device.deviceId,
    deviceName: device.name,
    profile: harness.profile,
    name: fleetDevices.length > 1 ? `${device.name}: ${harness.name}` : harness.name,
    kind: 'repair',
    label: `Repairing MCP for ${harness.name} on ${device.name}…`,
  });
  renderDialogBody();

  try {
    const res = await fetch(deviceApiUrl(device.deviceId, '/api/system-health/repair-mcp'), {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ profile: harness.profile, workspace: ws }),
    });
    const data = (await res.json()) as SystemHealthRepairResponse;
    rowFeedback.set(fbKey, {
      tone: data.success ? 'ok' : 'error',
      text: data.message || (data.success ? 'MCP configuration repaired.' : 'MCP repair failed.'),
    });
    if (data.report) {
      applyDeviceReport(device.deviceId, data.report, null);
    } else {
      await fetchSingleDevice(device, true);
    }
  } catch (err) {
    rowFeedback.set(fbKey, {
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
  device: FleetDeviceHealth,
  harness: HarnessHealth,
  data: SystemHealthUpdateResponse,
  beforeVersion: string | null,
  expectedLatest: string | null,
  ws: string | null,
): SelfHealContext | null {
  const fbKey = feedbackKey(device.deviceId, harness.profile);
  const afterHarness = device.report?.harnesses.find((h) => h.profile === harness.profile);
  const afterVersion = firstNonNull(data.afterVersion, afterHarness?.installedVersion);
  const versionUnchanged = didUpdateLeaveVersionUnchanged({
    backendFlag: data.versionUnchanged,
    beforeVersion: firstNonNull(data.beforeVersion, beforeVersion),
    afterVersion,
    afterUpdateAvailable: afterHarness?.updateAvailable ?? false,
  });

  if (data.success && !versionUnchanged) {
    rowFeedback.set(fbKey, {
      tone: 'ok',
      text: data.message || `${harness.name} updated.`,
    });
    return null;
  }

  const message = formatUpdateFailureMessage(data, versionUnchanged, afterVersion);
  if (!device.isLocal) {
    rowFeedback.set(fbKey, {
      tone: versionUnchanged ? 'warn' : 'error',
      text: message,
    });
    return null;
  }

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
  rowFeedback.set(fbKey, {
    tone: versionUnchanged ? 'warn' : 'error',
    text: message,
    selfHeal: ctx,
  });
  return isAutoSelfHealEnabled() ? ctx : null;
}

async function updateHarness(device: FleetDeviceHealth, harness: HarnessHealth): Promise<void> {
  const key = actionKey(device.deviceId, harness.profile, 'update');
  if (activeActions.has(key)) return;
  const ws = device.isLocal ? (device.report?.workspace ?? getActiveWorkspace()) : null;
  const beforeVersion = harness.installedVersion ?? null;
  const expectedLatest = harness.latestVersion ?? null;
  const fbKey = feedbackKey(device.deviceId, harness.profile);

  rowFeedback.delete(fbKey);
  activeActions.set(key, {
    key,
    deviceId: device.deviceId,
    deviceName: device.name,
    profile: harness.profile,
    name: fleetDevices.length > 1 ? `${device.name}: ${harness.name}` : harness.name,
    kind: 'update',
    label: `Updating ${harness.name} on ${device.name}…`,
  });
  renderDialogBody();

  let autoHealTarget: SelfHealContext | null = null;
  try {
    const res = await fetch(deviceApiUrl(device.deviceId, '/api/system-health/update-harness'), {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ profile: harness.profile, workspace: ws }),
    });
    const data = (await res.json()) as SystemHealthUpdateResponse;
    if (data.report) {
      applyDeviceReport(device.deviceId, data.report, null);
    } else {
      await fetchSingleDevice(device, true);
    }
    autoHealTarget = handleUpdateResponse(device, harness, data, beforeVersion, expectedLatest, ws);
  } catch (err) {
    const message = err instanceof Error ? err.message : 'Update request failed.';
    if (device.isLocal) {
      const ctx = buildUpdateFailureContext({
        harness,
        beforeVersion,
        expectedLatest,
        ws,
        message,
        reason: 'failed',
      });
      rowFeedback.set(fbKey, { tone: 'error', text: message, selfHeal: ctx });
      if (isAutoSelfHealEnabled()) autoHealTarget = ctx;
    } else {
      rowFeedback.set(fbKey, { tone: 'error', text: message });
    }
  } finally {
    activeActions.delete(key);
    renderDialogBody();
  }

  if (autoHealTarget) {
    void launchSelfHealSession(device, autoHealTarget, { focusSession: false });
  }
}

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => {
    window.setTimeout(resolve, ms);
  });
}

async function readErrorBody(res: Response): Promise<string> {
  try {
    const raw = (await res.text()).trim();
    if (!raw) return `Update failed (HTTP ${res.status}).`;
    try {
      const parsed = JSON.parse(raw) as { detail?: string; message?: string; title?: string };
      return parsed.detail || parsed.message || parsed.title || raw;
    } catch {
      return raw;
    }
  } catch {
    return `Update failed (HTTP ${res.status}).`;
  }
}

async function waitForRemoteTlbxRestart(
  device: FleetDeviceHealth,
  expectedVersion: string | null,
): Promise<SystemHealthReport | null> {
  const deadline = Date.now() + REMOTE_TLBX_RESTART_TIMEOUT_MS;
  await sleep(REMOTE_TLBX_RESTART_POLL_MS);
  while (Date.now() < deadline) {
    const { report } = await fetchDeviceHealthReport(device.deviceId, null, true);
    if (
      report &&
      (!report.tlbxUpdateAvailable ||
        (expectedVersion !== null && report.tlbxVersion === expectedVersion))
    ) {
      return report;
    }
    await sleep(REMOTE_TLBX_RESTART_POLL_MS);
  }
  return null;
}

async function updateTlbxDevice(device: FleetDeviceHealth): Promise<void> {
  if (!canUpdateTlbx(device)) return;
  if (device.isLocal) {
    if (dialogEl?.open) dialogEl.close();
    await applyLocalTlbxUpdate();
    return;
  }

  const key = actionKey(device.deviceId, TLBX_SELF_PROFILE, 'update');
  if (activeActions.has(key)) return;
  const fbKey = feedbackKey(device.deviceId, TLBX_SELF_PROFILE);
  const expectedVersion = device.report?.tlbxLatestVersion ?? null;

  activeActions.set(key, {
    key,
    deviceId: device.deviceId,
    deviceName: device.name,
    profile: TLBX_SELF_PROFILE,
    name: `tlbx (${device.name})`,
    kind: 'update',
    label: `Updating tlbx on ${device.name}…`,
  });
  rowFeedback.delete(fbKey);
  renderDialogBody();

  const waitAndReport = async (): Promise<boolean> => {
    rowFeedback.set(fbKey, {
      tone: 'ok',
      text: expectedVersion
        ? `Update to v${expectedVersion} started — waiting for ${device.name} to restart…`
        : `Update started — waiting for ${device.name} to restart…`,
    });
    renderDialogBody();
    const nextReport = await waitForRemoteTlbxRestart(device, expectedVersion);
    if (nextReport) {
      applyDeviceReport(device.deviceId, nextReport, null);
      rowFeedback.set(fbKey, {
        tone: 'ok',
        text: `Updated tlbx to v${nextReport.tlbxVersion}.`,
      });
      return true;
    }
    rowFeedback.set(fbKey, {
      tone: 'warn',
      text: `Update was triggered on ${device.name}, still restarting. Click Refresh shortly.`,
    });
    return false;
  };

  try {
    const res = await fetch(deviceApiUrl(device.deviceId, '/api/update/apply'), {
      method: 'POST',
      credentials: 'same-origin',
    });
    if (res.ok || res.status === 502 || res.status === 503 || res.status === 504) {
      await waitAndReport();
    } else {
      const message = await readErrorBody(res);
      rowFeedback.set(fbKey, { tone: 'error', text: message });
    }
  } catch (err) {
    const recovered = await waitAndReport();
    if (!recovered) {
      rowFeedback.set(fbKey, {
        tone: 'error',
        text: err instanceof Error ? err.message : 'Failed to update remote tlbx.',
      });
    }
  } finally {
    activeActions.delete(key);
    renderDialogBody();
  }
}

async function repairAndUpdateDevices(devices: ReadonlyArray<FleetDeviceHealth>): Promise<void> {
  const tasks: Array<Promise<void>> = [];
  let localTlbxUpdateDevice: FleetDeviceHealth | null = null;
  for (const device of devices) {
    if (!device.online || !device.report) continue;
    for (const harness of device.report.harnesses) {
      const needsRepair = canRepairHarnessMcp(harness);
      const needsUpdate = canUpdateHarness(harness);
      if (!needsRepair && !needsUpdate) continue;
      tasks.push(
        (async () => {
          if (needsRepair) {
            await repairHarnessMcp(device, harness);
          }
          if (needsUpdate) {
            const latest = device.report?.harnesses.find((h) => h.profile === harness.profile);
            await updateHarness(device, latest ?? harness);
          }
        })(),
      );
    }
    if (canUpdateTlbx(device)) {
      if (device.isLocal) {
        localTlbxUpdateDevice = device;
      } else {
        tasks.push(updateTlbxDevice(device));
      }
    }
  }
  if (tasks.length > 0) {
    await Promise.allSettled(tasks);
  }
  if (localTlbxUpdateDevice) {
    await updateTlbxDevice(localTlbxUpdateDevice);
  }
}

function formatMcpStatus(status: string): { text: string; tone: string } {
  switch (status) {
    case 'ok':
      return { text: 'MCP OK', tone: 'ok' };
    case 'auto':
      return { text: 'MCP Auto', tone: 'ok' };
    case 'outdated':
      return { text: 'MCP Outdated', tone: 'error' };
    case 'warning':
      return { text: 'MCP Warning', tone: 'error' };
    case 'broken':
      return { text: 'MCP Broken', tone: 'error' };
    case 'not_configured':
      return { text: 'MCP Not Set', tone: 'error' };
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

function appendSelfHealAction(
  actions: HTMLElement,
  device: FleetDeviceHealth,
  harness: HarnessHealth,
): void {
  const feedback = rowFeedback.get(feedbackKey(device.deviceId, harness.profile));
  const isHealing = isActionRunning(device.deviceId, harness.profile, 'self-heal');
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
  if (!feedback?.selfHeal || !device.isLocal) return;
  const ctx = feedback.selfHeal;
  actions.append(
    createActionButton(
      isHealing ? 'Starting…' : 'Self-Heal',
      'system-health-action-btn is-primary',
      isHealing,
      isHealing,
      () => {
        void launchSelfHealSession(device, ctx, { focusSession: true });
      },
      'Start last-used agent session to diagnose and fix this update failure',
    ),
  );
}

function createHarnessActions(device: FleetDeviceHealth, harness: HarnessHealth): HTMLElement {
  const actions = document.createElement('div');
  actions.className = 'system-health-row-actions';

  appendSelfHealAction(actions, device, harness);

  if (canRepairHarnessMcp(harness)) {
    const isRepairing = isActionRunning(device.deviceId, harness.profile, 'repair');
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
          void repairHarnessMcp(device, harness);
        },
        harness.mcp.configPath ?? undefined,
      ),
    );
  }

  // Without a known latest version the harness's own updater has to decide.
  if (
    harness.installed &&
    harness.updateCommand &&
    (harness.updateAvailable || !harness.latestVersion)
  ) {
    const isUpdating = isActionRunning(device.deviceId, harness.profile, 'update');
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
          void updateHarness(device, harness);
        },
        harness.updateCommand,
      ),
    );
  }

  return actions;
}

function appendInstallationPaths(
  main: HTMLElement,
  verEl: HTMLElement,
  harness: HarnessHealth,
): void {
  if (harness.executablePath) {
    verEl.title = harness.executablePath;
    if (harness.otherExecutablePaths?.length) {
      const paths = document.createElement('div');
      paths.className = 'system-health-row-detail';
      paths.textContent = `Using ${harness.executablePath} · Also found ${harness.otherExecutablePaths.join(', ')}`;
      main.append(paths);
    }
  }
}

function createHarnessRow(device: FleetDeviceHealth, harness: HarnessHealth): HTMLElement {
  const row = document.createElement('div');
  row.className = 'system-health-row';
  if (!harness.installed) row.classList.add('is-uninstalled');
  if (hasAnyProfileAction(device.deviceId, harness.profile)) row.classList.add('is-busy');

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
  if (harness.dependencyIssue || mcpStatus.tone === 'error') {
    detailEl.classList.add('is-error');
  }
  main.append(detailEl);

  appendInstallationPaths(main, verEl, harness);

  const feedback = rowFeedback.get(feedbackKey(device.deviceId, harness.profile));
  if (feedback) {
    const feedbackEl = document.createElement('div');
    feedbackEl.className = `system-health-row-feedback is-${feedback.tone}`;
    feedbackEl.textContent = feedback.text;
    main.append(feedbackEl);
  }

  row.append(main);

  const actions = createHarnessActions(device, harness);
  if (actions.childElementCount > 0) {
    row.append(actions);
  }

  return row;
}

function createDeviceStatusBadge(device: FleetDeviceHealth): HTMLSpanElement {
  const badge = document.createElement('span');
  badge.className = 'system-health-device-badge';
  if (!device.online) {
    badge.classList.add('is-offline');
    badge.textContent = 'Offline';
    return badge;
  }
  if (device.loading && !device.report) {
    badge.classList.add('is-loading');
    badge.textContent = 'Scanning…';
    return badge;
  }
  const severity = computeDeviceSeverity(device);
  badge.classList.add(`is-${severity}`);
  if (severity === 'error') {
    badge.textContent = device.error ? 'Unreachable' : 'Problems';
  } else if (device.report?.harnesses.some((h) => h.otherExecutablePaths?.length)) {
    badge.textContent = 'Multiple installs';
  } else {
    badge.textContent = severity === 'warning' ? 'Updates' : 'Healthy';
  }
  return badge;
}

function createDeviceHeaderActions(device: FleetDeviceHealth): HTMLDivElement {
  const right = document.createElement('div');
  right.className = 'system-health-device-actions';
  if (!device.online) return right;

  if (device.error) {
    right.append(
      createActionButton(
        device.loading ? 'Retrying…' : 'Retry',
        'system-health-action-btn',
        device.loading,
        device.loading,
        () => {
          void fetchSingleDevice(device, true);
        },
      ),
    );
    return right;
  }

  if (!device.report) return right;

  if (canUpdateTlbx(device)) {
    const isUpdatingTlbx = isActionRunning(device.deviceId, TLBX_SELF_PROFILE, 'update');
    const targetVer = device.report.tlbxLatestVersion
      ? ` to v${device.report.tlbxLatestVersion}`
      : '';
    right.append(
      createActionButton(
        isUpdatingTlbx ? 'Updating tlbx…' : 'Update tlbx',
        'system-health-action-btn is-accent',
        isUpdatingTlbx,
        isUpdatingTlbx,
        () => {
          void updateTlbxDevice(device);
        },
        `Update tlbx on ${device.name}${targetVer}`,
      ),
    );
  }

  const harnessSummary = summarizeDeviceHarnessActions(device);
  if (harnessSummary.total === 0) return right;

  const summary = summarizeDeviceActions(device);
  const deviceBusy = Array.from(activeActions.values()).some((a) => a.deviceId === device.deviceId);
  const cls =
    summary.repairCount > 0
      ? 'system-health-action-btn is-primary'
      : 'system-health-action-btn is-accent';
  right.append(
    createActionButton(
      formatFleetActionLabel(summary, 'device'),
      cls,
      deviceBusy,
      deviceBusy,
      () => {
        void repairAndUpdateDevices([device]);
      },
      `Run all pending repairs and updates on ${device.name}`,
    ),
  );
  return right;
}

function createDeviceHeader(device: FleetDeviceHealth): HTMLElement {
  const header = document.createElement('div');
  header.className = 'system-health-device-header';

  const left = document.createElement('div');
  left.className = 'system-health-device-title';

  const name = document.createElement('span');
  name.className = 'system-health-device-name';
  name.textContent = device.name;
  left.append(name);

  if (device.os) {
    const osEl = document.createElement('span');
    osEl.className = 'system-health-device-os';
    osEl.textContent = device.os;
    left.append(osEl);
  }

  const ver = device.report?.tlbxVersion || device.version;
  if (ver) {
    const verEl = document.createElement('span');
    verEl.className = 'system-health-device-version';
    const upd =
      device.report?.tlbxUpdateAvailable && device.report.tlbxLatestVersion
        ? ` → v${device.report.tlbxLatestVersion}`
        : '';
    verEl.textContent = `tlbx v${ver}${upd}`;
    if (upd) verEl.classList.add('has-update');
    left.append(verEl);
  }

  left.append(createDeviceStatusBadge(device));
  header.append(left);

  const right = createDeviceHeaderActions(device);
  if (right.childElementCount > 0) {
    header.append(right);
  }

  return header;
}

function createDeviceSection(device: FleetDeviceHealth): HTMLElement {
  const section = document.createElement('section');
  section.className = 'system-health-device-section';
  if (!device.online) section.classList.add('is-offline');

  section.append(createDeviceHeader(device));

  const tlbxFeedback = rowFeedback.get(feedbackKey(device.deviceId, TLBX_SELF_PROFILE));
  if (tlbxFeedback) {
    const feedbackEl = document.createElement('div');
    feedbackEl.className = `system-health-device-feedback is-${tlbxFeedback.tone}`;
    feedbackEl.textContent = tlbxFeedback.text;
    section.append(feedbackEl);
  }

  if (!device.online) {
    return section;
  }

  if (device.loading && !device.report) {
    const empty = document.createElement('div');
    empty.className = 'system-health-device-empty';
    empty.append(createSpinnerEl());
    const text = document.createElement('span');
    text.textContent = `Checking harnesses & MCP wiring on ${device.name}…`;
    empty.append(text);
    section.append(empty);
    return section;
  }

  if (device.error && !device.report) {
    const errEl = document.createElement('div');
    errEl.className = 'system-health-device-error';
    errEl.textContent = device.error;
    section.append(errEl);
    return section;
  }

  if (device.report) {
    const list = document.createElement('div');
    list.className = 'system-health-list';
    for (const harness of device.report.harnesses) {
      list.append(createHarnessRow(device, harness));
    }
    section.append(list);
  }

  return section;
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

function formatDialogMeta(): string {
  const onlineCount = fleetDevices.filter((d) => d.online).length;
  const localReport = getLocalReport();
  const parts: string[] = [];
  if (fleetDevices.length > 1) {
    parts.push(`${onlineCount} / ${fleetDevices.length} swarm devices online`);
  }
  if (localReport?.tlbxVersion) {
    parts.push(`tlbx v${localReport.tlbxVersion}`);
  }
  if (localReport?.workspace) {
    parts.push(localReport.workspace);
  }
  const checkedAt = localReport?.checkedAtUtc ? formatCheckedTime(localReport.checkedAtUtc) : null;
  if (checkedAt) {
    parts.push(`Checked ${checkedAt}`);
  }
  return parts.join(' · ') || 'System Health';
}

function renderDialogBody(): void {
  updateHeaderBusyState();
  if (!dialogEl) return;
  const body = dialogEl.querySelector<HTMLElement>('.system-health-body');
  const meta = dialogEl.querySelector<HTMLElement>('.system-health-meta');
  if (!body || !meta) return;

  body.replaceChildren();

  if (fleetDevices.length === 0 && loading) {
    meta.textContent = 'Scanning swarm devices & MCP wiring…';
    const spinner = document.createElement('div');
    spinner.className = 'system-health-empty';
    spinner.append(createSpinnerEl());
    const text = document.createElement('span');
    text.textContent = 'Inspecting connected devices, harnesses, and MCP configuration…';
    spinner.append(text);
    body.append(spinner);
    return;
  }

  meta.textContent = formatDialogMeta();
  renderStatusBanner(body);

  for (const device of fleetDevices) {
    body.append(createDeviceSection(device));
  }
}

function createAutoSelfHealToggle(): HTMLLabelElement {
  const wrap = document.createElement('label');
  wrap.className = 'system-health-autoheal-toggle';
  wrap.title =
    'Automatically launch a self-heal agent session if a local update fails or leaves the version unchanged';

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

  const fleetFixBtn = document.createElement('button');
  fleetFixBtn.type = 'button';
  fleetFixBtn.className = 'system-health-action-btn is-primary system-health-fleet-btn';
  fleetFixBtn.hidden = true;
  fleetFixBtn.addEventListener('click', () => {
    void repairAndUpdateDevices(fleetDevices);
  });
  fleetFixBtnEl = fleetFixBtn;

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

  headerActions.append(fleetFixBtn, createAutoSelfHealToggle(), refreshBtn, closeBtn);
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
  await fetchFleetHealth(forceRefresh);
  loading = false;
  renderDialogBody();
}

export function openSystemHealthModal(): void {
  const dialog = ensureDialog();
  if (!dialog.open) dialog.showModal();
  renderDialogBody();
  if (fleetDevices.length === 0 || !hasRunningActions()) {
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

  // Quiet background fleet check after initial render so startup stays instant.
  setTimeout(() => {
    void fetchFleetHealth(false);
  }, 2000);
}
