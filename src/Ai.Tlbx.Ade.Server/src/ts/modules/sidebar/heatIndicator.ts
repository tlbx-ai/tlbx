/** Text activity comes only from the server. CSS owns the finite cooldown;
 * transport bytes, replay and application busy state never rearm it. */
import { $sessionList } from '../../stores';
import {
  APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT,
  APP_SERVER_CONTROL_TURN_FAILED_EVENT,
  APP_SERVER_CONTROL_TURN_SUBMITTED_EVENT,
  type AppServerControlTurnAcceptedEventDetail,
  type AppServerControlTurnFailedEventDetail,
  type AppServerControlTurnSubmittedEventDetail,
} from '../appServerControl/input';
import { getCurrentLocale, t } from '../i18n';

const COOL_MS = 30_000;
const OPTIMISTIC_BUSY_TIMEOUT_MS = 15_000;
interface HeatState {
  stamp: string | null;
  activityAt: number | null;
  busy: boolean;
  optimisticBusy: boolean;
  optimisticBusyTimer: number | null;
  element: HTMLElement | null;
  cycle: boolean;
}
const sessions = new Map<string, HeatState>();
let unsubscribe: (() => void) | null = null;
function stateFor(id: string): HeatState {
  let state = sessions.get(id);
  if (!state) {
    state = {
      stamp: null,
      activityAt: null,
      busy: false,
      optimisticBusy: false,
      optimisticBusyTimer: null,
      element: null,
      cycle: false,
    };
    sessions.set(id, state);
  }
  return state;
}
function isEffectiveBusy(state: HeatState): boolean {
  return state.busy || state.optimisticBusy;
}
function clearOptimisticBusyTimer(state: HeatState): void {
  if (state.optimisticBusyTimer !== null) {
    window.clearTimeout(state.optimisticBusyTimer);
    state.optimisticBusyTimer = null;
  }
}
function markOptimisticBusy(id: string): void {
  if (!id) return;
  const state = stateFor(id);
  const wasBusy = isEffectiveBusy(state);
  clearOptimisticBusyTimer(state);
  state.optimisticBusy = true;
  state.activityAt = Date.now();
  state.optimisticBusyTimer = window.setTimeout(() => {
    state.optimisticBusyTimer = null;
    if (!state.optimisticBusy) return;
    state.optimisticBusy = false;
    if (!state.busy) {
      state.activityAt = Date.now();
      render(state);
    }
  }, OPTIMISTIC_BUSY_TIMEOUT_MS);
  if (!wasBusy) render(state);
}
function clearOptimisticBusy(id: string): void {
  const state = sessions.get(id);
  if (!state || !state.optimisticBusy) return;
  clearOptimisticBusyTimer(state);
  state.optimisticBusy = false;
  if (!state.busy) {
    render(state);
  }
}
function onTurnSubmitted(event: Event): void {
  const detail = (event as CustomEvent<AppServerControlTurnSubmittedEventDetail>).detail;
  if (detail.sessionId) markOptimisticBusy(detail.sessionId);
}
function onTurnAccepted(event: Event): void {
  const detail = (event as CustomEvent<AppServerControlTurnAcceptedEventDetail>).detail;
  if (detail.sessionId) markOptimisticBusy(detail.sessionId);
}
function onTurnFailed(event: Event): void {
  const detail = (event as CustomEvent<AppServerControlTurnFailedEventDetail>).detail;
  if (detail.sessionId) clearOptimisticBusy(detail.sessionId);
}
function ageOf(state: HeatState): number {
  if (isEffectiveBusy(state)) return 0;
  return state.activityAt === null ? COOL_MS : Math.max(0, Date.now() - state.activityAt);
}
function render(state: HeatState): void {
  if (!state.element) return;
  if (isEffectiveBusy(state) && !document.hidden) {
    state.element.dataset.heatBusy = 'true';
    state.element.style.removeProperty('--heat-age');
    state.element.style.setProperty('--heat-fade', 'none');
    state.element.style.setProperty('--heat-red', 'none');
    state.element.style.setProperty('--heat-blue', 'none');
    return;
  }
  delete state.element.dataset.heatBusy;
  const age = ageOf(state);
  const active = age < COOL_MS && !document.hidden;
  state.cycle = !state.cycle;
  const suffix = state.cycle ? 'a' : 'b';
  state.element.style.setProperty('--heat-age', `${-age}ms`);
  state.element.style.setProperty('--heat-fade', active ? `heat-fade-${suffix}` : 'none');
  state.element.style.setProperty('--heat-red', active ? `heat-red-${suffix}` : 'none');
  state.element.style.setProperty('--heat-blue', active ? `heat-blue-${suffix}` : 'none');
}
/** The timestamp orders events; server-provided age avoids client/server clock skew. */
export function recordTextActivity(id: string, stamp: string | null, ageMs: number | null): void {
  if (!stamp || ageMs === null || !Number.isFinite(ageMs)) return;
  const state = stateFor(id);
  if (state.stamp && stamp < state.stamp) return;
  const activityAt = Date.now() - Math.max(0, ageMs);
  if (stamp === state.stamp) {
    // A fresh snapshot can correct an event buffered while the browser was frozen.
    // Never make the same output younger; tolerate ordinary delivery jitter.
    if (state.activityAt !== null && activityAt < state.activityAt - 250) {
      state.activityAt = activityAt;
      render(state);
    }
    return;
  }
  state.stamp = stamp;
  state.activityAt = activityAt;
  render(state);
}
function syncBusyState(id: string, isBusy: boolean, supervisorState: string | null): boolean {
  if (isBusy) {
    const state = stateFor(id);
    const wasBusy = isEffectiveBusy(state);
    clearOptimisticBusyTimer(state);
    state.optimisticBusy = false;
    state.busy = true;
    state.activityAt = Date.now();
    if (!wasBusy) render(state);
    return true;
  }
  const existing = sessions.get(id);
  if (!existing) return false;
  if (existing.optimisticBusy && (supervisorState === 'blocked' || supervisorState === 'dead')) {
    clearOptimisticBusyTimer(existing);
    existing.optimisticBusy = false;
  }
  if (existing.busy) {
    existing.busy = false;
    existing.activityAt = Date.now();
    render(existing);
  } else if (existing.optimisticBusy) {
    return true;
  } else if (supervisorState === 'blocked' || supervisorState === 'dead') {
    render(existing);
  }
  return false;
}

function syncSessionSnapshot(session: ReturnType<typeof $sessionList.get>[number]): void {
  const supervisorState = session.supervisor?.state ?? null;
  const isBusy = session.appServerControlOnly && supervisorState === 'busy-turn';
  if (syncBusyState(session.id, isBusy, supervisorState)) return;
  if (session.appServerControlOnly && !session.supervisor?.lastTextOutputAt) {
    const state = sessions.get(session.id);
    if (state?.stamp) {
      state.stamp = null;
      state.activityAt = null;
      render(state);
    }
  }
  recordTextActivity(
    session.id,
    session.supervisor?.lastTextOutputAt ?? null,
    session.supervisor?.textActivityAgeMs ?? null,
  );
}

function syncSnapshots(): void {
  const list = $sessionList.get();
  for (const session of list) {
    syncSessionSnapshot(session);
  }
  pruneHeatSessions(list.map((session) => session.id));
}
export function registerHeatCanvas(id: string, element: HTMLElement): void {
  const state = stateFor(id);
  if (state.element === element) return;
  state.element = element;
  render(state);
}
export function unregisterHeatCanvas(id: string): void {
  const state = sessions.get(id);
  if (state) state.element = null;
}
export function pruneHeatSessions(ids: Iterable<string>): void {
  const valid = new Set(ids);
  for (const [id, state] of sessions.entries()) {
    if (!valid.has(id)) {
      clearOptimisticBusyTimer(state);
      sessions.delete(id);
    }
  }
}
export function getDisplayedSessionHeat(id: string): number {
  const state = sessions.get(id);
  if (!state) return 0;
  const age = ageOf(state);
  if (age >= COOL_MS) return 0;
  return 1 - age / COOL_MS;
}
export function getSessionActivityTitle(id: string): string {
  const state = sessions.get(id);
  if (state?.activityAt === null || !state) return '';
  const seconds = Math.floor(ageOf(state) / 1000);
  const unit =
    seconds < 60 ? 'second' : seconds < 3600 ? 'minute' : seconds < 86400 ? 'hour' : 'day';
  const divisor = unit === 'second' ? 1 : unit === 'minute' ? 60 : unit === 'hour' ? 3600 : 86400;
  const age = new Intl.RelativeTimeFormat(getCurrentLocale(), { numeric: 'always' }).format(
    -Math.floor(seconds / divisor),
    unit,
  );
  return `${t('agentView.lastOutput')}: ${age}`;
}
export function getSessionHeat(id: string): number {
  return getDisplayedSessionHeat(id);
}
function resume(): void {
  sessions.forEach(render);
}
export function initHeatIndicator(): void {
  if (unsubscribe) return;
  syncSnapshots();
  unsubscribe = $sessionList.subscribe(syncSnapshots);
  document.addEventListener('visibilitychange', resume);
  window.addEventListener('pageshow', resume);
  window.addEventListener(APP_SERVER_CONTROL_TURN_SUBMITTED_EVENT, onTurnSubmitted);
  window.addEventListener(APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT, onTurnAccepted);
  window.addEventListener(APP_SERVER_CONTROL_TURN_FAILED_EVENT, onTurnFailed);
}
export function destroyHeatIndicator(): void {
  unsubscribe?.();
  unsubscribe = null;
  document.removeEventListener('visibilitychange', resume);
  window.removeEventListener('pageshow', resume);
  window.removeEventListener(APP_SERVER_CONTROL_TURN_SUBMITTED_EVENT, onTurnSubmitted);
  window.removeEventListener(APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT, onTurnAccepted);
  window.removeEventListener(APP_SERVER_CONTROL_TURN_FAILED_EVENT, onTurnFailed);
  for (const state of sessions.values()) {
    clearOptimisticBusyTimer(state);
  }
  sessions.clear();
}
