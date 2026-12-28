/** Browser audio and UI bridge for the tlbx-owned voice orchestrator. */
import {
  requireNativeAudioConsent,
  REVOKE_NATIVE_AI_CONSENT,
} from './appServerControl/nativeAiConsent';
import { setVoiceStatus, setToggleRecording } from './sidebar/voiceSection';
import {
  addChatMessage,
  showChatPanel,
  resetVoiceApprovals,
  toggleChatPanel,
  showToolConfirmation,
  finalizeToolGroup,
} from './chat';
import { processToolRequest } from './voiceTools';
import { bindRecordingsEvents, refreshRecordingsCount } from './voiceRecordings';
import { openVoiceKeySetupModal, type VoiceVaultEntryMeta } from './voiceKeySetup';
import { requestSelectSession } from './comms/stateChannel';
import { createLogger } from './logging';
import { $voiceAvailable } from '../stores';
import type { VoiceToolName } from '../types';

const log = createLogger('voice');

let ws: WebSocket | null = null;
let starting = false;
let activeVoiceProvider = 'google';
let activeVoiceModelLabel = 'Gemini 4 Live';
let voiceWorkerProvider = 'google';
let missingKeyProvider: string | null = null;
let latestVaultEntries: VoiceVaultEntryMeta[] = [];
let generation = 0;
let transcriptRole = '';
let transcriptText = '';
let transcriptTimer: ReturnType<typeof setTimeout> | null = null;
let toolQueue: Promise<void> = Promise.resolve();

interface ExternalVoiceSink {
  onAudio: (base64Pcm: string) => void;
  onClearAudio: () => void;
  onEvent: (event: Record<string, unknown>) => void;
}

let externalSink: ExternalVoiceSink | null = null;
const pendingExternalConfirmations = new Map<string, (approved: boolean) => void>();

declare global {
  interface Window {
    __tlbxWatchVoice?: {
      start: (sink: ExternalVoiceSink, voice?: string) => Promise<boolean>;
      pushAudio: (base64Pcm: string) => void;
      confirmTool: (requestId: string, approved: boolean) => void;
      stop: () => Promise<void>;
      isActive: () => boolean;
    };
  }
}
const orchestrationTools = new Set<VoiceToolName>([
  'session_overview',
  'session_activity',
  'read_scrollback',
  'select_session',
  'create_session',
  'send_prompt',
  'make_input',
  'close_session',
]);

function syncVoiceSelectOptions(voices: string[]): void {
  const select = document.getElementById('voice-select') as HTMLSelectElement | null;
  if (!select || voices.length === 0) return;
  const previous = select.value;
  select.replaceChildren(
    ...voices.map((v) => {
      const label = v.charAt(0).toUpperCase() + v.slice(1);
      return new Option(label, v);
    }),
  );
  if (voices.includes(previous)) {
    select.value = previous;
  } else if (voices[0]) {
    select.value = voices[0];
  }
}

interface VoiceAvailabilityResponse {
  providers: { id: string; configured: boolean }[];
  vaultEntries?: VoiceVaultEntryMeta[];
  voiceProvider?: string;
  voiceProviders?: { id: string; voices?: string[] }[];
  workerModel?: string;
  workerModels?: { id: string; provider: string }[];
}

function evaluateOpenAiVoiceAvailability(data: VoiceAvailabilityResponse): {
  available: boolean;
  missingProvider: string | null;
  status: string;
} {
  const hasOpenAi = data.providers.some((p) => p.id === 'openai' && p.configured);
  const workerProvider = data.workerModels?.find((m) => m.id === data.workerModel)?.provider;
  voiceWorkerProvider = workerProvider ?? 'openai';
  const hasWorkerKey =
    !workerProvider || data.providers.some((p) => p.id === workerProvider && p.configured);
  const available = hasOpenAi && hasWorkerKey;
  const missingProvider = !hasOpenAi ? 'openai' : !hasWorkerKey ? workerProvider : null;
  const status = available
    ? 'Ready · GPT-Live 1.1'
    : !hasOpenAi
      ? 'OpenAI key missing — click Start to link from Secrets'
      : `${workerProvider} key missing — click Start to link from Secrets`;
  return { available, missingProvider, status };
}

function updateToggleNeedsKeyState(needsKey: boolean): void {
  const toggleBtn = document.getElementById('btn-voice-toggle');
  if (!toggleBtn) return;
  toggleBtn.classList.toggle('needs-key', needsKey);
  const statusEl = document.getElementById('voice-status');
  statusEl?.classList.toggle('needs-key', needsKey);
}

export async function refreshVoiceAvailability(): Promise<boolean> {
  try {
    const response = await fetch('/api/ai/settings');
    if (!response.ok) throw new Error('Could not read AI settings');
    const data = (await response.json()) as VoiceAvailabilityResponse;
    latestVaultEntries = data.vaultEntries ?? [];
    const voiceProvider = data.voiceProvider === 'openai' ? 'openai' : 'google';
    activeVoiceProvider = voiceProvider;
    activeVoiceModelLabel = voiceProvider === 'google' ? 'Gemini 4 Live' : 'GPT-Live 1.1';
    const voiceList = data.voiceProviders?.find((vp) => vp.id === voiceProvider)?.voices;
    if (voiceList && voiceList.length > 0) {
      syncVoiceSelectOptions(voiceList);
    }

    const result =
      voiceProvider === 'google'
        ? (() => {
            const hasGoogle = data.providers.some((p) => p.id === 'google' && p.configured);
            voiceWorkerProvider = 'google';
            return {
              available: hasGoogle,
              missingProvider: hasGoogle ? null : 'google',
              status: hasGoogle
                ? 'Ready · Gemini 4 Live'
                : 'Google AI Studio key missing — click Start to link from Secrets',
            };
          })()
        : evaluateOpenAiVoiceAvailability(data);

    missingKeyProvider = result.missingProvider;
    $voiceAvailable.set(result.available);
    updateToggleNeedsKeyState(!result.available);
    if (!ws) setVoiceStatus(result.status);
    return result.available;
  } catch {
    missingKeyProvider = null;
    $voiceAvailable.set(false);
    updateToggleNeedsKeyState(false);
    setVoiceStatus('AI settings unavailable');
    return false;
  }
}

export async function populateMicDropdownPassive(): Promise<void> {
  const select = document.getElementById('mic-select') as HTMLSelectElement | null;
  if (!select) return;
  const selected = select.value;
  const devices = await navigator.mediaDevices.enumerateDevices().catch(() => []);
  select.replaceChildren(new Option('Default microphone', ''));
  for (const device of devices.filter((d) => d.kind === 'audioinput' && d.label))
    select.add(new Option(device.label, device.deviceId));
  select.value = selected;
}

function flushTranscript(): void {
  if (transcriptTimer) clearTimeout(transcriptTimer);
  transcriptTimer = null;
  if (transcriptText && (transcriptRole === 'user' || transcriptRole === 'assistant')) {
    addChatMessage({
      role: transcriptRole,
      content: transcriptText,
      timestamp: new Date().toISOString(),
    });
  }
  transcriptText = '';
  transcriptRole = '';
}

interface VoiceEvent {
  type: string;
  status?: string;
  message?: string;
  role?: 'user' | 'assistant' | 'tool';
  content?: string;
  toolName?: string;
  requestId?: string;
  tool?: VoiceToolName;
  args?: Record<string, unknown>;
  requiresConfirmation?: boolean;
  summary?: string;
  sessionId?: string;
}

function isCurrentSocket(socket: WebSocket): boolean {
  return socket === ws && socket.readyState === WebSocket.OPEN;
}

function formatToolSummary(tool: string, args: Record<string, unknown>): string {
  for (const key of ['justification', 'sessionId', 'command'] as const) {
    const val = args[key];
    if (typeof val === 'string' && val.trim()) return val.trim();
  }
  return tool;
}

function requestExternalConfirmation(
  sink: ExternalVoiceSink,
  requestId: string,
  tool: string,
  args: Record<string, unknown>,
): Promise<boolean> {
  return new Promise<boolean>((resolve) => {
    pendingExternalConfirmations.set(requestId, resolve);
    sink.onEvent({
      type: 'tool_confirm',
      requestId,
      tool,
      summary: formatToolSummary(tool, args),
    });
  });
}

async function handleTool(event: VoiceEvent, socket: WebSocket): Promise<void> {
  if (!event.tool || !event.requestId || socket !== ws || socket.readyState !== WebSocket.OPEN)
    return;
  if (!orchestrationTools.has(event.tool)) {
    socket.send(
      JSON.stringify({
        type: 'tool_response',
        requestId: event.requestId,
        result: null,
        error: 'Unsupported orchestration tool.',
      }),
    );
    return;
  }
  const args = event.args ?? {};
  const approved = !event.requiresConfirmation
    ? true
    : externalSink
      ? await requestExternalConfirmation(externalSink, event.requestId, event.tool, args)
      : await showToolConfirmation(event.tool, args, args.justification as string | undefined);
  // Confirmation can outlive its conversation. Never execute after that connection has ended.
  if (!isCurrentSocket(socket)) return;
  addChatMessage({
    role: 'assistant',
    content: `Calling tool: ${event.tool}\n${JSON.stringify(args, null, 2)}`,
    toolRequestId: event.requestId,
    timestamp: new Date().toISOString(),
  });
  const response = approved
    ? await processToolRequest({
        type: 'tool_request',
        requestId: event.requestId,
        tool: event.tool,
        args,
      })
    : { type: 'tool_response', requestId: event.requestId, result: null, declined: true };
  addChatMessage({
    role: 'tool',
    content: JSON.stringify(response),
    toolName: event.tool,
    toolRequestId: event.requestId,
    timestamp: new Date().toISOString(),
  });
  if (isCurrentSocket(socket)) socket.send(JSON.stringify(response));
}

function renderVoiceMessage(event: VoiceEvent): void {
  if (!event.role || !event.content) return;
  if (event.type === 'transcript') {
    if (transcriptRole !== event.role) flushTranscript();
    transcriptRole = event.role;
    transcriptText += event.content;
    if (transcriptTimer) clearTimeout(transcriptTimer);
    transcriptTimer = setTimeout(flushTranscript, 900);
  } else {
    flushTranscript();
    addChatMessage({
      role: event.role,
      content: event.content,
      ...(event.toolName ? { toolName: event.toolName } : {}),
      timestamp: new Date().toISOString(),
    });
  }
}

async function handleServerToolConfirm(event: VoiceEvent, socket: WebSocket): Promise<void> {
  if (!event.requestId || !event.tool || !isCurrentSocket(socket)) return;
  const args: Record<string, unknown> = event.sessionId ? { sessionId: event.sessionId } : {};
  const approved = externalSink
    ? await requestExternalConfirmation(externalSink, event.requestId, event.tool, {
        ...args,
        justification: event.summary ?? event.tool,
      })
    : await showToolConfirmation(event.tool, args, event.summary);
  if (!isCurrentSocket(socket)) return;
  socket.send(
    JSON.stringify({
      type: 'tool_confirm_reply',
      requestId: event.requestId,
      approved,
    }),
  );
}

function handleReadyEvent(socket: WebSocket): void {
  if (externalSink) {
    starting = false;
    setToggleRecording(true);
    setVoiceStatus(`Watch · ${activeVoiceModelLabel}`);
    externalSink.onEvent({ type: 'ready' });
  } else {
    void beginCapture(socket);
  }
}

function handleTextEvent(event: VoiceEvent): void {
  renderVoiceMessage(event);
  if (event.role && event.content) {
    externalSink?.onEvent({ type: event.type, role: event.role, content: event.content });
  }
}

function handleControlEvent(event: VoiceEvent, socket: WebSocket): void {
  if (event.type === 'tool_request') {
    toolQueue = toolQueue
      .then(() => handleTool(event, socket))
      .catch(() => {
        if (socket === ws) void stopVoiceSession('Tool execution failed');
      });
  } else if (event.type === 'tool_confirm') {
    void handleServerToolConfirm(event, socket);
  } else if (event.type === 'ui_select_session' && event.sessionId) {
    requestSelectSession(event.sessionId, { closeSettingsPanel: false, focusTerminal: true });
  }
}

function handleStatusOrErrorEvent(event: VoiceEvent): void {
  if (event.type === 'status') {
    const status = event.status ?? 'Working';
    setVoiceStatus(status);
    externalSink?.onEvent({ type: 'status', status });
    return;
  }
  const message = event.message ?? 'Voice error';
  externalSink?.onEvent({ type: 'error', message });
  void stopVoiceSession(message);
}

function onMessage(event: VoiceEvent, socket: WebSocket): void {
  switch (event.type) {
    case 'ready':
      handleReadyEvent(socket);
      break;
    case 'status':
    case 'error':
      handleStatusOrErrorEvent(event);
      break;
    case 'transcript':
    case 'chat':
      handleTextEvent(event);
      break;
    case 'clear_audio':
      if (externalSink) externalSink.onClearAudio();
      else void window.stopAudioPlayback?.();
      break;
    case 'tool_request':
    case 'tool_confirm':
    case 'ui_select_session':
      handleControlEvent(event, socket);
      break;
  }
}

async function beginCapture(socket: WebSocket): Promise<void> {
  const microphone =
    (document.getElementById('mic-select') as HTMLSelectElement | null)?.value || null;
  try {
    const success = await window.startRecording?.(
      (audio: string) => {
        if (socket === ws && socket.readyState === WebSocket.OPEN) {
          if (socket.bufferedAmount > 1024 * 1024) {
            void stopVoiceSession('Audio connection is too slow');
            return;
          }
          socket.send(Uint8Array.from(atob(audio), (c) => c.charCodeAt(0)));
        }
      },
      100,
      microphone,
      24000,
    );
    if (socket !== ws) return;
    if (!success) throw new Error('Microphone could not be started');
    starting = false;
    setToggleRecording(true);
    setVoiceStatus(`Listening · ${activeVoiceModelLabel}`);
    await populateMicDropdownPassive();
  } catch {
    if (socket === ws) await stopVoiceSession('Microphone could not be started');
  }
}

async function ensureVoicePrerequisites(
  current: number,
  external: ExternalVoiceSink | undefined,
): Promise<boolean> {
  if (!external && !(await window.initAudioWithUserInteraction?.()))
    throw new Error('Audio initialization failed');
  if (current !== generation) return false;
  if (!(await refreshVoiceAvailability()))
    throw new Error(
      activeVoiceProvider === 'google'
        ? 'Add a Google AI Studio key in AI & Voice settings'
        : 'Add an OpenAI key in AI & Voice settings',
    );
  if (current !== generation) return false;
  if (!external) {
    await requireNativeAudioConsent(voiceWorkerProvider);
    if (current !== generation) return false;
  }
  return true;
}

function resolveSelectedVoice(overrideVoice?: string): string {
  const fallback = activeVoiceProvider === 'google' ? 'Aoede' : 'marin';
  return (
    overrideVoice ||
    (document.getElementById('voice-select') as HTMLSelectElement | null)?.value ||
    fallback
  );
}

let transition: { phase: 'starting' | 'stopping' } | null = null;

export async function startVoiceSession(
  external?: ExternalVoiceSink,
  overrideVoice?: string,
): Promise<boolean> {
  if (transition || starting) return false;
  const attempt = { phase: 'starting' } as const;
  transition = attempt;
  try {
    return await connectVoiceSession(attempt, external, overrideVoice);
  } finally {
    if (transition === attempt) transition = null;
  }
}

async function connectVoiceSession(
  attempt: { phase: 'starting' },
  external?: ExternalVoiceSink,
  overrideVoice?: string,
): Promise<boolean> {
  if (ws) {
    if (!external) return false;
    await disconnectVoiceSession('Switching to Watch');
    if (transition !== attempt) return false;
  }
  resetVoiceApprovals();
  starting = true;
  externalSink = external ?? null;
  const current = ++generation;
  setVoiceStatus(external ? 'Watch connecting…' : 'Connecting…');
  try {
    if (!(await ensureVoicePrerequisites(current, external))) return false;
    const socket = new WebSocket(
      `${location.protocol === 'https:' ? 'wss:' : 'ws:'}//${location.host}/ws/voice`,
    );
    socket.binaryType = 'arraybuffer';
    ws = socket;
    toolQueue = Promise.resolve();
    const timeout = setTimeout(() => {
      if (starting && socket === ws) void stopVoiceSession('Voice connection timed out');
    }, 30000);
    socket.onopen = () => {
      if (socket !== ws) return;
      if (!externalSink) showChatPanel();
      socket.send(JSON.stringify({ type: 'start', voice: resolveSelectedVoice(overrideVoice) }));
    };
    socket.onmessage = (message: MessageEvent<string | ArrayBuffer>) => {
      if (socket !== ws) return;
      if (message.data instanceof ArrayBuffer) {
        const bytes = new Uint8Array(message.data);
        let binary = '';
        for (const byte of bytes) binary += String.fromCharCode(byte);
        const b64 = btoa(binary);
        if (externalSink) externalSink.onAudio(b64);
        else void window.playAudio?.(b64, 24000);
      } else {
        try {
          onMessage(JSON.parse(message.data) as VoiceEvent, socket);
        } catch {
          void stopVoiceSession('Invalid voice response');
        }
      }
    };
    socket.onclose = () => {
      clearTimeout(timeout);
      if (socket === ws) void stopVoiceSession('Disconnected');
    };
    socket.onerror = () => {
      clearTimeout(timeout);
      if (socket === ws) void stopVoiceSession('Connection failed · check AI & Voice settings');
    };
    return true;
  } catch (error) {
    if (current === generation) {
      const msg = error instanceof Error ? error.message : 'Connection failed';
      externalSink?.onEvent({ type: 'error', message: msg });
      await stopVoiceSession(msg);
    }
    return false;
  }
}

export async function stopVoiceSession(status = 'Ready'): Promise<void> {
  if (transition?.phase === 'stopping') return;
  transition = { phase: 'stopping' };
  try {
    await disconnectVoiceSession(status);
  } finally {
    transition = null;
  }
}

async function disconnectVoiceSession(status: string): Promise<void> {
  resetVoiceApprovals();
  generation++;
  starting = false;
  const sink = externalSink;
  externalSink = null;
  for (const resolve of pendingExternalConfirmations.values()) resolve(false);
  pendingExternalConfirmations.clear();
  const socket = ws;
  ws = null;
  if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ type: 'stop' }));
  socket?.close();
  if (!sink) {
    await window.stopRecording?.();
    await window.stopAudioPlayback?.();
  } else {
    sink.onEvent({ type: 'stopped', status });
  }
  flushTranscript();
  finalizeToolGroup();
  setToggleRecording(false);
  setVoiceStatus(status);
}

async function promptMissingVoiceKeyIfNeeded(): Promise<boolean> {
  const ok = await refreshVoiceAvailability();
  if (ok) return true;
  if (missingKeyProvider) {
    openVoiceKeySetupModal({
      provider: missingKeyProvider,
      engineLabel: activeVoiceModelLabel,
      vaultEntries: latestVaultEntries,
      onConfigured: async () => {
        if (await refreshVoiceAvailability()) {
          await startVoiceSession();
        }
      },
    });
  }
  return false;
}

export function bindVoiceEvents(): void {
  document.getElementById('btn-voice-toggle')?.addEventListener('click', () => {
    if (ws || starting) {
      void stopVoiceSession();
      return;
    }
    void (async () => {
      if (await promptMissingVoiceKeyIfNeeded()) {
        await startVoiceSession();
      }
    })();
  });
  document.getElementById('voice-status')?.addEventListener('click', () => {
    if (!ws && !starting && missingKeyProvider) {
      void promptMissingVoiceKeyIfNeeded();
    }
  });
  document.getElementById('btn-voice-chat')?.addEventListener('click', toggleChatPanel);
  bindRecordingsEvents();
  window.__tlbxWatchVoice = {
    start: (sink, voice) => startVoiceSession(sink, voice),
    pushAudio: (base64Pcm) => {
      if (!externalSink || !ws || ws.readyState !== WebSocket.OPEN || !base64Pcm) return;
      if (ws.bufferedAmount > 1024 * 1024) return;
      const raw = atob(base64Pcm);
      const bytes = new Uint8Array(raw.length);
      for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
      ws.send(bytes);
    },
    confirmTool: (requestId, approved) => {
      const resolve = pendingExternalConfirmations.get(requestId);
      if (resolve) {
        pendingExternalConfirmations.delete(requestId);
        resolve(approved);
      }
    },
    stop: () => stopVoiceSession('Ready'),
    isActive: () => externalSink !== null && (ws !== null || starting),
  };
  window.addEventListener(REVOKE_NATIVE_AI_CONSENT, () => {
    if (ws || starting) void stopVoiceSession();
  });
  window.addEventListener('pagehide', () => {
    void stopVoiceSession();
  });
}

export async function initVoiceControls(): Promise<void> {
  try {
    await refreshVoiceAvailability();
    await populateMicDropdownPassive();
    void refreshRecordingsCount();
  } catch (error) {
    log.warn(() => `Voice controls initialization failed: ${String(error)}`);
    setVoiceStatus('Voice controls unavailable');
  }
}
