import { requireNativeAgentConsent } from '../modules/appServerControl/nativeAiConsent';
import {
  type AppServerControlCommandAcceptedResponse,
  type AppServerControlConfigureRequest,
  type AppServerControlConfigureResponse,
  type AppServerControlHistoryDelta,
  type AppServerControlHistoryPatch,
  type AppServerControlHistorySnapshot,
  type AppServerControlGoalSetRequest,
  type AppServerControlGoalResponse,
  type AppServerControlHistoryWindowResponse,
  type AppServerControlRequestDecisionRequest,
  type AppServerControlTurnRequest,
  type AppServerControlTurnStartResponse,
  type AppServerControlUserInputAnswerRequest,
} from './types';
import { NativeHistoryDecoder } from './nativeHistoryDecoder';
import { AppServerControlHttpError } from './errors';
import { ReconnectController } from '../utils/reconnect';
import { createWsUrl } from '../utils/websocket';
import { socketProgressTimeoutMs } from '../modules/comms/socketReadiness';
import { handleAuthenticatedWebSocketClose } from '../modules/auth/sessionLifetime';

type AppServerControlWsRequestAction =
  | 'attach'
  | 'detach'
  | 'history.window.get'
  | 'turn.submit'
  | 'runtime.configure'
  | 'runtime.recover'
  | 'thread.goal.set'
  | 'thread.goal.get'
  | 'thread.goal.clear'
  | 'request.approve'
  | 'request.decline'
  | 'request.resolve'
  | 'userInput.resolve';

type AppServerControlWsPending =
  | { resolve: () => void; reject: (error: unknown) => void; kind: 'ack' }
  | {
      resolve: (value: AppServerControlHistorySnapshot) => void;
      reject: (error: unknown) => void;
      kind: 'historyWindow';
    }
  | {
      resolve: (value: AppServerControlTurnStartResponse) => void;
      reject: (error: unknown) => void;
      kind: 'turnStarted';
    }
  | {
      resolve: (value: AppServerControlCommandAcceptedResponse) => void;
      reject: (error: unknown) => void;
      kind: 'commandAccepted';
    };

type AppServerControlSubscriptionCallbacks = {
  onPatch(patch: AppServerControlHistoryDelta): void;
  onHistoryWindow?(historyWindow: AppServerControlHistorySnapshot): unknown;
  onResubscribe?(): void;
  onOpen?(): void;
  onError?(error: Event): void;
};

type AppServerControlSessionSubscription = {
  afterSequence: number;
  historyWindow?: {
    startIndex?: number;
    count?: number;
    viewportWidth?: number;
    windowRevision?: string;
  };
  listeners: Set<AppServerControlSubscriptionCallbacks>;
};

type AppServerControlServerMessage =
  | { type: 'ack'; id: string; action: string; sessionId: string }
  | { type: 'error'; id?: string; action?: string; sessionId?: string; message: string }
  | {
      type: 'history.window';
      id?: string;
      sessionId: string;
      windowRevision?: string | null;
      historyWindow: AppServerControlHistoryWindowResponse;
    }
  | { type: 'history.patch'; sessionId: string; patch: AppServerControlHistoryPatch }
  | {
      type: 'turnStarted';
      id: string;
      sessionId: string;
      response: AppServerControlTurnStartResponse;
    }
  | {
      type: 'commandAccepted';
      id: string;
      sessionId: string;
      response: AppServerControlCommandAcceptedResponse;
    };
type PendingAppServerControlServerMessage = Exclude<
  AppServerControlServerMessage,
  { type: 'history.patch' }
>;

const reconnect = new ReconnectController();
const subscriptions = new Map<string, AppServerControlSessionSubscription>();
const pending = new Map<string, AppServerControlWsPending>();
const pendingTimeouts = new Map<string, ReturnType<typeof globalThis.setTimeout>>();
const APP_SERVER_CONTROL_CONNECT_TIMEOUT_MS = 4000;
const APP_SERVER_CONTROL_HISTORY_REQUEST_TIMEOUT_MS = 5000;
const APP_SERVER_CONTROL_COMMAND_REQUEST_TIMEOUT_MS = 30000;
const SUBSCRIBE_RETRY_BASE_DELAY_MS = 1000;
const SUBSCRIBE_RETRY_MAX_DELAY_MS = 30_000;
const subscribeRetryTimers = new Map<string, ReturnType<typeof globalThis.setTimeout>>();
const subscribeRetryAttempts = new Map<string, number>();
let ws: WebSocket | null = null;
let connectPromise: Promise<void> | null = null;
let connectReject: ((error: Error) => void) | null = null;
let connectTimeout: ReturnType<typeof globalThis.setTimeout> | null = null;
let connectionGeneration = 0;
let browserBackgroundSuspended = false;

function createAppServerControlWsError(detail: string): Error {
  return new AppServerControlHttpError(400, detail);
}

function createRequestId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }

  return `appServerControl-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
}

function buildHistoryWindow(
  startIndex: number | undefined,
  count: number | undefined,
  viewportWidth: number | undefined,
  windowRevision: string | undefined,
): AppServerControlSessionSubscription['historyWindow'] | undefined {
  if (
    startIndex === undefined &&
    count === undefined &&
    viewportWidth === undefined &&
    !windowRevision
  ) {
    return undefined;
  }

  return {
    ...(startIndex === undefined ? {} : { startIndex }),
    ...(count === undefined ? {} : { count }),
    ...(viewportWidth === undefined ? {} : { viewportWidth }),
    ...(windowRevision ? { windowRevision } : {}),
  };
}

function historyWindowsEqual(
  left: AppServerControlSessionSubscription['historyWindow'] | undefined,
  right: AppServerControlSessionSubscription['historyWindow'] | undefined,
): boolean {
  return (
    left?.startIndex === right?.startIndex &&
    left?.count === right?.count &&
    left?.viewportWidth === right?.viewportWidth &&
    left?.windowRevision === right?.windowRevision
  );
}

function normalizeHistoryWindowResponse(
  historyWindow: AppServerControlHistoryWindowResponse,
  windowRevision: string | null | undefined,
): AppServerControlHistorySnapshot {
  return {
    ...historyWindow,
    windowRevision: windowRevision ?? null,
  };
}

function rejectAllPending(error: Error): void {
  for (const [id, request] of pending) {
    clearPendingTimeout(id);
    request.reject(error);
  }

  pending.clear();
}

function clearPendingTimeout(id: string): void {
  const timeout = pendingTimeouts.get(id);
  if (timeout === undefined) {
    return;
  }

  globalThis.clearTimeout(timeout);
  pendingTimeouts.delete(id);
}

function armPendingTimeout(id: string, timeoutMs: number): void {
  clearPendingTimeout(id);
  pendingTimeouts.set(
    id,
    globalThis.setTimeout(() => {
      pendingTimeouts.delete(id);
      const request = pending.get(id);
      if (!request) {
        return;
      }

      pending.delete(id);
      request.reject(createAppServerControlWsError('AppServerControl request timed out.'));
    }, timeoutMs),
  );
}

function dispatchSubscriptionOpen(): void {
  for (const subscription of subscriptions.values()) {
    for (const listener of subscription.listeners) {
      listener.onOpen?.();
    }
  }
}

function dispatchSubscriptionError(error: Event): void {
  for (const subscription of subscriptions.values()) {
    for (const listener of subscription.listeners) {
      listener.onError?.(error);
    }
  }
}

function clearSubscribeRetry(sessionId: string, resetAttempts = false): void {
  const timer = subscribeRetryTimers.get(sessionId);
  if (timer !== undefined) {
    globalThis.clearTimeout(timer);
    subscribeRetryTimers.delete(sessionId);
  }
  if (resetAttempts) {
    subscribeRetryAttempts.delete(sessionId);
  }
}

function clearAllSubscribeRetries(resetAttempts = false): void {
  for (const timer of subscribeRetryTimers.values()) {
    globalThis.clearTimeout(timer);
  }
  subscribeRetryTimers.clear();
  if (resetAttempts) {
    subscribeRetryAttempts.clear();
  }
}

export function isAgentSubscriptionRetrying(sessionId: string): boolean {
  return subscribeRetryAttempts.has(sessionId);
}

function scheduleSubscribeRetry(sessionId: string): void {
  if (browserBackgroundSuspended || ws?.readyState !== WebSocket.OPEN) {
    return;
  }
  if (!subscriptions.has(sessionId) || subscribeRetryTimers.has(sessionId)) {
    return;
  }

  const attempts = subscribeRetryAttempts.get(sessionId) ?? 0;
  subscribeRetryAttempts.set(sessionId, attempts + 1);
  // Link aliases share a live browser socket even when their upstream
  // disappears. Bound the wait after a long outage without replaying commands.
  const remote = /^r[0-9a-f]{7}$/.test(sessionId);
  const delayMs = Math.min(
    remote ? 4000 : SUBSCRIBE_RETRY_MAX_DELAY_MS,
    (remote ? 250 : SUBSCRIBE_RETRY_BASE_DELAY_MS) * 2 ** Math.min(attempts, 6),
  );
  const timer = globalThis.setTimeout(() => {
    retryPendingAgentSubscription(sessionId);
  }, delayMs);
  subscribeRetryTimers.set(sessionId, timer);
}

// A peer can return between two retries without the browser socket closing.
// Only resend a pending read subscription, preserving the history cursor.
export function retryPendingAgentSubscription(sessionId: string): void {
  if (!subscribeRetryTimers.has(sessionId)) return;
  clearSubscribeRetry(sessionId);
  if (browserBackgroundSuspended || ws?.readyState !== WebSocket.OPEN) return;
  const current = subscriptions.get(sessionId);
  if (!current) {
    subscribeRetryAttempts.delete(sessionId);
    return;
  }
  resubscribe(sessionId, current);
}

function resubscribe(sessionId: string, current: AppServerControlSessionSubscription): void {
  for (const listener of current.listeners) listener.onResubscribe?.();
  sendRaw({
    type: 'subscribe',
    sessionId,
    afterSequence: current.afterSequence,
    historyWindow: current.historyWindow,
  });
}

function markSubscriptionConnected(sessionId: string): void {
  const recovering = subscribeRetryAttempts.has(sessionId);
  clearSubscribeRetry(sessionId, true);
  if (recovering) {
    const current = subscriptions.get(sessionId);
    if (current) for (const listener of current.listeners) listener.onOpen?.();
  }
}

function resubscribeAll(): void {
  clearAllSubscribeRetries(true);
  for (const [sessionId, subscription] of subscriptions) {
    resubscribe(sessionId, subscription);
  }
}

function resolvePendingRequest<TKind extends AppServerControlWsPending['kind']>(
  id: string,
  kind: TKind,
): Extract<AppServerControlWsPending, { kind: TKind }> | null {
  const request = pending.get(id);
  if (!request || request.kind !== kind) {
    return null;
  }

  clearPendingTimeout(id);
  pending.delete(id);
  return request as Extract<AppServerControlWsPending, { kind: TKind }>;
}

function handleHistoryWindowMessage(
  message: Extract<AppServerControlServerMessage, { type: 'history.window' }>,
): void {
  if (!message.id) {
    const subscription = subscriptions.get(message.sessionId);
    if (!subscription) {
      return;
    }

    markSubscriptionConnected(message.sessionId);

    if (
      subscription.historyWindow?.windowRevision &&
      message.windowRevision &&
      subscription.historyWindow.windowRevision !== message.windowRevision
    ) {
      return;
    }

    let anyAccepted = false;
    const normalized = normalizeHistoryWindowResponse(
      message.historyWindow,
      message.windowRevision,
    );
    for (const listener of subscription.listeners) {
      const res = listener.onHistoryWindow?.(normalized);
      if (res !== false) {
        anyAccepted = true;
      }
    }
    if (anyAccepted || subscription.listeners.size === 0) {
      subscription.afterSequence = Math.max(
        subscription.afterSequence,
        message.historyWindow.latestSequence,
      );
    }
    return;
  }

  resolvePendingRequest(message.id, 'historyWindow')?.resolve(
    normalizeHistoryWindowResponse(message.historyWindow, message.windowRevision),
  );
}

function handleSubscriptionSequenceUpdate(
  sessionId: string,
  nextSequence: number,
  onFound?: (subscription: AppServerControlSessionSubscription) => void,
): void {
  const subscription = subscriptions.get(sessionId);
  if (!subscription) {
    return;
  }

  subscription.afterSequence = Math.max(subscription.afterSequence, nextSequence);
  onFound?.(subscription);
}

function handleErrorMessage(
  message: Extract<AppServerControlServerMessage, { type: 'error' }>,
): void {
  if (!message.id) {
    if (message.action === 'subscribe' && message.sessionId) {
      const subscription = subscriptions.get(message.sessionId);
      if (subscription) {
        const errEvent = new Event('error');
        for (const listener of subscription.listeners) {
          listener.onError?.(errEvent);
        }
        scheduleSubscribeRetry(message.sessionId);
      }
    }
    return;
  }

  const request = pending.get(message.id);
  if (!request) {
    return;
  }

  clearPendingTimeout(message.id);
  pending.delete(message.id);
  request.reject(createAppServerControlWsError(message.message));
}

const pendingMessageHandlers: {
  [TType in PendingAppServerControlServerMessage['type']]: (
    message: Extract<PendingAppServerControlServerMessage, { type: TType }>,
  ) => void;
} = {
  ack: (message) => {
    if (message.action === 'subscribe' && message.sessionId) {
      markSubscriptionConnected(message.sessionId);
    }
    resolvePendingRequest(message.id, 'ack')?.resolve();
  },
  error: handleErrorMessage,
  'history.window': handleHistoryWindowMessage,
  turnStarted: (message) => {
    resolvePendingRequest(message.id, 'turnStarted')?.resolve(message.response);
  },
  commandAccepted: (message) => {
    resolvePendingRequest(message.id, 'commandAccepted')?.resolve(message.response);
  },
};

function isSubscriptionServerMessage(
  message: AppServerControlServerMessage,
): message is Extract<AppServerControlServerMessage, { type: 'history.patch' }> {
  return message.type === 'history.patch';
}

function handlePendingServerMessage(message: PendingAppServerControlServerMessage): void {
  const handler = pendingMessageHandlers[message.type] as (
    pendingMessage: PendingAppServerControlServerMessage,
  ) => void;
  handler(message);
}

function emitSubscriptionPatch(sessionId: string, patch: AppServerControlHistoryDelta): void {
  markSubscriptionConnected(sessionId);
  handleSubscriptionSequenceUpdate(sessionId, patch.latestSequence, (subscription) => {
    for (const listener of subscription.listeners) {
      listener.onPatch(patch);
    }
  });
}

function handleServerMessage(message: AppServerControlServerMessage): void {
  if (!isSubscriptionServerMessage(message)) {
    handlePendingServerMessage(message);
    return;
  }

  emitSubscriptionPatch(message.sessionId, message.patch);
}

function sendRaw(payload: unknown): void {
  if (ws?.readyState === WebSocket.OPEN) {
    ws.send(JSON.stringify(payload));
  }
}

function clearConnectTimeout(): void {
  if (connectTimeout === null) {
    return;
  }

  globalThis.clearTimeout(connectTimeout);
  connectTimeout = null;
}

function rejectConnectAttempt(error: Error): void {
  const reject = connectReject;
  clearConnectTimeout();
  connectPromise = null;
  connectReject = null;
  reject?.(error);
}

const decoders = new WeakMap<WebSocket, NativeHistoryDecoder>();

function closeSupersededSocket(socket: WebSocket | null): void {
  if (!socket) {
    return;
  }

  decoders.get(socket)?.dispose();
  decoders.delete(socket);
  socket.onopen = null;
  socket.onmessage = null;
  socket.onerror = null;
  socket.onclose = null;
  if (socket.readyState === WebSocket.CONNECTING || socket.readyState === WebSocket.OPEN) {
    socket.close();
  }
}

async function ensureConnected(): Promise<void> {
  if (browserBackgroundSuspended) {
    throw createAppServerControlWsError('AppServerControl WebSocket is suspended in background.');
  }
  if (ws?.readyState === WebSocket.OPEN) {
    return;
  }

  if (connectPromise) {
    return connectPromise;
  }

  reconnect.cancel();
  const generation = ++connectionGeneration;
  connectPromise = new Promise<void>((resolve, reject) => {
    connectReject = reject;
    const socket = new WebSocket(createWsUrl('/ws/app-server-control'), 'tlbx-history-ach1');
    ws = socket;
    connectTimeout = globalThis.setTimeout(
      () => {
        if (generation !== connectionGeneration || ws !== socket) {
          return;
        }

        ws = null;
        closeSupersededSocket(socket);
        rejectConnectAttempt(
          createAppServerControlWsError('AppServerControl WebSocket connection timed out.'),
        );
        if (subscriptions.size > 0) {
          reconnect.schedule(() => {
            void ensureConnected().catch(() => {});
          });
        }
      },
      Math.max(APP_SERVER_CONTROL_CONNECT_TIMEOUT_MS, socketProgressTimeoutMs()),
    );

    socket.onopen = () => {
      if (generation !== connectionGeneration || ws !== socket) {
        closeSupersededSocket(socket);
        return;
      }

      reconnect.reset();
      clearConnectTimeout();
      connectPromise = null;
      connectReject = null;
      dispatchSubscriptionOpen();
      resubscribeAll();
      resolve();
    };

    const decoder = new NativeHistoryDecoder();
    decoders.set(socket, decoder);
    let receiveChain = Promise.resolve();
    socket.binaryType = 'arraybuffer';
    socket.onmessage = (event) => {
      if (generation !== connectionGeneration || ws !== socket) {
        return;
      }
      receiveChain = receiveChain
        .then(async () => {
          const message =
            event.data instanceof ArrayBuffer
              ? await decoder.decode(event.data)
              : (JSON.parse(event.data as string) as unknown);
          if (generation === connectionGeneration && ws === socket)
            handleServerMessage(message as AppServerControlServerMessage);
        })
        .catch(() => {
          socket.close(1002, 'Invalid history packet');
        });
    };

    socket.onerror = (event) => {
      if (generation !== connectionGeneration || ws !== socket) {
        return;
      }
      dispatchSubscriptionError(event);
    };

    socket.onclose = (event) => {
      decoders.delete(socket);
      decoder.dispose();
      if (generation !== connectionGeneration || ws !== socket) {
        return;
      }

      const shouldReconnect = subscriptions.size > 0 && !browserBackgroundSuspended;
      ws = null;
      clearAllSubscribeRetries(true);
      const disconnectError = createAppServerControlWsError(
        'AppServerControl WebSocket disconnected.',
      );
      rejectConnectAttempt(disconnectError);
      rejectAllPending(disconnectError);
      if (handleAuthenticatedWebSocketClose(event)) {
        return;
      }
      if (shouldReconnect) {
        reconnect.schedule(() => {
          void ensureConnected().catch(() => {});
        });
      }
    };
  });

  return connectPromise;
}

async function requestAck(
  action: AppServerControlWsRequestAction,
  sessionId: string,
  extra: Record<string, unknown> = {},
): Promise<void> {
  await ensureConnected();
  const id = createRequestId();
  const request = new Promise<void>((resolve, reject) => {
    pending.set(id, { resolve, reject, kind: 'ack' });
  });
  armPendingTimeout(id, APP_SERVER_CONTROL_COMMAND_REQUEST_TIMEOUT_MS);
  sendRaw({ type: 'request', id, action, sessionId, ...extra });
  return request;
}

async function requestHistoryWindow(
  sessionId: string,
  startIndex?: number,
  count?: number,
  windowRevision?: string,
  viewportWidth?: number,
): Promise<AppServerControlHistorySnapshot> {
  await ensureConnected();
  const id = createRequestId();
  const request = new Promise<AppServerControlHistorySnapshot>((resolve, reject) => {
    pending.set(id, { resolve, reject, kind: 'historyWindow' });
  });
  armPendingTimeout(id, APP_SERVER_CONTROL_HISTORY_REQUEST_TIMEOUT_MS);
  sendRaw({
    type: 'request',
    id,
    action: 'history.window.get',
    sessionId,
    historyWindow:
      startIndex === undefined && count === undefined && viewportWidth === undefined
        ? undefined
        : {
            ...(startIndex === undefined ? {} : { startIndex }),
            ...(count === undefined ? {} : { count }),
            ...(viewportWidth === undefined ? {} : { viewportWidth }),
            ...(windowRevision ? { windowRevision } : {}),
          },
  });
  return request;
}

async function requestTurnStarted(
  action: 'turn.submit',
  sessionId: string,
  turn: AppServerControlTurnRequest,
): Promise<AppServerControlTurnStartResponse> {
  await ensureConnected();
  const id = createRequestId();
  const request = new Promise<AppServerControlTurnStartResponse>((resolve, reject) => {
    pending.set(id, { resolve, reject, kind: 'turnStarted' });
  });
  armPendingTimeout(id, APP_SERVER_CONTROL_COMMAND_REQUEST_TIMEOUT_MS);
  sendRaw({
    type: 'request',
    id,
    action,
    sessionId,
    turn,
  });
  return request;
}

async function requestCommandAccepted(
  action: Exclude<
    AppServerControlWsRequestAction,
    'attach' | 'detach' | 'history.window.get' | 'turn.submit'
  >,
  sessionId: string,
  extra: Record<string, unknown> = {},
): Promise<AppServerControlCommandAcceptedResponse> {
  await ensureConnected();
  const id = createRequestId();
  const request = new Promise<AppServerControlCommandAcceptedResponse>((resolve, reject) => {
    pending.set(id, { resolve, reject, kind: 'commandAccepted' });
  });
  armPendingTimeout(
    id,
    action === 'runtime.configure' || action === 'runtime.recover'
      ? 65000
      : APP_SERVER_CONTROL_COMMAND_REQUEST_TIMEOUT_MS,
  );
  sendRaw({
    type: 'request',
    id,
    action,
    sessionId,
    ...extra,
  });
  return request;
}

export async function attachAppServerControlSession(sessionId: string): Promise<void> {
  return requestAck('attach', sessionId);
}

export async function detachAppServerControlSession(sessionId: string): Promise<void> {
  return requestAck('detach', sessionId);
}

/**
 * Replace a browser-owned AppServerControl transport after a PWA resume.
 * Browsers may retain OPEN for a socket whose network path was discarded while
 * the page was frozen, so foreground recovery must not wait for TCP backoff.
 */
export async function recoverAppServerControlWebSocket(): Promise<void> {
  browserBackgroundSuspended = false;
  const shouldReconnect = subscriptions.size > 0;
  if (!shouldReconnect && pending.size === 0 && ws === null && connectPromise === null) {
    return;
  }

  reconnect.cancel();
  clearAllSubscribeRetries(true);
  connectionGeneration += 1;
  const supersededSocket = ws;
  ws = null;
  const recoveryError = createAppServerControlWsError(
    'AppServerControl WebSocket replaced after browser resume.',
  );
  rejectConnectAttempt(recoveryError);
  rejectAllPending(recoveryError);
  closeSupersededSocket(supersededSocket);
  if (shouldReconnect) {
    await ensureConnected();
  }
}

export function suspendAppServerControlWebSocketForBrowserBackground(): void {
  if (browserBackgroundSuspended) return;
  browserBackgroundSuspended = true;
  reconnect.cancel();
  clearAllSubscribeRetries(true);
  connectionGeneration += 1;
  const supersededSocket = ws;
  ws = null;
  const suspensionError = createAppServerControlWsError(
    'AppServerControl WebSocket suspended while browser is in background.',
  );
  rejectConnectAttempt(suspensionError);
  rejectAllPending(suspensionError);
  closeSupersededSocket(supersededSocket);
}

export async function getAppServerControlHistoryWindowWs(
  sessionId: string,
  startIndex?: number,
  count?: number,
  windowRevision?: string,
  viewportWidth?: number,
): Promise<AppServerControlHistorySnapshot> {
  return requestHistoryWindow(sessionId, startIndex, count, windowRevision, viewportWidth);
}

export async function submitAppServerControlTurnWs(
  sessionId: string,
  request: AppServerControlTurnRequest,
): Promise<AppServerControlTurnStartResponse> {
  await requireNativeAgentConsent(sessionId);
  return requestTurnStarted('turn.submit', sessionId, request);
}

export async function configureAppServerControlRuntimeWs(
  sessionId: string,
  request: AppServerControlConfigureRequest,
): Promise<AppServerControlConfigureResponse> {
  const response = await requestCommandAccepted('runtime.configure', sessionId, {
    configure: request,
  });
  const receipt = response.configuration;
  if (
    !receipt ||
    receipt.sessionId !== sessionId ||
    (receipt.status !== 'targetUnavailable' &&
      (receipt.threadId !== request.expectedThreadId || receipt.turnId !== request.expectedTurnId))
  ) {
    throw createAppServerControlWsError(
      'Runtime configuration acknowledgement did not match its target.',
    );
  }
  return receipt;
}

export async function setAppServerControlGoalWs(
  sessionId: string,
  request: AppServerControlGoalSetRequest,
): Promise<AppServerControlGoalResponse> {
  if (request.objective) await requireNativeAgentConsent(sessionId);
  const response = await requestCommandAccepted(
    request.operation === 'recover'
      ? 'runtime.recover'
      : `thread.goal.${request.operation ?? 'set'}`,
    sessionId,
    { goalSet: request },
  );
  const receipt = response.goal;
  if (
    !receipt ||
    receipt.sessionId !== sessionId ||
    (receipt.status !== 'targetUnavailable' &&
      (receipt.threadId !== request.expectedThreadId || receipt.turnId !== request.expectedTurnId))
  )
    throw createAppServerControlWsError('Native goal acknowledgement did not match its target.');
  return receipt;
}

export async function approveAppServerControlRequestWs(
  sessionId: string,
  requestId: string,
): Promise<AppServerControlCommandAcceptedResponse> {
  await requireNativeAgentConsent(sessionId);
  return requestCommandAccepted('request.approve', sessionId, { requestId });
}

export async function declineAppServerControlRequestWs(
  sessionId: string,
  requestId: string,
  request: AppServerControlRequestDecisionRequest,
): Promise<AppServerControlCommandAcceptedResponse> {
  return requestCommandAccepted('request.decline', sessionId, {
    requestId,
    requestDecision: request,
  });
}

export function selectAppServerControlPermissionOptionWs(
  sessionId: string,
  requestId: string,
  optionId: string,
): Promise<AppServerControlCommandAcceptedResponse> {
  return requestCommandAccepted('request.resolve', sessionId, {
    requestId,
    requestDecision: { decision: 'select_option', optionId },
  });
}

export async function resolveAppServerControlUserInputWs(
  sessionId: string,
  requestId: string,
  request: AppServerControlUserInputAnswerRequest,
): Promise<AppServerControlCommandAcceptedResponse> {
  await requireNativeAgentConsent(sessionId);
  return requestCommandAccepted('userInput.resolve', sessionId, {
    requestId,
    userInputAnswer: request,
  });
}

export function openAppServerControlHistorySocket(
  sessionId: string,
  afterSequence: number,
  startIndex: number | undefined,
  count: number | undefined,
  windowRevision: string | undefined,
  callbacks: AppServerControlSubscriptionCallbacks,
  viewportWidth?: number,
): () => void {
  let subscription = subscriptions.get(sessionId);
  if (!subscription) {
    subscription = {
      afterSequence,
      listeners: new Set<AppServerControlSubscriptionCallbacks>(),
    };
  }
  subscription.afterSequence = Math.max(subscription.afterSequence, afterSequence);
  const nextHistoryWindow = buildHistoryWindow(startIndex, count, viewportWidth, windowRevision);
  if (nextHistoryWindow) {
    subscription.historyWindow = nextHistoryWindow;
  }
  let openedSocket: WebSocket | null = null;
  const listener: AppServerControlSubscriptionCallbacks = {
    ...callbacks,
    onOpen: () => {
      openedSocket = ws;
      callbacks.onOpen?.();
    },
  };
  subscription.listeners.add(listener);
  subscriptions.set(sessionId, subscription);
  clearSubscribeRetry(sessionId, true);

  void ensureConnected()
    .then(() => {
      if (!ws || ws.readyState !== WebSocket.OPEN || openedSocket === ws) {
        return;
      }

      const current = subscriptions.get(sessionId);
      if (!current || !current.listeners.has(listener)) {
        return;
      }

      sendRaw({
        type: 'subscribe',
        sessionId,
        afterSequence: current.afterSequence,
        historyWindow: current.historyWindow,
      });
      listener.onOpen?.();
    })
    .catch(() => {
      if (subscriptions.get(sessionId)?.listeners.has(listener))
        callbacks.onError?.(new Event('error'));
    });

  return () => {
    const current = subscriptions.get(sessionId);
    if (!current) {
      return;
    }

    current.listeners.delete(listener);
    if (current.listeners.size > 0) {
      return;
    }

    subscriptions.delete(sessionId);
    clearSubscribeRetry(sessionId, true);
    sendRaw({
      type: 'unsubscribe',
      sessionId,
      afterSequence: current.afterSequence,
    });
  };
}

export function updateAppServerControlHistorySocketWindow(
  sessionId: string,
  startIndex: number | undefined,
  count: number | undefined,
  windowRevision: string | undefined,
  viewportWidth?: number,
): void {
  const subscription = subscriptions.get(sessionId);
  if (!subscription) {
    return;
  }

  const nextHistoryWindow = buildHistoryWindow(startIndex, count, viewportWidth, windowRevision);
  if (historyWindowsEqual(subscription.historyWindow, nextHistoryWindow)) {
    return;
  }

  if (nextHistoryWindow) {
    subscription.historyWindow = nextHistoryWindow;
  } else {
    delete subscription.historyWindow;
  }

  // Patches cover the canonical history independently of the retained window. Keep
  // reconnect metadata current without replacing the live subscription or fetching
  // an identical window again after every scroll/revision update.
}
