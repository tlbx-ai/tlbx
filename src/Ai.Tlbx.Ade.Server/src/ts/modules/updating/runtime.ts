import type { UpdateType } from '../../api/types';
import { JS_BUILD_VERSION } from '../../constants';
import { $frontendRefreshState, $muxWsConnected, $stateWsConnected } from '../../stores';
import { createLogger } from '../logging';
import { t } from '../i18n';
import { reloadAppShell } from './appShellState';

type RestartFlowKind = 'update' | 'restart' | 'certificate';

interface UpdateProgressSnapshot {
  active?: boolean;
  phase?: string;
  percent?: number;
  bytesDownloaded?: number;
  totalBytes?: number;
  targetVersion?: string | null;
  message?: string;
  error?: string | null;
  details?: string | null;
}

interface UpdateResultSnapshot {
  found?: boolean;
  success?: boolean;
  message?: string;
  details?: string;
  rollbackAttempted?: boolean;
}

interface RestartLifecycleState {
  kind: RestartFlowKind;
  updateType: UpdateType | null;
  expectedServerVersion: string | null;
  observedServerVersion: string | null;
  overlay: HTMLDivElement;
  pollTimer: number | null;
  timeoutTimer: number | null;
  httpReady: boolean;
  restartObserved: boolean;
  versionReady: boolean;
  phase: 'waiting' | 'reloading' | 'failed' | 'complete';
  completionTimer: number | null;
  rollbackChecked: boolean;
}

const log = createLogger('update-runtime');
const HEALTH_POLL_INTERVAL_MS = 1500;
const PROGRESS_POLL_INTERVAL_MS = 450;
const RESTART_TIMEOUT_MS = 90000;
const OVERLAY_DISMISS_DELAY_MS = 700;

let lifecycle: RestartLifecycleState | null = null;
let progressOverlay: HTMLDivElement | null = null;
let progressPollTimer: number | null = null;
let initialized = false;

function escapeOverlayHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function formatMegabytes(bytes: number): string {
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

function computeOverallUpdatePercent(snapshot: UpdateProgressSnapshot): number {
  const phase = snapshot.phase ?? 'checking';
  const pct = Math.max(0, Math.min(100, snapshot.percent ?? 0));
  switch (phase) {
    case 'checking':
      return 6;
    case 'downloading':
      return Math.round(10 + pct * 0.45);
    case 'verifying':
      return 62;
    case 'extracting':
      return 70;
    case 'preflight':
      return 78;
    case 'staging':
      return 84;
    case 'restarting':
      return 90;
    default:
      return 15;
  }
}

function buildProgressOverlayHtml(
  message: string,
  options?: {
    spinner?: boolean;
    percent?: number | null;
    subtext?: string | null;
  },
): string {
  const spinner = options?.spinner ?? true;
  const percent = options?.percent;
  const subtext = options?.subtext;
  const barHtml =
    typeof percent === 'number'
      ? `<div class="restart-overlay-progress" role="progressbar" aria-valuenow="${percent}" aria-valuemin="0" aria-valuemax="100"><div class="restart-overlay-progress-fill" style="width:${Math.max(4, Math.min(100, percent))}%"></div></div>`
      : '';
  const subHtml = subtext
    ? `<div class="restart-overlay-subtext">${escapeOverlayHtml(subtext)}</div>`
    : '';
  return `
    <div class="restart-overlay-card">
      ${spinner ? '<div class="spinner"></div>' : ''}
      <div class="restart-overlay-message">${escapeOverlayHtml(message)}</div>
      ${barHtml}
      ${subHtml}
    </div>
  `;
}

function translate(key: string, fallback: string): string {
  const value = t(key);
  return value === key ? fallback : value;
}

function normalizeVersion(version: string | null | undefined): string | null {
  const trimmed = version?.trim();
  return trimmed ? trimmed : null;
}

function createOverlay(
  message: string,
  spinner = true,
  percent: number | null = null,
  subtext: string | null = null,
): HTMLDivElement {
  const overlay = document.createElement('div');
  overlay.className = 'restart-overlay';
  overlay.innerHTML = buildProgressOverlayHtml(message, { spinner, percent, subtext });
  document.body.appendChild(overlay);
  return overlay;
}

function setOverlayMessage(
  message: string,
  spinner = true,
  percent: number | null = null,
  subtext: string | null = null,
): void {
  if (!lifecycle) {
    return;
  }

  lifecycle.overlay.innerHTML = buildProgressOverlayHtml(message, { spinner, percent, subtext });
}

export function clearUpdateProgressOverlay(): void {
  if (progressPollTimer !== null) {
    clearInterval(progressPollTimer);
    progressPollTimer = null;
  }
  if (progressOverlay) {
    progressOverlay.remove();
    progressOverlay = null;
  }
}

function formatProgressSubtext(snapshot: UpdateProgressSnapshot): string {
  if (snapshot.phase === 'downloading' && snapshot.totalBytes && snapshot.totalBytes > 0) {
    return `${formatMegabytes(snapshot.bytesDownloaded ?? 0)} / ${formatMegabytes(snapshot.totalBytes)} (${snapshot.percent ?? 0}%)`;
  }
  return snapshot.message || '';
}

function renderProgressSnapshot(overlay: HTMLDivElement, snapshot: UpdateProgressSnapshot): void {
  if (snapshot.phase === 'idle') return;
  const heading = snapshot.targetVersion
    ? `Updating to v${snapshot.targetVersion}`
    : translate('update.updating', 'Updating...');
  overlay.innerHTML = buildProgressOverlayHtml(heading, {
    spinner: snapshot.phase !== 'failed',
    percent: snapshot.phase === 'failed' ? null : computeOverallUpdatePercent(snapshot),
    subtext: formatProgressSubtext(snapshot),
  });
}

function notifyHostRestarting(): void {
  if (
    typeof window !== 'undefined' &&
    typeof window.dispatchEvent === 'function' &&
    typeof Event === 'function'
  ) {
    window.dispatchEvent(new Event('tlbx-host-restarting'));
  }
}

export function beginUpdateProgressOverlay(targetVersion?: string | null): void {
  clearUpdateProgressOverlay();
  notifyHostRestarting();
  if (typeof document === 'undefined') {
    return;
  }

  const label = targetVersion
    ? `Preparing update to v${targetVersion}...`
    : translate('update.updating', 'Preparing update...');
  progressOverlay = createOverlay(label, true, 5, 'Checking release metadata...');

  const poll = async (): Promise<void> => {
    const activeOverlay = progressOverlay;
    if (!activeOverlay || typeof fetch !== 'function') return;
    try {
      const response = await fetch('/api/update/progress', { cache: 'no-store' });
      if (!response.ok || progressOverlay !== activeOverlay) return;
      const snapshot = (await response.json()) as UpdateProgressSnapshot;
      if (progressOverlay !== activeOverlay) return;
      if (snapshot.phase === 'failed') {
        clearUpdateProgressOverlay();
        return;
      }
      renderProgressSnapshot(activeOverlay, snapshot);
    } catch {
      // Server may have just entered restart; lifecycle handoff handles reconnection.
    }
  };

  progressPollTimer = window.setInterval(() => {
    void poll();
  }, PROGRESS_POLL_INTERVAL_MS);
  void poll();
}

function stopLifecycle(phase: RestartLifecycleState['phase']): void {
  if (!lifecycle) return;
  lifecycle.phase = phase;
  if (lifecycle.pollTimer !== null) clearInterval(lifecycle.pollTimer);
  if (lifecycle.timeoutTimer !== null) clearTimeout(lifecycle.timeoutTimer);
  if (lifecycle.completionTimer !== null) clearTimeout(lifecycle.completionTimer);
  lifecycle.pollTimer = lifecycle.timeoutTimer = lifecycle.completionTimer = null;
}
function clearLifecycle(): void {
  if (!lifecycle) {
    return;
  }

  stopLifecycle('complete');

  lifecycle.overlay.remove();
  lifecycle = null;
}

async function fetchServerVersion(): Promise<string | null> {
  const response = await fetch('/api/version', { cache: 'no-store' });
  if (!response.ok) {
    return null;
  }

  return normalizeVersion(await response.text());
}

function canAutoReload(): boolean {
  if (!lifecycle) {
    return false;
  }

  if (lifecycle.kind !== 'update') {
    return lifecycle.updateType === 'full';
  }

  if (lifecycle.expectedServerVersion) {
    return lifecycle.versionReady;
  }

  return lifecycle.restartObserved && lifecycle.httpReady;
}

function scheduleReload(): void {
  if (lifecycle?.phase !== 'waiting') {
    return;
  }

  stopLifecycle('reloading');
  setOverlayMessage(translate('update.refreshingUi', 'Refreshing UI...'));
  lifecycle.completionTimer = window.setTimeout(() => {
    reloadAppShell();
  }, 150);
}

function showFailureState(): void {
  if (!lifecycle) {
    return;
  }

  stopLifecycle('failed');

  const buttonLabel = translate('update.refreshUi', 'Refresh UI');
  const message = lifecycle.httpReady
    ? translate('update.restoringConnections', 'Restoring live connections...')
    : translate(
        'settings.diagnostics.restartFailed',
        'Server may not have restarted. Try refreshing the page.',
      );

  lifecycle.overlay.innerHTML = `
    <div class="restart-overlay-message">${message}</div>
    <button class="btn-primary restart-overlay-btn" type="button">${buttonLabel}</button>
  `;
  lifecycle.overlay
    .querySelector<HTMLButtonElement>('.restart-overlay-btn')
    ?.addEventListener('click', () => {
      reloadAppShell();
    });
}

function finishIfRecovered(): void {
  if (lifecycle?.phase !== 'waiting') {
    return;
  }

  if (canAutoReload()) {
    scheduleReload();
    return;
  }

  if (lifecycle.kind === 'update' && !lifecycle.expectedServerVersion) {
    return;
  }

  const socketsReady = $stateWsConnected.get() && $muxWsConnected.get();
  if (!socketsReady) {
    return;
  }

  const refreshState = $frontendRefreshState.get();
  if (refreshState?.status === 'required') {
    scheduleReload();
    return;
  }

  setOverlayMessage(
    refreshState
      ? translate(
          'update.refreshWhenConvenient',
          'Refresh when convenient. Terminals stay connected.',
        )
      : translate('update.serverBack', 'Server reconnected.'),
    false,
  );

  stopLifecycle('complete');

  lifecycle.completionTimer = window.setTimeout(() => {
    clearLifecycle();
  }, OVERLAY_DISMISS_DELAY_MS);
}

function showRollbackState(result: UpdateResultSnapshot, runningVersion: string | null): void {
  if (!lifecycle) {
    return;
  }

  stopLifecycle('failed');

  const title =
    result.rollbackAttempted && runningVersion
      ? `Update failed — rolled back to v${runningVersion}`
      : translate('update.applyFailed', 'Update failed');
  const message = result.message || 'The new version failed to start.';
  const detailsHtml = result.details
    ? `<pre class="restart-overlay-details">${escapeOverlayHtml(result.details)}</pre>`
    : '';
  const dismissLabel = translate('sidebar.updateDismiss', 'Dismiss');
  const logLabel = translate('update.viewUpdateLog', 'View update log');

  lifecycle.overlay.innerHTML = `
    <div class="restart-overlay-card restart-overlay-card-error">
      <div class="restart-overlay-message">${escapeOverlayHtml(title)}</div>
      <div class="restart-overlay-subtext">${escapeOverlayHtml(message)}</div>
      ${detailsHtml}
      <div class="restart-overlay-actions">
        <button class="btn-secondary restart-overlay-log-btn" type="button">${escapeOverlayHtml(logLabel)}</button>
        <button class="btn-primary restart-overlay-dismiss-btn" type="button">${escapeOverlayHtml(dismissLabel)}</button>
      </div>
    </div>
  `;
  lifecycle.overlay
    .querySelector<HTMLButtonElement>('.restart-overlay-dismiss-btn')
    ?.addEventListener('click', () => {
      clearLifecycle();
    });
  lifecycle.overlay
    .querySelector<HTMLButtonElement>('.restart-overlay-log-btn')
    ?.addEventListener('click', () => {
      window.open('/api/update/log', '_blank', 'noopener');
    });
}

async function fetchUpdateResultSnapshot(): Promise<UpdateResultSnapshot | null> {
  try {
    const response = await fetch('/api/update/result', { cache: 'no-store' });
    if (!response.ok) return null;
    return (await response.json()) as UpdateResultSnapshot;
  } catch {
    return null;
  }
}

async function handlePendingVersionMismatch(
  state: RestartLifecycleState,
  serverVersion: string | null,
): Promise<void> {
  if (state.restartObserved && !state.rollbackChecked) {
    state.rollbackChecked = true;
    const result = await fetchUpdateResultSnapshot();
    if (lifecycle !== state || state.phase !== 'waiting') return;
    if (!result?.found) state.rollbackChecked = false;
    if (result?.found && result.success === false) {
      showRollbackState(result, serverVersion);
      return;
    }
  }
  setOverlayMessage(
    translate('update.waitingForUpdatedServer', 'Waiting for the updated server...'),
    true,
    state.restartObserved ? 94 : 86,
    state.expectedServerVersion ? `Target: v${state.expectedServerVersion}` : null,
  );
}

async function pollServerHealth(): Promise<void> {
  if (lifecycle?.phase !== 'waiting') {
    return;
  }

  const state = lifecycle;
  try {
    const [healthResponse, serverVersion] = await Promise.all([
      fetch('/api/health', { cache: 'no-store' }),
      lifecycle.expectedServerVersion ? fetchServerVersion() : Promise.resolve<string | null>(null),
    ]);
    if (lifecycle !== state || state.phase !== 'waiting') return;
    if (!healthResponse.ok) {
      lifecycle.restartObserved = true;
      lifecycle.httpReady = false;
      return;
    }

    lifecycle.httpReady = true;
    if (lifecycle.expectedServerVersion) {
      lifecycle.observedServerVersion = serverVersion;
      lifecycle.versionReady = serverVersion === lifecycle.expectedServerVersion;
      if (!lifecycle.versionReady) {
        await handlePendingVersionMismatch(lifecycle, serverVersion);
        return;
      }
    }

    if (!($stateWsConnected.get() && $muxWsConnected.get())) {
      setOverlayMessage(
        translate('update.restoringConnections', 'Restoring live connections...'),
        true,
        96,
      );
    }

    finishIfRecovered();
  } catch {
    if (lifecycle !== state || state.phase !== 'waiting') return;
    lifecycle.restartObserved = true;
    lifecycle.httpReady = false;
    setOverlayMessage(
      translate('settings.diagnostics.restartingServer', 'Server is restarting...'),
      true,
      90,
      lifecycle.expectedServerVersion ? `Starting v${lifecycle.expectedServerVersion}...` : null,
    );
  }
}

function syncLifecycleFromConnections(): void {
  if (lifecycle?.phase !== 'waiting') {
    return;
  }

  if (!$stateWsConnected.get() || !$muxWsConnected.get()) {
    lifecycle.restartObserved = true;
    lifecycle.httpReady = false;
  }

  if (lifecycle.httpReady) {
    finishIfRecovered();
    return;
  }

  const reconnecting = !$stateWsConnected.get() || !$muxWsConnected.get();
  if (reconnecting) {
    setOverlayMessage(
      translate('settings.diagnostics.restartingServer', 'Server is restarting...'),
    );
  }
}

export function initUpdateRuntime(): void {
  if (initialized) {
    return;
  }

  initialized = true;
  $stateWsConnected.subscribe(() => {
    syncLifecycleFromConnections();
  });
  $muxWsConnected.subscribe(() => {
    syncLifecycleFromConnections();
  });
}

export function beginServerRestartLifecycle(
  kind: RestartFlowKind,
  options?: { updateType?: UpdateType | null; expectedServerVersion?: string | null },
): void {
  clearUpdateProgressOverlay();
  clearLifecycle();
  notifyHostRestarting();

  const expectedServerVersion = normalizeVersion(options?.expectedServerVersion ?? null);

  lifecycle = {
    kind,
    updateType: options?.updateType ?? null,
    expectedServerVersion,
    observedServerVersion: null,
    overlay: createOverlay(
      translate('settings.diagnostics.restartingServer', 'Server is restarting...'),
      true,
      kind === 'update' ? 88 : null,
      expectedServerVersion ? `Target: v${expectedServerVersion}` : null,
    ),
    pollTimer: null,
    timeoutTimer: null,
    httpReady: false,
    restartObserved: false,
    versionReady: expectedServerVersion === null,
    phase: 'waiting',
    completionTimer: null,
    rollbackChecked: false,
  };

  lifecycle.pollTimer = window.setInterval(() => {
    void pollServerHealth();
  }, HEALTH_POLL_INTERVAL_MS);

  lifecycle.timeoutTimer = window.setTimeout(() => {
    showFailureState();
  }, RESTART_TIMEOUT_MS);

  void pollServerHealth();
  log.info(
    () =>
      `Server restart lifecycle started (${kind}, updateType=${options?.updateType ?? 'none'}, expectedVersion=${expectedServerVersion ?? 'none'})`,
  );
}

export function setFrontendRefreshState(
  serverVersion: string,
  options?: {
    status?: 'available' | 'required';
    updateType?: UpdateType | 'unknown';
  },
): void {
  const current = $frontendRefreshState.get();
  const nextStatus = options?.status ?? 'available';
  const nextType = options?.updateType ?? 'unknown';

  if (current !== null && current.serverVersion === serverVersion) {
    if (current.status === nextStatus && current.updateType === nextType) {
      return;
    }
  }

  if (current === null) {
    $frontendRefreshState.set({
      clientVersion: JS_BUILD_VERSION,
      serverVersion,
      updateType: nextType,
      status: nextStatus,
      reason: 'server-update',
    });
    return;
  }

  $frontendRefreshState.set({
    clientVersion: current.clientVersion || JS_BUILD_VERSION,
    serverVersion,
    updateType: nextType,
    status: nextStatus,
    reason: 'server-update',
  });
}

export function clearFrontendRefreshState(): void {
  $frontendRefreshState.set(null);
}

export function requestFrontendRefresh(): void {
  reloadAppShell();
}
