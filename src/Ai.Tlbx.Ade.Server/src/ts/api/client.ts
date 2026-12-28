/**
 * API Client
 *
 * Type-safe API client generated from OpenAPI spec.
 * C# DTOs -> OpenAPI -> TypeScript types -> openapi-fetch client
 *
 * Types are exported from api/types.ts - import types from there.
 * This module provides the client functions only.
 */

import {
  requireNativeAgentConsent,
  requireNativeProviderConsent,
} from '../modules/appServerControl/nativeAiConsent';
import createClient from 'openapi-fetch';
import type { FetchResponse, MaybeOptionalInit } from 'openapi-fetch';
import type { MediaType, PathsWithMethod } from 'openapi-typescript-helpers';
import type { paths } from '../api.generated';
import { AppServerControlHttpError } from './errors';
import type {
  MidTermSettingsPublic,
  MidTermSettingsUpdate,
  CreateSessionRequest,
  SessionInfoDto,
  SessionAutomationConfig,
  SessionAutomationView,
  WorkerBootstrapRequest,
  WorkerBootstrapResponse,
  ProviderResumeCatalogEntryDto,
  AgentHarnessCatalogResponseDto,
  AgentHarnessHandoffRequest,
  AgentHarnessHandoffResponse,
  AgentForkNewSessionResponse,
  AgentSideQuestionResponse,
  UsageHistoryResponse,
  GlobalHistoryResponseDto,
  ResumeGlobalConversationRequest,
  ResumeGlobalConversationResponse,
  SessionPromptRequest,
  SessionBufferTextResponse,
  SessionStateResponse,
  AppServerControlTurnRequest,
  AppServerControlTurnStartResponse,
  AppServerControlInterruptRequest,
  AppServerControlGoalSetRequest,
  AppServerControlGoalResponse,
  AppServerControlCommandAcceptedResponse,
  AppServerControlConfigureRequest,
  AppServerControlConfigureResponse,
  AppServerControlUsageSummary,
  AppServerControlSessionListResponse,
  AppServerControlHistoryDelta,
  AppServerControlRequestDecisionRequest,
  AppServerControlUserInputAnswerRequest,
  AppServerControlHistorySnapshot,
  CreateHistoryRequest,
  HistoryPatchRequest,
  CreateShareLinkRequest,
  CreateShareLinkResponse,
  ActiveShareGrantListResponse,
  ClaimShareRequest,
  ClaimShareResponse,
  ShareBootstrapResponse,
  AgentSessionFeedResponse,
  AgentSessionVibeResponse,
} from './types';
import {
  approveAppServerControlRequestWs,
  configureAppServerControlRuntimeWs,
  attachAppServerControlSession,
  declineAppServerControlRequestWs,
  selectAppServerControlPermissionOptionWs,
  detachAppServerControlSession,
  getAppServerControlHistoryWindowWs,
  openAppServerControlHistorySocket,
  recoverAppServerControlWebSocket,
  suspendAppServerControlWebSocketForBrowserBackground,
  setAppServerControlGoalWs,
  updateAppServerControlHistorySocketWindow,
  resolveAppServerControlUserInputWs,
  submitAppServerControlTurnWs,
} from './appServerControlWebSocket';
import {
  getBrowserDeviceHeaderValue,
  getOrCreateClientId,
  getOrCreateTabId,
} from '../utils/cookies';

const client = createClient<paths>({ baseUrl: '' });
const API_RECONNECT_DELAYS_MS = [0, 150, 400, 900];
const API_REACHABILITY_TIMEOUT_MS = 1000;
const SESSION_LAUNCH_RETRY_DELAYS_MS = [0, 250, 750];
const SESSION_LAUNCH_ATTEMPT_TIMEOUTS_MS = [9000, 1500, 1500];

type ClientGetPath = PathsWithMethod<paths, 'get'>;
type ClientPostPath = PathsWithMethod<paths, 'post'>;
type ClientPutPath = PathsWithMethod<paths, 'put'>;
type ClientDeletePath = PathsWithMethod<paths, 'delete'>;
type ClientPatchPath = PathsWithMethod<paths, 'patch'>;

type ClientGetResult<
  Path extends ClientGetPath,
  Init extends MaybeOptionalInit<paths[Path], 'get'> = MaybeOptionalInit<paths[Path], 'get'>,
> = Promise<FetchResponse<paths[Path]['get'], Init, MediaType>>;

type ClientPostResult<
  Path extends ClientPostPath,
  Init extends MaybeOptionalInit<paths[Path], 'post'> = MaybeOptionalInit<paths[Path], 'post'>,
> = Promise<FetchResponse<paths[Path]['post'], Init, MediaType>>;

type ClientPutResult<
  Path extends ClientPutPath,
  Init extends MaybeOptionalInit<paths[Path], 'put'> = MaybeOptionalInit<paths[Path], 'put'>,
> = Promise<FetchResponse<paths[Path]['put'], Init, MediaType>>;

type ClientDeleteResult<
  Path extends ClientDeletePath,
  Init extends MaybeOptionalInit<paths[Path], 'delete'> = MaybeOptionalInit<paths[Path], 'delete'>,
> = Promise<FetchResponse<paths[Path]['delete'], Init, MediaType>>;

type ClientPatchResult<
  Path extends ClientPatchPath,
  Init extends MaybeOptionalInit<paths[Path], 'patch'> = MaybeOptionalInit<paths[Path], 'patch'>,
> = Promise<FetchResponse<paths[Path]['patch'], Init, MediaType>>;

// Re-export all types from api/types.ts for backward compatibility
export * from './types';
export { AppServerControlHttpError } from './errors';

export class ApiProblemError extends Error {
  readonly status: number;
  readonly title: string;
  readonly detail: string;
  readonly errorDetails: string;
  readonly errorStage: string;
  readonly exceptionType: string;
  readonly nativeErrorCode: number | null;

  constructor(options: {
    status: number;
    title?: string;
    detail?: string;
    errorDetails?: string;
    errorStage?: string;
    exceptionType?: string;
    nativeErrorCode?: number | null;
  }) {
    const title = options.title?.trim() || `HTTP ${options.status}`;
    const detail = options.detail?.trim() || '';
    super(detail || title);
    this.name = 'ApiProblemError';
    this.status = options.status;
    this.title = title;
    this.detail = detail;
    this.errorDetails = options.errorDetails?.trim() || '';
    this.errorStage = options.errorStage?.trim() || '';
    this.exceptionType = options.exceptionType?.trim() || '';
    this.nativeErrorCode =
      typeof options.nativeErrorCode === 'number' ? options.nativeErrorCode : null;
  }
}

async function throwHttpError(response: Response, fallback: string): Promise<never> {
  const detail = await response
    .text()
    .then((text) => text.trim())
    .catch(() => '');

  if (detail) {
    throw new AppServerControlHttpError(response.status, detail);
  }

  throw new AppServerControlHttpError(response.status, response.statusText || fallback);
}

async function readResponseBody(response: Response): Promise<string> {
  return response
    .text()
    .then((text) => text.trim())
    .catch(() => '');
}

function resolveApiProblemText(value: unknown, fallback: string, response: Response): string {
  return typeof value === 'string' && value.trim() ? value : response.statusText || fallback;
}

function buildParsedApiProblem(
  response: Response,
  parsed: Record<string, unknown>,
  fallback: string,
): ConstructorParameters<typeof ApiProblemError>[0] {
  const problem: ConstructorParameters<typeof ApiProblemError>[0] = {
    status: response.status,
    title: resolveApiProblemText(parsed.title, fallback, response),
    detail: resolveApiProblemText(parsed.detail, fallback, response),
  };

  if (typeof parsed.errorDetails === 'string') {
    problem.errorDetails = parsed.errorDetails;
  }
  if (typeof parsed.errorStage === 'string') {
    problem.errorStage = parsed.errorStage;
  }
  if (typeof parsed.exceptionType === 'string') {
    problem.exceptionType = parsed.exceptionType;
  }
  if (typeof parsed.nativeErrorCode === 'number') {
    problem.nativeErrorCode = parsed.nativeErrorCode;
  }

  return problem;
}

function tryParseApiProblemBody(
  response: Response,
  body: string,
  fallback: string,
): ConstructorParameters<typeof ApiProblemError>[0] | null {
  if (!body.startsWith('{')) {
    return null;
  }

  try {
    const parsed = JSON.parse(body) as Record<string, unknown>;
    return buildParsedApiProblem(response, parsed, fallback);
  } catch {
    return null;
  }
}

async function throwApiProblem(response: Response, fallback: string): Promise<never> {
  const body = await readResponseBody(response);
  const parsedProblem = tryParseApiProblemBody(response, body, fallback);
  if (parsedProblem) {
    throw new ApiProblemError(parsedProblem);
  }

  throw new ApiProblemError({
    status: response.status,
    title: response.statusText || fallback,
    detail: body || response.statusText || fallback,
  });
}

async function postJsonAttempt(path: string, body: unknown, timeoutMs?: number): Promise<Response> {
  const timeoutController = timeoutMs === undefined ? null : new AbortController();
  const timeout =
    timeoutController === null
      ? null
      : globalThis.setTimeout(() => {
          timeoutController.abort('request-timeout');
        }, timeoutMs);
  try {
    return await fetch(path, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-MidTerm-Tab-Id': getOrCreateTabId(),
        'X-MidTerm-Client-Id': getOrCreateClientId(),
        'X-MidTerm-Device-Label': getBrowserDeviceHeaderValue(),
      },
      body: JSON.stringify(body ?? {}),
      ...(timeoutController ? { signal: timeoutController.signal } : {}),
    });
  } finally {
    if (timeout !== null) {
      globalThis.clearTimeout(timeout);
    }
  }
}

async function postJsonWithProblem<TResponse>(
  path: string,
  body?: unknown,
  parse?: (text: string) => TResponse,
  retryDelaysMs: readonly number[] = [0],
  attemptTimeoutsMs?: readonly number[],
): Promise<{ data: TResponse | undefined; response: Response }> {
  let response: Response | null = null;
  let lastError: unknown;
  for (const [attemptIndex, delayMs] of retryDelaysMs.entries()) {
    if (delayMs > 0) {
      await new Promise((resolve) => globalThis.setTimeout(resolve, delayMs));
    }

    try {
      response = await postJsonAttempt(path, body, attemptTimeoutsMs?.[attemptIndex]);
      break;
    } catch (error) {
      lastError = error;
    }
  }

  if (response === null) {
    throw lastError instanceof Error
      ? lastError
      : new Error('The tlbx session launch request did not receive a response.');
  }

  if (!response.ok) {
    await throwApiProblem(response, 'Request failed.');
  }

  const text = await readResponseBody(response);
  return {
    data: text ? (parse ? parse(text) : (JSON.parse(text) as TResponse)) : undefined,
    response,
  };
}

/**
 * Wait for the same-origin API before issuing an idempotent launch request.
 * Health probes are safe to retry, and every POST retry carries the same launch ID.
 */
export async function waitForApiReachability(): Promise<void> {
  for (const delayMs of API_RECONNECT_DELAYS_MS) {
    if (delayMs > 0) {
      await new Promise((resolve) => globalThis.setTimeout(resolve, delayMs));
    }

    const timeoutController = new AbortController();
    const timeout = globalThis.setTimeout(() => {
      timeoutController.abort('api-reachability-timeout');
    }, API_REACHABILITY_TIMEOUT_MS);
    try {
      await fetch('/api/version', {
        cache: 'no-store',
        signal: timeoutController.signal,
      });
      return;
    } catch {
      // A later health probe may succeed after a brief service or network interruption.
    } finally {
      globalThis.clearTimeout(timeout);
    }
  }

  throw new Error('tlbx is still reconnecting. Try again or reload this page.');
}

async function fetchAppServerControlJson<T>(
  path: string,
  fallback: string,
  init?: RequestInit,
): Promise<T> {
  const response = await fetch(path, init);
  if (!response.ok) {
    await throwHttpError(response, fallback);
  }

  const text = await response.text();
  if (!text.trim()) {
    throw new Error(`${fallback} Response body was empty.`);
  }

  return JSON.parse(text) as T;
}

// =============================================================================
// API Functions
// =============================================================================

// --- Auth ---

export async function login(password: string): ClientPostResult<'/api/auth/login'> {
  return client.POST('/api/auth/login', {
    body: { password },
  });
}

export async function logout(): ClientPostResult<'/api/auth/logout'> {
  return client.POST('/api/auth/logout');
}

export async function changePassword(
  currentPassword: string | null,
  newPassword: string,
): ClientPostResult<'/api/auth/change-password'> {
  return client.POST('/api/auth/change-password', {
    body: { currentPassword, newPassword },
  });
}

export async function getAuthStatus(): ClientGetResult<'/api/auth/status'> {
  return client.GET('/api/auth/status');
}

export async function getSecurityStatus(): ClientGetResult<'/api/security/status'> {
  return client.GET('/api/security/status');
}

export async function getApiKeys(): ClientGetResult<'/api/security/api-keys'> {
  return client.GET('/api/security/api-keys');
}

export async function createApiKey(name: string): ClientPostResult<'/api/security/api-keys'> {
  return client.POST('/api/security/api-keys', {
    body: { name },
  });
}

export async function deleteApiKey(id: string): ClientDeleteResult<'/api/security/api-keys/{id}'> {
  return client.DELETE('/api/security/api-keys/{id}', {
    params: { path: { id } },
  });
}

export async function getFirewallRuleStatus(): ClientGetResult<'/api/security/firewall'> {
  return client.GET('/api/security/firewall');
}

export async function addFirewallRule(): ClientPostResult<'/api/security/firewall'> {
  return client.POST('/api/security/firewall');
}

export async function removeFirewallRule(): ClientDeleteResult<'/api/security/firewall'> {
  return client.DELETE('/api/security/firewall');
}

// --- Bootstrap ---

export async function getBootstrap(): ClientGetResult<'/api/bootstrap'> {
  return client.GET('/api/bootstrap');
}

export async function getBootstrapLogin(): ClientGetResult<'/api/bootstrap/login'> {
  return client.GET('/api/bootstrap/login');
}

// --- Sessions ---

export async function getSessions(signal?: AbortSignal): ClientGetResult<'/api/sessions'> {
  return client.GET('/api/sessions', { cache: 'no-store', signal: signal ?? null });
}

export async function createSession(
  request?: CreateSessionRequest,
): Promise<{ data: SessionInfoDto | undefined; response: Response }> {
  const launchRequest = {
    ...(request ?? { cols: 120, rows: 30 }),
    launchRequestId: request?.launchRequestId?.trim() || crypto.randomUUID(),
  } satisfies CreateSessionRequest;
  return postJsonWithProblem(
    '/api/sessions',
    launchRequest,
    (text) => JSON.parse(text) as SessionInfoDto,
    SESSION_LAUNCH_RETRY_DELAYS_MS,
    SESSION_LAUNCH_ATTEMPT_TIMEOUTS_MS,
  );
}

export async function bootstrapWorker(
  request: WorkerBootstrapRequest,
): Promise<{ data: WorkerBootstrapResponse | undefined; response: Response }> {
  if (request.appServerControlOnly || request.handoffSourceSessionId) {
    await requireNativeProviderConsent(request.profile);
  }
  return postJsonWithProblem(
    '/api/workers/bootstrap',
    request,
    (text) => JSON.parse(text) as WorkerBootstrapResponse,
  );
}

export async function getProviderResumeCandidates(
  provider: string,
  options?: {
    workingDirectory?: string | null;
    scope?: 'current' | 'all';
  },
): Promise<ProviderResumeCatalogEntryDto[]> {
  const params = new URLSearchParams();
  const workingDirectory = options?.workingDirectory?.trim();
  if (workingDirectory) {
    params.set('workingDirectory', workingDirectory);
  }
  if (options?.scope) {
    params.set('scope', options.scope);
  }

  const suffix = params.size > 0 ? `?${params.toString()}` : '';
  const response = await fetch(
    `/api/providers/${encodeURIComponent(provider)}/resume-candidates${suffix}`,
  );
  if (!response.ok) {
    await throwApiProblem(response, 'Failed to load provider resume candidates.');
  }

  return (await response.json()) as ProviderResumeCatalogEntryDto[];
}

export async function listAppServerControlSessions(
  sessionId: string,
  options?: {
    cwd?: string | null;
    cursor?: string | null;
    archived?: string | null;
  },
): Promise<AppServerControlSessionListResponse> {
  const params = new URLSearchParams();
  const cwd = options?.cwd?.trim();
  if (cwd) {
    params.set('cwd', cwd);
  }
  if (options?.cursor) {
    params.set('cursor', options.cursor);
  }
  if (options?.archived) {
    params.set('archived', options.archived);
  }

  const suffix = params.size > 0 ? `?${params.toString()}` : '';
  const response = await fetch(
    `/api/sessions/${encodeURIComponent(sessionId)}/agent-control/sessions${suffix}`,
  );
  if (!response.ok) {
    await throwApiProblem(response, 'Failed to list agent sessions.');
  }

  return (await response.json()) as AppServerControlSessionListResponse;
}

export async function getAgentHarnessCatalog(): Promise<AgentHarnessCatalogResponseDto> {
  const response = await fetch('/api/agent-controller/harnesses');
  if (!response.ok) {
    await throwApiProblem(response, 'Failed to load installed agent harnesses.');
  }
  return (await response.json()) as AgentHarnessCatalogResponseDto;
}

export async function getGlobalConversations(options?: {
  q?: string | null;
  provider?: string | null;
  includeExternal?: boolean;
  limit?: number;
}): Promise<GlobalHistoryResponseDto> {
  const params = new URLSearchParams();
  const q = options?.q?.trim();
  if (q) params.set('q', q);
  const provider = options?.provider?.trim();
  if (provider) params.set('provider', provider);
  if (options?.includeExternal === false) params.set('includeExternal', 'false');
  if (options?.limit && options.limit > 0) params.set('limit', String(options.limit));
  const suffix = params.size > 0 ? `?${params.toString()}` : '';
  const response = await fetch(`/api/conversations${suffix}`);
  if (!response.ok) {
    await throwApiProblem(response, 'Failed to load conversation history.');
  }
  return (await response.json()) as GlobalHistoryResponseDto;
}

export async function resumeGlobalConversation(
  request: ResumeGlobalConversationRequest,
): Promise<ResumeGlobalConversationResponse> {
  await requireNativeProviderConsent(request.provider, request.model);
  const response = await fetch('/api/conversations/resume', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
  if (!response.ok) {
    await throwApiProblem(response, 'Failed to resume conversation.');
  }
  return (await response.json()) as ResumeGlobalConversationResponse;
}

export async function switchAgentSessionHarness(
  sessionId: string,
  request: AgentHarnessHandoffRequest,
): Promise<AgentHarnessHandoffResponse> {
  await requireNativeProviderConsent(request.targetProvider, request.targetModel);
  const response = await fetch(
    `/api/sessions/${encodeURIComponent(sessionId)}/agent-control/handoff`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    },
  );
  if (!response.ok) {
    await throwApiProblem(response, 'Failed to switch agent harness.');
  }
  return (await response.json()) as AgentHarnessHandoffResponse;
}

export async function deleteSession(id: string): ClientDeleteResult<'/api/sessions/{id}'> {
  const result = await client.DELETE('/api/sessions/{id}', {
    params: { path: { id } },
  });
  if (!result.response.ok) {
    const problem = result.error as { title?: string; detail?: string } | undefined;
    throw new ApiProblemError({
      status: result.response.status,
      title: problem?.title ?? 'Failed to close session',
      detail: problem?.detail ?? 'The session could not be closed. Please retry.',
    });
  }
  return result;
}

export async function redrawSession(id: string): Promise<void> {
  const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/redraw`, {
    method: 'POST',
  });

  if (!response.ok) {
    await throwApiProblem(response, 'Failed to redraw terminal.');
  }
}

export async function renameSession(
  id: string,
  name: string,
  auto = false,
): ClientPutResult<'/api/sessions/{id}/name'> {
  return client.PUT('/api/sessions/{id}/name', {
    params: { path: { id }, query: { auto } },
    body: { name },
  });
}

export async function setSessionBookmark(
  id: string,
  bookmarkId: string,
): ClientPutResult<'/api/sessions/{id}/bookmark'> {
  return client.PUT('/api/sessions/{id}/bookmark', {
    params: { path: { id } },
    body: { bookmarkId },
  });
}

export async function sessionAutomation(
  id: string,
  action:
    | { type: 'get' | 'remove' }
    | { type: 'save' | 'preview'; config: SessionAutomationConfig }
    | { type: 'pause'; paused: boolean },
  signal?: AbortSignal,
): Promise<SessionAutomationView> {
  const suffix =
    action.type === 'pause'
      ? `/pause?paused=${String(action.paused)}`
      : action.type === 'preview'
        ? '/preview'
        : '';
  const methods = { get: 'GET', remove: 'DELETE', save: 'PUT', preview: 'POST', pause: 'POST' };
  const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/automation${suffix}`, {
    method: methods[action.type],
    ...(signal ? { signal } : {}),
    ...('config' in action
      ? {
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(action.config),
        }
      : {}),
  });
  if (!response.ok) await throwApiProblem(response, 'Could not update session automation.');
  return (await response.json()) as SessionAutomationView;
}

export async function setSessionNotes(id: string, notes: string | null): Promise<SessionInfoDto> {
  const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/notes`, {
    method: 'PUT',
    headers: {
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ notes }),
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }

  return (await response.json()) as SessionInfoDto;
}

export async function setSessionTopic(id: string, topic: string | null): Promise<SessionInfoDto> {
  const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/topic`, {
    method: 'PUT',
    headers: {
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ topic }),
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }

  return (await response.json()) as SessionInfoDto;
}

export async function setSessionControl(id: string, agentControlled: boolean): Promise<void> {
  const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/control`, {
    method: 'PUT',
    headers: {
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ agentControlled }),
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }
}

export async function getSessionAgentVibe(
  id: string,
  tailLines: number,
  activitySeconds: number,
  bellLimit: number,
): Promise<AgentSessionVibeResponse> {
  const { data } = await client.GET('/api/sessions/{id}/agent', {
    params: {
      path: { id },
      query: { tailLines, activitySeconds, bellLimit },
    },
  });

  return data as AgentSessionVibeResponse;
}

export async function getSessionAgentFeed(
  id: string,
  tailLines: number,
  activitySeconds: number,
  bellLimit: number,
): Promise<AgentSessionFeedResponse> {
  const { data } = await client.GET('/api/sessions/{id}/agent/feed', {
    params: {
      path: { id },
      query: { tailLines, activitySeconds, bellLimit },
    },
  });

  return data as AgentSessionFeedResponse;
}

export async function sendSessionPrompt(id: string, request: SessionPromptRequest): Promise<void> {
  await requireNativeAgentConsent(id);
  const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/input/prompt`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
    },
    body: JSON.stringify(request),
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }
}

export async function sendSessionPasteInput(
  id: string,
  request: {
    text: string;
    bracketedPaste: boolean;
    isFilePath?: boolean;
    historySource?: string;
  },
): Promise<void> {
  const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/input/paste`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({
      text: request.text,
      bracketedPaste: request.bracketedPaste,
      isFilePath: request.isFilePath ?? false,
      historySource: request.historySource ?? null,
    }),
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }
}

export async function getSessionState(
  id: string,
  includeBuffer = true,
): Promise<SessionStateResponse> {
  const url = new URL(`/api/sessions/${encodeURIComponent(id)}/state`, window.location.origin);
  url.searchParams.set('includeBuffer', includeBuffer ? 'true' : 'false');

  return fetchAppServerControlJson<SessionStateResponse>(
    url.toString(),
    'Session state fetch failed.',
  );
}

export async function getSessionBufferText(
  id: string,
  includeBase64 = false,
): Promise<SessionBufferTextResponse> {
  const url = new URL(
    `/api/sessions/${encodeURIComponent(id)}/buffer/text`,
    window.location.origin,
  );
  url.searchParams.set('includeBase64', includeBase64 ? 'true' : 'false');

  const response = await fetch(url.toString());
  if (!response.ok) {
    await throwHttpError(response, 'Session buffer text fetch failed.');
  }

  return response.json() as Promise<SessionBufferTextResponse>;
}

export async function getSessionBufferTail(
  id: string,
  lines = 120,
  stripAnsi = true,
): Promise<string> {
  const url = new URL(
    `/api/sessions/${encodeURIComponent(id)}/buffer/tail`,
    window.location.origin,
  );
  url.searchParams.set('lines', String(lines));
  url.searchParams.set('stripAnsi', stripAnsi ? 'true' : 'false');

  const response = await fetch(url.toString());
  if (!response.ok) {
    await throwHttpError(response, 'Session buffer tail fetch failed.');
  }

  return response.text();
}

export async function attachSessionAppServerControl(id: string): Promise<void> {
  await attachAppServerControlSession(id);
}

export async function detachSessionAppServerControl(id: string): Promise<void> {
  await detachAppServerControlSession(id);
}

export async function sendAppServerControlTurn(
  id: string,
  request: AppServerControlTurnRequest,
): Promise<AppServerControlTurnStartResponse> {
  return submitAppServerControlTurnWs(id, request);
}

export async function getAppServerControlHistoryWindow(
  id: string,
  startIndex?: number,
  count?: number,
  windowRevision?: string,
  viewportWidth?: number,
): Promise<AppServerControlHistorySnapshot> {
  return getAppServerControlHistoryWindowWs(id, startIndex, count, windowRevision, viewportWidth);
}

export async function recoverAppServerControlConnection(): Promise<void> {
  await recoverAppServerControlWebSocket();
}

export function suspendAppServerControlConnectionForBrowserBackground(): void {
  suspendAppServerControlWebSocketForBrowserBackground();
}

export async function interruptAppServerControlTurn(
  id: string,
  request: AppServerControlInterruptRequest,
): Promise<AppServerControlCommandAcceptedResponse> {
  // Stop must still work when the history WebSocket is reconnecting or suspended.
  return fetchAppServerControlJson(
    `/api/sessions/${encodeURIComponent(id)}/agent-control/interrupt`,
    'Could not stop the turn.',
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
      signal: AbortSignal.timeout(30000),
    },
  );
}

export async function getAppServerControlUsage(id: string): Promise<AppServerControlUsageSummary> {
  return fetchAppServerControlJson(
    `/api/sessions/${encodeURIComponent(id)}/agent-control/usage`,
    'Usage read failed.',
    { signal: AbortSignal.timeout(15000) },
  );
}

export async function compactAppServerControlSession(
  id: string,
  instructions?: string | null,
): Promise<AppServerControlCommandAcceptedResponse> {
  await requireNativeAgentConsent(id);
  const trimmed = instructions?.trim();
  const init: RequestInit = {
    method: 'POST',
    signal: AbortSignal.timeout(30000),
  };
  if (trimmed) {
    init.headers = { 'Content-Type': 'application/json' };
    init.body = JSON.stringify({ instructions: trimmed });
  }
  return fetchAppServerControlJson(
    `/api/sessions/${encodeURIComponent(id)}/agent-control/compact`,
    'Compaction failed.',
    init,
  );
}

export async function rewindAppServerControlSession(
  id: string,
  options?: { turnId?: string | null; messageId?: string | null; unrevert?: boolean },
): Promise<AppServerControlCommandAcceptedResponse> {
  return fetchAppServerControlJson(
    `/api/sessions/${encodeURIComponent(id)}/agent-control/rewind`,
    'Rewind failed.',
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(options ?? {}),
      signal: AbortSignal.timeout(30000),
    },
  );
}

export async function forkAppServerControlSession(
  id: string,
  options?: { title?: string | null; turnId?: string | null; cursorId?: string | null },
): Promise<AgentForkNewSessionResponse> {
  return fetchAppServerControlJson(
    `/api/sessions/${encodeURIComponent(id)}/agent-control/fork`,
    'Session fork failed.',
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(options ?? {}),
      signal: AbortSignal.timeout(30000),
    },
  );
}

export async function askAgentSideQuestion(
  id: string,
  question: string,
): Promise<AgentSideQuestionResponse> {
  await requireNativeAgentConsent(id);
  return fetchAppServerControlJson(
    `/api/sessions/${encodeURIComponent(id)}/agent-control/btw`,
    'Side question failed.',
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ question }),
      signal: AbortSignal.timeout(65000),
    },
  );
}

export async function getUsageHistory(days = 30): Promise<UsageHistoryResponse> {
  return fetchAppServerControlJson(
    `/api/usage/history?days=${encodeURIComponent(String(days))}`,
    'Usage history read failed.',
    { signal: AbortSignal.timeout(15000) },
  );
}

export async function clearUsageHistory(): Promise<void> {
  const response = await fetch('/api/usage/history', {
    method: 'DELETE',
    credentials: 'same-origin',
    signal: AbortSignal.timeout(15000),
  });
  if (!response.ok) {
    throw new Error(`Failed to clear usage history (${response.status})`);
  }
}

export async function configureAppServerControlRuntime(
  id: string,
  request: AppServerControlConfigureRequest,
): Promise<AppServerControlConfigureResponse> {
  return configureAppServerControlRuntimeWs(id, request);
}

export async function setAppServerControlGoal(
  id: string,
  request: AppServerControlGoalSetRequest,
): Promise<AppServerControlGoalResponse> {
  return setAppServerControlGoalWs(id, request);
}

export async function approveAppServerControlRequest(
  id: string,
  requestId: string,
): Promise<AppServerControlCommandAcceptedResponse> {
  return approveAppServerControlRequestWs(id, requestId);
}

export async function declineAppServerControlRequest(
  id: string,
  requestId: string,
  request: AppServerControlRequestDecisionRequest = { decision: 'decline' },
): Promise<AppServerControlCommandAcceptedResponse> {
  return declineAppServerControlRequestWs(id, requestId, request);
}

export const selectAppServerControlPermissionOption = selectAppServerControlPermissionOptionWs;

export async function resolveAppServerControlUserInput(
  id: string,
  requestId: string,
  request: AppServerControlUserInputAnswerRequest,
): Promise<AppServerControlCommandAcceptedResponse> {
  return resolveAppServerControlUserInputWs(id, requestId, request);
}

export interface AppServerControlHistoryStreamCallbacks {
  onPatch(patch: AppServerControlHistoryDelta): void;
  onHistoryWindow?(historyWindow: AppServerControlHistorySnapshot): void;
  onResubscribe?(): void;
  onOpen?(): void;
  onError?(error: Event): void;
}

export function openAppServerControlHistoryStream(
  id: string,
  afterSequence: number,
  startIndex: number | undefined,
  count: number | undefined,
  windowRevision: string | undefined,
  callbacks: AppServerControlHistoryStreamCallbacks,
  viewportWidth?: number,
): () => void {
  return openAppServerControlHistorySocket(
    id,
    afterSequence,
    startIndex,
    count,
    windowRevision,
    callbacks,
    viewportWidth,
  );
}

export function updateAppServerControlHistoryStreamWindow(
  id: string,
  startIndex: number | undefined,
  count: number | undefined,
  windowRevision: string | undefined,
  viewportWidth?: number,
): void {
  updateAppServerControlHistorySocketWindow(id, startIndex, count, windowRevision, viewportWidth);
}

// --- Settings ---

export async function getSettings(): ClientGetResult<'/api/settings'> {
  return client.GET('/api/settings');
}

export async function updateSettings(
  settings: Partial<MidTermSettingsUpdate>,
): ClientPatchResult<'/api/settings'> {
  return client.PATCH('/api/settings', {
    body: settings as unknown as MidTermSettingsPublic,
  });
}

export interface BackgroundImageInfo {
  hasImage: boolean;
  fileName: string | null;
  revision: number;
}

export async function uploadBackgroundImage(file: File): Promise<BackgroundImageInfo> {
  const formData = new FormData();
  formData.append('file', file);

  const response = await fetch('/api/settings/background-image', {
    method: 'POST',
    body: formData,
  });

  if (!response.ok) {
    await throwApiProblem(response, 'Background image upload failed.');
  }

  return (await response.json()) as BackgroundImageInfo;
}

export async function deleteBackgroundImage(): Promise<BackgroundImageInfo> {
  const response = await fetch('/api/settings/background-image', {
    method: 'DELETE',
  });

  if (!response.ok) {
    await throwApiProblem(response, 'Background image delete failed.');
  }

  return (await response.json()) as BackgroundImageInfo;
}

export async function reloadSettings(): ClientPostResult<'/api/settings/reload'> {
  return client.POST('/api/settings/reload');
}

export async function restartServer(): Promise<Response> {
  return fetch('/api/restart', { method: 'POST' });
}

// --- System ---

export async function getVersion(): ClientGetResult<'/api/version', { parseAs: 'text' }> {
  return client.GET('/api/version', { parseAs: 'text' });
}

export async function getVersionDetails(): ClientGetResult<'/api/version/details'> {
  return client.GET('/api/version/details');
}

export async function getHealth(): ClientGetResult<'/api/health'> {
  return client.GET('/api/health');
}

export async function getSystem(): ClientGetResult<'/api/system'> {
  return client.GET('/api/system');
}

export async function getPaths(): ClientGetResult<'/api/paths'> {
  return client.GET('/api/paths');
}

export async function getShells(): ClientGetResult<'/api/shells'> {
  return client.GET('/api/shells');
}

export async function getUsers(): ClientGetResult<'/api/users'> {
  return client.GET('/api/users');
}

export async function getNetworks(): ClientGetResult<'/api/networks'> {
  return client.GET('/api/networks');
}

// --- Certificates ---

export async function getCertificateInfo(): ClientGetResult<'/api/certificate/info'> {
  return client.GET('/api/certificate/info');
}

export async function getSharePacket(): ClientGetResult<'/api/certificate/share-packet'> {
  return client.GET('/api/certificate/share-packet');
}

export async function createShareLink(
  request: CreateShareLinkRequest,
): Promise<CreateShareLinkResponse> {
  const response = await fetch('/api/share/create', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }

  return (await response.json()) as CreateShareLinkResponse;
}

export async function getActiveShares(limit = 6): Promise<ActiveShareGrantListResponse> {
  const url = new URL('/api/share/active', window.location.origin);
  url.searchParams.set('limit', String(limit));

  const response = await fetch(url.toString());
  if (!response.ok) {
    throw new Error(await response.text());
  }

  return (await response.json()) as ActiveShareGrantListResponse;
}

export async function revokeShare(grantId: string): Promise<void> {
  const response = await fetch(`/api/share/${encodeURIComponent(grantId)}`, {
    method: 'DELETE',
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }
}

export async function claimShareLink(request: ClaimShareRequest): Promise<ClaimShareResponse> {
  const response = await fetch('/api/share/claim', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });

  if (!response.ok) {
    throw new Error(await response.text());
  }

  return (await response.json()) as ClaimShareResponse;
}

export async function getShareBootstrap(): Promise<ShareBootstrapResponse> {
  const response = await fetch('/api/share/bootstrap');
  if (!response.ok) {
    throw new Error(await response.text());
  }

  return (await response.json()) as ShareBootstrapResponse;
}

export async function regenerateCertificate(): Promise<Response> {
  return fetch('/api/certificate/regenerate', { method: 'POST' });
}

// --- Updates ---

export async function checkUpdate(): ClientGetResult<'/api/update/check'> {
  return client.GET('/api/update/check');
}

export async function applyUpdate(
  source?: string,
  forceFull = false,
): ClientPostResult<'/api/update/apply'> {
  return client.POST('/api/update/apply', {
    signal: AbortSignal.timeout(300_000),
    params: { query: { ...(source ? { source } : {}), ...(forceFull ? { forceFull } : {}) } },
  });
}

export async function getUpdateResult(clear = false): ClientGetResult<'/api/update/result'> {
  return client.GET('/api/update/result', {
    params: { query: { clear } },
  });
}

export async function deleteUpdateResult(): ClientDeleteResult<'/api/update/result'> {
  return client.DELETE('/api/update/result');
}

export async function getUpdateLog(): ClientGetResult<'/api/update/log', { parseAs: 'text' }> {
  return client.GET('/api/update/log', { parseAs: 'text' });
}

// --- History ---

export async function getHistory(): ClientGetResult<'/api/history'> {
  return client.GET('/api/history');
}

export async function createHistoryEntry(
  entry: CreateHistoryRequest,
): ClientPostResult<'/api/history'> {
  return client.POST('/api/history', {
    body: entry,
  });
}

export async function patchHistoryEntry(
  id: string,
  patch: HistoryPatchRequest,
): ClientPatchResult<'/api/history/{id}'> {
  return client.PATCH('/api/history/{id}', {
    params: { path: { id } },
    body: patch,
  });
}

export async function toggleHistoryStar(id: string): ClientPutResult<'/api/history/{id}/star'> {
  return client.PUT('/api/history/{id}/star', {
    params: { path: { id } },
  });
}

export async function deleteHistoryEntry(id: string): ClientDeleteResult<'/api/history/{id}'> {
  return client.DELETE('/api/history/{id}', {
    params: { path: { id } },
  });
}

// --- Files ---

const FILE_REGISTER_404_COOLDOWN_MS = 15_000;
const unavailableFileRegisterUntil = new Map<string, number>();
const registeredSessionPaths = new Set<string>();

if (typeof window !== 'undefined') {
  window.addEventListener('tlbx-link-restored', () => {
    unavailableFileRegisterUntil.clear();
    registeredSessionPaths.clear();
  });
}

export function areFilePathsRegistered(sessionId: string, paths: readonly string[]): boolean {
  if (!sessionId || paths.length === 0) return true;
  return paths.every((p) => !p || registeredSessionPaths.has(`${sessionId}\0${p}`));
}

export async function registerFilePaths(
  sessionId: string,
  paths: string[],
): ClientPostResult<'/api/files/register'> {
  if (!sessionId || paths.length === 0) {
    return { data: undefined, response: new Response(null, { status: 204 }) };
  }
  const cooldownUntil = unavailableFileRegisterUntil.get(sessionId) ?? 0;
  if (Date.now() < cooldownUntil) {
    return { data: undefined, response: new Response(null, { status: 204 }) };
  }
  const missing = paths.filter((p) => p && !registeredSessionPaths.has(`${sessionId}\0${p}`));
  if (missing.length === 0) {
    return { data: undefined, response: new Response(null, { status: 204 }) };
  }
  const result = await client.POST('/api/files/register', {
    body: { sessionId, paths: missing },
  });
  if (result.response.ok) {
    if (registeredSessionPaths.size > 500) registeredSessionPaths.clear();
    for (const p of missing) registeredSessionPaths.add(`${sessionId}\0${p}`);
    unavailableFileRegisterUntil.delete(sessionId);
  } else if (result.response.status === 404 || result.response.status === 400) {
    unavailableFileRegisterUntil.set(sessionId, Date.now() + FILE_REGISTER_404_COOLDOWN_MS);
  }
  return result;
}

export async function checkFilePaths(
  paths: string[],
  sessionId?: string,
): ClientPostResult<'/api/files/check'> {
  return client.POST('/api/files/check', {
    params: { query: sessionId ? { sessionId } : {} },
    body: { paths },
  });
}

export async function listDirectory(
  path: string,
  sessionId?: string,
): ClientGetResult<'/api/files/list'> {
  return client.GET('/api/files/list', {
    params: { query: sessionId ? { path, sessionId } : { path } },
  });
}

export async function resolveFilePath(
  sessionId: string,
  path: string,
  deep = false,
): ClientGetResult<'/api/files/resolve'> {
  return client.GET('/api/files/resolve', {
    params: { query: { sessionId, path, deep } },
  });
}
