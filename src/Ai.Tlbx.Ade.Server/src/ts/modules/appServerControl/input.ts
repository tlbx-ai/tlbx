import { interruptAppServerControlTurn, sendAppServerControlTurn } from '../../api/client';
import type {
  AppServerControlAttachmentReference,
  AppServerControlInterruptRequest,
  AppServerControlTurnRequest,
  AppServerControlTurnStartResponse,
} from '../../api/types';
import { $sessions } from '../../stores';
import { showAlert } from '../../utils/dialog';
import { t } from '../i18n';
import { getActiveTab } from '../sessionTabs';
import {
  acceptAppServerControlQuickSettings,
  createAppServerControlTurnRequestWithQuickSettings,
  getAppServerControlStartupState,
  waitForAntigravityQuickSettings,
  waitForAppServerControlSessionReady,
} from './quickSettings';
import {
  isPendingOrAttachingAcpSession,
  resolveLiveAcpSessionId,
  waitForAcpSessionReady,
} from './optimisticLaunch';

export const APP_SERVER_CONTROL_TURN_SUBMITTED_EVENT = 'midterm:appServerControl-turn-submitted';
export const APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT = 'midterm:appServerControl-turn-accepted';
export const APP_SERVER_CONTROL_TURN_FAILED_EVENT = 'midterm:appServerControl-turn-failed';
export const APP_SERVER_CONTROL_STOP_CHANGED_EVENT = 'midterm:appServerControl-stop-changed';
export const APP_SERVER_CONTROL_TURN_STATE_CHANGED_EVENT =
  'midterm:appServerControl-turn-state-changed';

const NATIVE_MID_TURN_STEER_PROVIDERS = new Set(['codex', 'claude']);

/**
 * True only for harnesses whose protocol natively injects mid-turn steering without
 * cancelling the active turn. ACP v1 harnesses (Antigravity, Gemini, Copilot, etc.)
 * and OpenCode emulate steering via cancel + reprompt, so prompts submitted mid-turn
 * must be queued as pending unless the user explicitly chooses to interrupt.
 */
export function supportsNativeMidTurnSteer(provider: string | null | undefined): boolean {
  if (!provider) return false;
  return NATIVE_MID_TURN_STEER_PROVIDERS.has(provider.trim().toLowerCase());
}

export interface AppServerControlTurnSubmittedEventDetail {
  optimisticId: string;
  sessionId: string;
  request: AppServerControlTurnRequest;
}

export interface AppServerControlTurnAcceptedEventDetail extends AppServerControlTurnSubmittedEventDetail {
  response: AppServerControlTurnStartResponse | null;
}

export interface AppServerControlTurnFailedEventDetail extends AppServerControlTurnSubmittedEventDetail {
  errorMessage: string;
}

export interface AppServerControlTurnExecutionSummary {
  turnId?: string | null;
  state?: string | null;
}

type AppServerControlTurnLifecycleEventDetail =
  | AppServerControlTurnSubmittedEventDetail
  | AppServerControlTurnAcceptedEventDetail
  | AppServerControlTurnFailedEventDetail;

interface AppServerControlTurnExecutionState {
  currentTurnId: string | null;
  currentTurnRunning: boolean;
  submittingTurn: boolean;
  pendingInterruptAfterSubmit: boolean;
  interruptInFlight: boolean;
}

const appServerControlTurnStates = new Map<string, AppServerControlTurnExecutionState>();

export function isAppServerControlActiveSession(sessionId: string | null | undefined): boolean {
  if (!sessionId) {
    return false;
  }

  const session = $sessions.get()[sessionId];
  return session?.appServerControlOnly === true && getActiveTab(sessionId) === 'agent';
}

export function createAppServerControlTurnRequest(
  text: string,
  attachments: AppServerControlAttachmentReference[] = [],
  sessionId?: string,
): AppServerControlTurnRequest {
  if (sessionId) {
    return createAppServerControlTurnRequestWithQuickSettings(sessionId, text, attachments);
  }

  return {
    text,
    model: null,
    effort: null,
    planMode: 'off',
    permissionMode: 'manual',
    attachments,
  };
}

export async function submitAppServerControlTurn(
  sessionId: string,
  request: AppServerControlTurnRequest,
): Promise<AppServerControlTurnStartResponse> {
  const normalizedRequest = normalizeAppServerControlTurnRequest(request);
  const optimisticId = dispatchSubmittedAppServerControlTurn(sessionId, normalizedRequest);
  const state = getOrCreateAppServerControlTurnState(sessionId);
  state.submittingTurn = true;

  try {
    const response = await sendAppServerControlTurnWithLifecycle(
      sessionId,
      optimisticId,
      normalizedRequest,
    );
    state.currentTurnId = response.turnId ?? state.currentTurnId;
    state.currentTurnRunning = true;
    await maybeInterruptAppServerControlTurnAfterSubmit(sessionId, state);
    return response;
  } catch (error) {
    clearQueuedInterrupt(sessionId, state);
    throw error;
  } finally {
    state.submittingTurn = false;
  }
}

/** The shared composer API retains native steering, with the same immediate local echo. */
export async function submitAppServerControlComposerPrompt(
  sessionId: string,
  request: AppServerControlTurnRequest,
  send: (
    sessionId: string,
    request: AppServerControlTurnRequest,
  ) => Promise<AppServerControlTurnStartResponse | null>,
  existingOptimisticId?: string,
): Promise<void> {
  const normalizedRequest = normalizeAppServerControlTurnRequest(request);
  const optimisticId =
    existingOptimisticId ?? dispatchSubmittedAppServerControlTurn(sessionId, normalizedRequest);
  let targetSessionId = sessionId;
  let state = getOrCreateAppServerControlTurnState(targetSessionId);
  state.submittingTurn = true;
  try {
    if (isPendingOrAttachingAcpSession(sessionId)) {
      targetSessionId = await waitForAcpSessionReady(sessionId);
      if (targetSessionId !== sessionId) {
        state.submittingTurn = false;
        state = getOrCreateAppServerControlTurnState(targetSessionId);
        state.submittingTurn = true;
      }
    }
    if (getAppServerControlStartupState(targetSessionId) === 'loading') {
      await waitForAppServerControlSessionReady(targetSessionId);
    }
    const effectiveRequest =
      targetSessionId !== sessionId
        ? normalizeAppServerControlTurnRequest(
            createAppServerControlTurnRequestWithQuickSettings(
              targetSessionId,
              normalizedRequest.text ?? '',
              normalizedRequest.attachments,
            ),
          )
        : normalizedRequest;
    const response = await send(targetSessionId, effectiveRequest);
    if (response) {
      acceptAppServerControlQuickSettings(
        targetSessionId,
        response.provider,
        response.quickSettings,
      );
      state.currentTurnId = response.turnId ?? state.currentTurnId;
      state.currentTurnRunning = true;
    }
    dispatchAppServerControlTurnEvent(APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT, {
      optimisticId,
      sessionId: targetSessionId,
      request: effectiveRequest,
      response,
    });
    await maybeInterruptAppServerControlTurnAfterSubmit(targetSessionId, state);
  } catch (error) {
    const liveId = resolveLiveAcpSessionId(targetSessionId);
    clearQueuedInterrupt(liveId, state);
    dispatchAppServerControlTurnEvent(APP_SERVER_CONTROL_TURN_FAILED_EVENT, {
      optimisticId,
      sessionId: liveId,
      request: normalizedRequest,
      errorMessage: String(error),
    });
    throw error;
  } finally {
    state.submittingTurn = false;
  }
}

export function failOptimisticAppServerControlTurn(
  sessionId: string,
  optimisticId: string,
  request: AppServerControlTurnRequest,
  errorMessage: string,
): void {
  dispatchAppServerControlTurnEvent(APP_SERVER_CONTROL_TURN_FAILED_EVENT, {
    optimisticId,
    sessionId,
    request: normalizeAppServerControlTurnRequest(request),
    errorMessage,
  });
}

export async function handleAppServerControlEscape(sessionId: string): Promise<boolean> {
  const state = getOrCreateAppServerControlTurnState(sessionId);
  if (state.currentTurnRunning && state.currentTurnId)
    return requestAppServerControlTurnInterrupt(sessionId, state, state.currentTurnId);
  if (state.submittingTurn) {
    state.pendingInterruptAfterSubmit = true;
    notifyStopChanged(sessionId);
    return true;
  }
  return false;
}

export function hasInterruptibleAppServerControlTurnWork(sessionId: string): boolean {
  const state = getOrCreateAppServerControlTurnState(sessionId);
  return state.currentTurnRunning || state.submittingTurn;
}

export function isAppServerControlStopPending(sessionId: string): boolean {
  const state = appServerControlTurnStates.get(sessionId);
  return Boolean(state?.pendingInterruptAfterSubmit || state?.interruptInFlight);
}

export function syncAppServerControlTurnExecutionState(
  sessionId: string,
  currentTurn: AppServerControlTurnExecutionSummary | null | undefined,
): void {
  const state = getOrCreateAppServerControlTurnState(sessionId);
  const turnId = currentTurn?.turnId?.trim() || null;
  const running = isRunningAppServerControlTurnState(currentTurn?.state);
  const wasRunning = state.currentTurnRunning;
  const wasStopping = isAppServerControlStopPending(sessionId);
  if (state.currentTurnId !== turnId || !running) state.interruptInFlight = false;
  state.currentTurnId = turnId;
  state.currentTurnRunning = running;
  if (wasStopping !== isAppServerControlStopPending(sessionId)) notifyStopChanged(sessionId);
  if (
    wasRunning !== running &&
    typeof window !== 'undefined' &&
    typeof window.dispatchEvent === 'function'
  ) {
    window.dispatchEvent(
      new CustomEvent(APP_SERVER_CONTROL_TURN_STATE_CHANGED_EVENT, {
        detail: { sessionId, running, turnId },
      }),
    );
  }
  if (turnId && running && state.pendingInterruptAfterSubmit)
    void requestAppServerControlTurnInterrupt(sessionId, state, turnId);
}

export function clearAppServerControlTurnSessionState(sessionId: string): void {
  appServerControlTurnStates.delete(sessionId);
}

function dispatchAppServerControlTurnEvent(
  name: string,
  detail: AppServerControlTurnLifecycleEventDetail,
): void {
  if (typeof window === 'undefined' || typeof window.dispatchEvent !== 'function') {
    return;
  }

  window.dispatchEvent(new CustomEvent(name, { detail }));
}

function createOptimisticTurnId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }

  return `optimistic-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
}

function normalizeAppServerControlTurnRequest(
  request: AppServerControlTurnRequest,
): AppServerControlTurnRequest {
  return {
    ...(request.text === undefined ? {} : { text: request.text }),
    ...(request.model === undefined ? {} : { model: request.model ?? null }),
    ...(request.effort === undefined ? {} : { effort: request.effort ?? null }),
    ...(request.planMode === undefined ? {} : { planMode: request.planMode ?? 'off' }),
    ...(request.permissionMode === undefined
      ? {}
      : { permissionMode: request.permissionMode ?? 'manual' }),
    ...(request.fastMode === undefined ? {} : { fastMode: request.fastMode ?? 'off' }),
    ...(request.configValues === undefined ? {} : { configValues: { ...request.configValues } }),
    attachments: request.attachments.map((attachment) => ({ ...attachment })),
  };
}

export function dispatchSubmittedAppServerControlTurn(
  sessionId: string,
  request: AppServerControlTurnRequest,
): string {
  const optimisticId = createOptimisticTurnId();
  dispatchAppServerControlTurnEvent(APP_SERVER_CONTROL_TURN_SUBMITTED_EVENT, {
    optimisticId,
    sessionId,
    request,
  });
  return optimisticId;
}

async function sendAppServerControlTurnWithLifecycle(
  sessionId: string,
  optimisticId: string,
  request: AppServerControlTurnRequest,
): Promise<AppServerControlTurnStartResponse> {
  let targetSessionId = sessionId;
  try {
    if (isPendingOrAttachingAcpSession(sessionId)) {
      targetSessionId = await waitForAcpSessionReady(sessionId);
    }
    if (getAppServerControlStartupState(targetSessionId) === 'loading') {
      await waitForAppServerControlSessionReady(targetSessionId);
    }
    await waitForAntigravityQuickSettings(targetSessionId);
    const response = await sendAppServerControlTurn(targetSessionId, request);
    acceptAppServerControlQuickSettings(targetSessionId, response.provider, response.quickSettings);
    dispatchAppServerControlTurnEvent(APP_SERVER_CONTROL_TURN_ACCEPTED_EVENT, {
      optimisticId,
      sessionId: targetSessionId,
      request,
      response,
    });
    return response;
  } catch (error) {
    dispatchAppServerControlTurnEvent(APP_SERVER_CONTROL_TURN_FAILED_EVENT, {
      optimisticId,
      sessionId: resolveLiveAcpSessionId(targetSessionId),
      request,
      errorMessage: String(error),
    });
    throw error;
  }
}

function getOrCreateAppServerControlTurnState(
  sessionId: string,
): AppServerControlTurnExecutionState {
  const existing = appServerControlTurnStates.get(sessionId);
  if (existing) return existing;
  const created: AppServerControlTurnExecutionState = {
    currentTurnId: null,
    currentTurnRunning: false,
    submittingTurn: false,
    pendingInterruptAfterSubmit: false,
    interruptInFlight: false,
  };
  appServerControlTurnStates.set(sessionId, created);
  return created;
}

function notifyStopChanged(sessionId: string): void {
  if (typeof window !== 'undefined')
    window.dispatchEvent(
      new CustomEvent(APP_SERVER_CONTROL_STOP_CHANGED_EVENT, { detail: sessionId }),
    );
}

function clearQueuedInterrupt(sessionId: string, state: AppServerControlTurnExecutionState): void {
  if (!state.pendingInterruptAfterSubmit) return;
  state.pendingInterruptAfterSubmit = false;
  notifyStopChanged(sessionId);
}

async function requestAppServerControlTurnInterrupt(
  sessionId: string,
  state: AppServerControlTurnExecutionState,
  turnId: string,
): Promise<boolean> {
  if (state.interruptInFlight) return true;

  state.pendingInterruptAfterSubmit = false;
  state.interruptInFlight = true;
  notifyStopChanged(sessionId);
  const request: AppServerControlInterruptRequest = { turnId };

  try {
    await interruptAppServerControlTurn(sessionId, request);
    return true;
  } catch (error) {
    if (
      appServerControlTurnStates.get(sessionId) === state &&
      state.currentTurnId === turnId &&
      state.currentTurnRunning
    ) {
      void showAlert(error instanceof Error ? error.message : String(error), {
        title: t('smartInput.stopFailed'),
      });
    }
    return false;
  } finally {
    if (appServerControlTurnStates.get(sessionId) === state && state.currentTurnId === turnId) {
      state.interruptInFlight = false;
      notifyStopChanged(sessionId);
    }
  }
}

async function maybeInterruptAppServerControlTurnAfterSubmit(
  sessionId: string,
  state: AppServerControlTurnExecutionState,
): Promise<void> {
  if (!state.pendingInterruptAfterSubmit) return;
  if (state.currentTurnId && state.currentTurnRunning) {
    await requestAppServerControlTurnInterrupt(sessionId, state, state.currentTurnId);
  } else {
    clearQueuedInterrupt(sessionId, state);
  }
}

function isRunningAppServerControlTurnState(state: string | null | undefined): boolean {
  const normalized = (state || '').trim().toLowerCase();
  return (
    normalized === 'running' ||
    normalized === 'in_progress' ||
    normalized === 'started' ||
    normalized === 'submitted'
  );
}
