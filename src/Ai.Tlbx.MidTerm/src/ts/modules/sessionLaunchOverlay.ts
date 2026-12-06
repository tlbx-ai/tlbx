export type LaunchSurface = 'agent' | 'terminal';

export type LaunchPhase = 'session' | 'runtime' | 'harness' | 'ready';

export interface LaunchOverlayMeta {
  provider: string;
  label: string;
  surface: LaunchSurface;
  phase?: LaunchPhase;
}

interface ActiveLaunch {
  startedAt: number;
  provider: string;
  label: string;
  surface: LaunchSurface;
  phase: LaunchPhase;
  overlayEl: HTMLDivElement | null;
  timerEl: HTMLSpanElement | null;
  rafId: number | null;
}

const BEST_MS_STORAGE_KEY = 'tlbx.launchBestMs.v1';
const MIN_RECORDABLE_MS = 25;
const MAX_RECORDABLE_MS = 120_000;

const activeLaunches = new Map<string, ActiveLaunch>();
let cachedBestMap: Record<string, number> | null = null;

function getBestMap(): Record<string, number> {
  if (cachedBestMap) return cachedBestMap;
  try {
    const raw = window.localStorage.getItem(BEST_MS_STORAGE_KEY);
    if (raw) {
      const parsed = JSON.parse(raw) as unknown;
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        cachedBestMap = { ...(parsed as Record<string, number>) };
        return cachedBestMap;
      }
    }
  } catch {
    // Storage may be unavailable in restricted contexts.
  }
  cachedBestMap = {};
  return cachedBestMap;
}

function saveBestMap(map: Record<string, number>): void {
  cachedBestMap = map;
  try {
    window.localStorage.setItem(BEST_MS_STORAGE_KEY, JSON.stringify(map));
  } catch {
    // Ignore storage quota / privacy mode errors.
  }
}

export function getLaunchBestMs(providerKey: string): number | null {
  const value = getBestMap()[providerKey];
  return typeof value === 'number' && Number.isFinite(value) && value > 0 ? value : null;
}

export function recordLaunchTimingMs(
  providerKey: string,
  elapsedMs: number,
): { bestMs: number | null; isNewBest: boolean } {
  const rounded = Math.round(elapsedMs);
  if (rounded < MIN_RECORDABLE_MS || rounded > MAX_RECORDABLE_MS) {
    return { bestMs: getLaunchBestMs(providerKey), isNewBest: false };
  }
  const map = getBestMap();
  const prev = map[providerKey];
  if (typeof prev !== 'number' || !Number.isFinite(prev) || rounded < prev) {
    map[providerKey] = rounded;
    saveBestMap(map);
    return { bestMs: rounded, isNewBest: typeof prev === 'number' && Number.isFinite(prev) };
  }
  return { bestMs: prev, isNewBest: false };
}

export function formatLaunchDuration(ms: number): string {
  const safe = Math.max(0, Math.round(ms));
  if (safe < 1000) {
    return `${safe} ms`;
  }
  return `${(safe / 1000).toFixed(2)}s`;
}

function makeBestKey(provider: string, surface: LaunchSurface): string {
  return `${provider.toLowerCase()}:${surface}`;
}

export function beginSessionLaunch(key: string, meta: LaunchOverlayMeta): void {
  stopLaunchTicker(activeLaunches.get(key));
  activeLaunches.set(key, {
    startedAt: performance.now(),
    provider: meta.provider,
    label: meta.label,
    surface: meta.surface,
    phase: meta.phase ?? 'session',
    overlayEl: null,
    timerEl: null,
    rafId: null,
  });
}

export function bindLaunchToSession(
  fromKey: string,
  sessionId: string,
  nextPhase?: LaunchPhase,
): void {
  const existing = activeLaunches.get(fromKey);
  if (!existing) return;
  activeLaunches.delete(fromKey);
  if (nextPhase) {
    existing.phase = nextPhase;
  }
  activeLaunches.set(sessionId, existing);
}

export function cancelSessionLaunch(key: string): void {
  const entry = activeLaunches.get(key);
  if (!entry) return;
  stopLaunchTicker(entry);
  entry.overlayEl?.remove();
  activeLaunches.delete(key);
}

export function hasActiveSessionLaunch(sessionId: string): boolean {
  return activeLaunches.has(sessionId);
}

function getPhaseIndex(phase: LaunchPhase): number {
  switch (phase) {
    case 'session':
      return 0;
    case 'runtime':
      return 1;
    case 'harness':
      return 2;
    case 'ready':
      return 3;
  }
}

function getPhaseLabels(surface: LaunchSurface): [string, string, string] {
  return surface === 'agent' ? ['Session', 'Runtime', 'Harness'] : ['Session', 'Shell', 'Ready'];
}

function syncPhaseNodes(overlayEl: HTMLDivElement, phase: LaunchPhase): void {
  const activeIdx = getPhaseIndex(phase);
  const steps = overlayEl.querySelectorAll<HTMLElement>('.sl-launch-step');
  steps.forEach((step, idx) => {
    step.classList.toggle('is-done', idx < activeIdx);
    step.classList.toggle('is-active', idx === activeIdx);
  });
}

function startLaunchTicker(entry: ActiveLaunch): void {
  if (entry.rafId !== null) return;
  let lastPaint = 0;
  const tick = (now: number): void => {
    if (!entry.overlayEl || !entry.timerEl || !entry.overlayEl.isConnected) {
      entry.rafId = null;
      return;
    }
    if (now - lastPaint >= 33) {
      lastPaint = now;
      entry.timerEl.textContent = formatLaunchDuration(performance.now() - entry.startedAt);
    }
    entry.rafId = window.requestAnimationFrame(tick);
  };
  entry.rafId = window.requestAnimationFrame(tick);
}

function stopLaunchTicker(entry: ActiveLaunch | undefined): void {
  if (!entry) return;
  if (entry.rafId !== null) {
    window.cancelAnimationFrame(entry.rafId);
    entry.rafId = null;
  }
}

export function mountOrUpdateLaunchOverlay(
  sessionId: string,
  container: HTMLElement,
  meta: LaunchOverlayMeta,
): void {
  let entry = activeLaunches.get(sessionId);
  if (!entry) {
    entry = {
      startedAt: performance.now(),
      provider: meta.provider,
      label: meta.label,
      surface: meta.surface,
      phase: meta.phase ?? 'runtime',
      overlayEl: null,
      timerEl: null,
      rafId: null,
    };
    activeLaunches.set(sessionId, entry);
  } else {
    if (meta.phase) entry.phase = meta.phase;
    if (meta.label) entry.label = meta.label;
  }

  let overlay = entry.overlayEl;
  if (!overlay || overlay.parentElement !== container) {
    overlay?.remove();
    overlay = document.createElement('div');
    overlay.className = 'sl-launch-overlay';
    overlay.dataset.launchSessionId = sessionId;
    overlay.setAttribute('aria-live', 'polite');

    const card = document.createElement('div');
    card.className = 'sl-launch-card';

    const header = document.createElement('div');
    header.className = 'sl-launch-header';

    const titleWrap = document.createElement('div');
    titleWrap.className = 'sl-launch-title-wrap';

    const pulse = document.createElement('span');
    pulse.className = 'sl-launch-pulse';
    pulse.setAttribute('aria-hidden', 'true');

    const title = document.createElement('span');
    title.className = 'sl-launch-title';
    title.textContent = entry.label;

    titleWrap.append(pulse, title);

    const timer = document.createElement('span');
    timer.className = 'sl-launch-timer';
    timer.textContent = formatLaunchDuration(performance.now() - entry.startedAt);

    header.append(titleWrap, timer);

    const track = document.createElement('div');
    track.className = 'sl-launch-track';
    const sweep = document.createElement('div');
    sweep.className = 'sl-launch-sweep';
    track.append(sweep);

    const stepsRow = document.createElement('div');
    stepsRow.className = 'sl-launch-steps';
    for (const stepLabel of getPhaseLabels(entry.surface)) {
      const step = document.createElement('span');
      step.className = 'sl-launch-step';
      const dot = document.createElement('span');
      dot.className = 'sl-launch-step-dot';
      const text = document.createElement('span');
      text.textContent = stepLabel;
      step.append(dot, text);
      stepsRow.append(step);
    }

    card.append(header, track, stepsRow);

    const bestMs = getLaunchBestMs(makeBestKey(entry.provider, entry.surface));
    if (bestMs !== null) {
      const footer = document.createElement('div');
      footer.className = 'sl-launch-best';
      footer.textContent = `Best ${formatLaunchDuration(bestMs)}`;
      card.append(footer);
    }

    overlay.append(card);
    container.append(overlay);
    entry.overlayEl = overlay;
    entry.timerEl = timer;
  }

  syncPhaseNodes(overlay, entry.phase);
  startLaunchTicker(entry);
}

/**
 * Immediately removes the launch overlay (0 ms added delay) and shows a subtle,
 * non-interactive completion speed pill that auto-fades out.
 */
export function beginLauncherSessionTelemetry(
  tempId: string,
  provider: string,
  surfaceMode: 'acp' | 'tui' | undefined,
): void {
  const isAgentSurface = provider !== 'terminal' && surfaceMode !== 'tui';
  const label = isAgentSurface
    ? `${provider} · ACP`
    : surfaceMode === 'tui'
      ? `${provider} · TUI`
      : 'Terminal';
  beginSessionLaunch(tempId, {
    provider,
    label,
    surface: isAgentSurface ? 'agent' : 'terminal',
    phase: 'session',
  });
}

export function buildLauncherSessionRequest<TShell>(
  cols: number,
  rows: number,
  shell: TShell,
  workingDirectory: string | null | undefined,
  tuiCommand: string | null | undefined,
): {
  cols: number;
  rows: number;
  shell: TShell;
  workingDirectory?: string;
  launchCommand?: string;
} {
  const cwd = workingDirectory?.trim();
  const cmd = tuiCommand?.trim();
  return {
    cols,
    rows,
    shell,
    ...(cwd ? { workingDirectory: cwd } : {}),
    ...(cmd ? { launchCommand: cmd } : {}),
  };
}

export function buildWorkerLaunchPayload<TShell>(
  base: {
    cols: number;
    rows: number;
    shell: TShell;
    workingDirectory?: string;
    launchCommand?: string;
  },
  profile: string,
  resumeThreadId: string | null | undefined,
) {
  return {
    ...base,
    agentControlled: false,
    injectGuidance: true,
    profile,
    resumeThreadId: resumeThreadId ?? null,
    appServerControlOnly: true,
    launchDelayMs: 0,
    slashCommands: [] as string[],
    slashCommandDelayMs: 350,
  };
}

export function syncAgentLaunchOverlay(
  sessionId: string,
  panel: HTMLDivElement,
  provider: string | null | undefined,
  phase: LaunchPhase,
): void {
  // Only show the launch telemetry overlay for sessions actually being launched in this browser tab,
  // never when reconnecting/reopening an already-existing session (e.g. mobile over lnk.tlbx.ai).
  if (!hasActiveSessionLaunch(sessionId)) return;
  const historyShell = panel.querySelector<HTMLElement>('.agent-history-shell');
  if (!historyShell) return;
  const resolved = provider || 'agent';
  mountOrUpdateLaunchOverlay(sessionId, historyShell, {
    provider: resolved,
    label: `${resolved} · ACP`,
    surface: 'agent',
    phase,
  });
}

export function completeSessionLaunch(
  sessionId: string,
  toastContainer?: HTMLElement | null,
): void {
  const entry = activeLaunches.get(sessionId);
  if (!entry) return;
  activeLaunches.delete(sessionId);
  stopLaunchTicker(entry);
  entry.overlayEl?.remove();

  const elapsedMs = performance.now() - entry.startedAt;
  const bestKey = makeBestKey(entry.provider, entry.surface);
  const { isNewBest } = recordLaunchTimingMs(bestKey, elapsedMs);

  if (!toastContainer || !toastContainer.isConnected || elapsedMs < MIN_RECORDABLE_MS) {
    return;
  }

  toastContainer.querySelectorAll('.sl-launch-toast').forEach((el) => {
    el.remove();
  });
  const toast = document.createElement('div');
  toast.className = isNewBest ? 'sl-launch-toast is-best' : 'sl-launch-toast';
  toast.textContent = isNewBest
    ? `⚡ ${formatLaunchDuration(elapsedMs)} · New best`
    : `⚡ ${formatLaunchDuration(elapsedMs)}`;
  toastContainer.append(toast);
  window.setTimeout(() => {
    toast.classList.add('is-fading');
    window.setTimeout(() => {
      toast.remove();
    }, 350);
  }, 1900);
}

export function resetLaunchOverlayStateForTests(): void {
  for (const entry of activeLaunches.values()) {
    stopLaunchTicker(entry);
    entry.overlayEl?.remove();
  }
  activeLaunches.clear();
  cachedBestMap = null;
}
