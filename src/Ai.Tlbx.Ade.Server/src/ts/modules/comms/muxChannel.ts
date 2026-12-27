import {
  SocketReadiness,
  resumeProbeTimeoutMs,
  SOCKET_PROGRESS_TIMEOUT_MS,
} from './socketReadiness';
/* eslint-disable max-lines -- Mux transport remains the protocol coordinator; hot-path helpers are split out as they become stable. */
/**
 * Mux WebSocket terminal I/O. Output ordering is strict per session, not global;
 * xterm's own WriteBuffer remains the user-visible parse boundary.
 */

import type { TerminalState } from '../../types';
import { resetMobileTerminalTextInput } from '../terminal/mobileTextInput';
import { handleAuthenticatedWebSocketClose } from '../auth/sessionLifetime';
import { createLogger } from '../logging';
import {
  MUX_HEADER_SIZE,
  MUX_PROTOCOL_VERSION,
  MUX_MIN_COMPATIBLE_VERSION,
  MUX_TYPE_OUTPUT,
  MUX_TYPE_INPUT,
  MUX_TYPE_RESYNC,
  MUX_TYPE_BUFFER_REQUEST,
  MUX_TYPE_COMPRESSED_OUTPUT,
  MUX_TYPE_ACTIVE_HINT,
  MUX_TYPE_PING,
  MUX_TYPE_FOREGROUND_CHANGE,
  MUX_TYPE_DATA_LOSS,
  MUX_TYPE_PONG,
  MUX_TYPE_SYNC_COMPLETE,
  MUX_TYPE_VISIBLE_SESSIONS_HINT,
  MUX_TYPE_BACKGROUND_SESSIONS_HINT,
  MUX_TYPE_RECOVERY_BEGIN,
  MUX_TYPE_RECOVERY_END,
  WS_CLOSE_SERVER_SHUTDOWN,
} from '../../constants';
import type { ForegroundChangePayload } from '../../types';
import { handleForegroundChange } from '../process';
import { scanOutputForPaths } from '../terminal/fileLinks';
import {
  hideBurstCursor,
  processCursorVisibilityControls,
  reconcileSynchronizedOutputCursorState,
  scheduleBurstCursorShow,
  shouldHideCursorForOutput,
  showBurstCursor,
} from './cursorVisibility';
import { clearBracketedPasteScanState, scanBracketedPasteMode } from './bracketedPasteScan';
import {
  classifyTerminalFrameSequence,
  maxSequence,
  trimFrameToUnseenSuffix,
} from './terminalFrameTrim';
import * as muxSessionRouting from './muxSessionRouting';
import { resolveMuxDataLossReason } from './muxDataLoss';
import { bufferedInputFrameType, createMuxInputFrame } from './muxInputFrame';
import { tryMergeOutputPayloads } from './muxOutputPayload';
import { createPrintableInputBurstCoalescer } from './printableInputBurst';
import {
  appendTerminalWriteBatch,
  canAppendTerminalWriteBatch,
  combineTerminalWriteChunks,
  type TerminalOutputDelivery,
  type TerminalWriteBatch,
} from './muxOutputBatch';
import {
  buildResumeCursorQueryValue,
  countLocalTerminals,
  createBufferRequestFrame,
  getResumeSequence,
} from './muxResumeCursor';
import {
  armOutputRttMeasurement as armTrackedOutputRttMeasurement,
  consumeCompletedOutputRtt,
  createOutputRttTracker,
  recordOutputRttInput,
  resetOutputRttTracker,
} from './outputRttTracker';
import {
  clearInputLatencyTraceInFlight,
  handleMuxInputTraceResultFrame,
  maybeSendInputTraceMarker,
  recordInputTraceOutputParsed,
  recordInputTraceOutputReceived,
  resetInputLatencyTraceRuntime,
} from './inputLatencyTrace';
export {
  offInputLatencyTrace,
  onInputLatencyTrace,
  setInputLatencyTraceConsumerEnabled,
  setInputLatencyTracingEnabled,
} from './inputLatencyTrace';
export type { InputLatencyTraceSnapshot } from './inputLatencyTrace';
import {
  parseOutputFrame,
  parseCompressedOutputFrame,
  ReconnectController,
  checkVersionAndReload,
  createWsUrl,
  closeWebSocket,
} from '../../utils';
import { handleStateUpdate } from './stateChannel';
import { getSessions } from '../../api/client';
import { applyTerminalScaling } from '../terminal/scaling';
import { createTerminalReplayPrefix } from '../terminal/replayState';
import { isSharedSessionRoute } from '../share';
import { isHubSessionId } from '../hub/runtime';
import { requestHubBufferRefresh, sendHubInput } from '../hub/channel';
import {
  $currentSettings,
  OUTPUT_GRID_CONFIRMATION_MS,
  forgetTerminalOutputGrid,
  getSession,
  getTerminalSizeControl,
  getTerminalSizeDimensions,
  observeTerminalOutputGrid,
} from '../../stores';
import { requestSizeControlForCurrentInput, resizeTerminalWithControl } from './stateChannel';
import {
  muxWs,
  sessionTerminals,
  pendingOutputFrames,
  pendingTerminalReplayModes,
  sessionsNeedingResync,
  setMuxWs,
  setServerProtocolVersion,
  setBellNotificationsSuppressed,
} from '../../state';
import {
  $muxWsConnected,
  $muxHasConnected,
  $activeSessionId,
  $stateWsConnected,
  $dataLossDetected,
} from '../../stores';

const log = createLogger('mux');
const muxReconnect = new ReconnectController();
const muxReadiness = new SocketReadiness();
const textEncoder = new TextEncoder();

let syncCompleteTimeout: number | null = null;
let syncCompletePending = false;

interface BrowserTransportSnapshot {
  receivedSeq: bigint;
  submittedSeq: bigint;
  renderedSeq: bigint;
  dataLossCount: number;
  lastDataLossReason: string | null;
  lastReplayReason: string | null;
  lastReplayBytes: number;
  recoveryRequested: number;
  recoveryCoalesced: number;
  recoveryCompleted: number;
  recoveryResetCount: number;
  recoveryGapCount: number;
  recoveryReplayBytes: number;
  lastRecoveryCause: string | null;
}

interface ActiveSessionRecovery {
  generation: number;
  sourceSequenceEndExclusive: bigint;
  endReceived: boolean;
  replayBytes: number;
  resetTerminal: boolean;
  prepared: boolean;
  ready: Promise<void> | null;
  releaseBarrier: () => void;
  parseWatchdog: ReturnType<typeof setTimeout> | null;
}

const pendingBufferRefreshes = new Map<
  string,
  { mode: 'fullReplay' | 'quickResume'; recoveryCause: string }
>();
const browserTransportSnapshots = new Map<string, BrowserTransportSnapshot>();
const activeSessionRecoveries = new Map<string, ActiveSessionRecovery>();
const recoveryPreparationBarrierBypasses = new Set<string>();
const RECOVERY_REQUEST_IN_FLIGHT_TIMEOUT_MS = 4000;
const recoveryRequestsInFlight = new Set<string>();
const recoveryRequestTimers = new Map<string, ReturnType<typeof setTimeout>>();
const recoveryFollowupCauses = new Map<
  string,
  { mode: 'quickResume' | 'fullReplay'; cause: string }
>();
function runRecoveryFollowup(sessionId: string): void {
  const followup = recoveryFollowupCauses.get(sessionId);
  recoveryFollowupCauses.delete(sessionId);
  if (followup) requestBufferRefresh(sessionId, followup.mode, followup.cause);
}

function clearRecoveryRequestTimer(sessionId: string): void {
  const timer = recoveryRequestTimers.get(sessionId);
  if (timer !== undefined) {
    clearTimeout(timer);
    recoveryRequestTimers.delete(sessionId);
  }
}

function clearRecoveryRequestInFlight(sessionId: string): void {
  clearRecoveryRequestTimer(sessionId);
  recoveryRequestsInFlight.delete(sessionId);
}

function clearAllRecoveryRequestsInFlight(): void {
  recoveryRequestTimers.forEach((timer) => {
    clearTimeout(timer);
  });
  recoveryRequestTimers.clear();
  recoveryRequestsInFlight.clear();
}

function armRecoveryRequestTimeout(sessionId: string): void {
  clearRecoveryRequestTimer(sessionId);
  const timer = setTimeout(() => {
    recoveryRequestTimers.delete(sessionId);
    if (!recoveryRequestsInFlight.has(sessionId) || activeSessionRecoveries.has(sessionId)) {
      return;
    }
    recoveryRequestsInFlight.delete(sessionId);
    runRecoveryFollowup(sessionId);
  }, RECOVERY_REQUEST_IN_FLIGHT_TIMEOUT_MS);
  recoveryRequestTimers.set(sessionId, timer);
}

function discardSessionRecovery(sessionId: string): void {
  const recovery = activeSessionRecoveries.get(sessionId);
  activeSessionRecoveries.delete(sessionId);
  if (recovery && recovery.parseWatchdog !== null) clearTimeout(recovery.parseWatchdog);
  if (recovery?.ready) {
    recovery.ready = null;
    recovery.releaseBarrier();
  }
}

function discardAllSessionRecoveries(): void {
  [...activeSessionRecoveries.keys()].forEach(discardSessionRecovery);
}
function forEachLocalTerminal(callback: (state: TerminalState, sessionId: string) => void): void {
  sessionTerminals.forEach((state, sessionId) => {
    if (isHubSessionId(sessionId)) {
      return;
    }

    callback(state, sessionId);
  });
}

function scanBracketedPaste(data: Uint8Array, sessionId: string): void {
  const mode = scanBracketedPasteMode(data, sessionId);
  if (mode !== null) bracketedPasteState.set(sessionId, mode);
}

const pendingInputQueue: Array<{ sessionId: string; data: string }> = [];
let inputChannelReady = false;
let inputProtocolVersion = 1;

async function refreshSessionList(): Promise<void> {
  try {
    const { data, response } = await getSessions();
    if (!response.ok || !data) return;

    handleStateUpdate(data.sessions);
    log.info(() => `Refreshed session list: ${data.sessions.length} sessions`);
  } catch (e) {
    log.warn(() => `Failed to refresh session list: ${String(e)}`);
  }
}

const pongCallbacks = new Map<number, (mode: number, rtt: number) => void>();
let lastPingTimestamp = 0;
function nextPingTimestamp(): number {
  lastPingTimestamp = Math.max(performance.now(), lastPingTimestamp + 0.001);
  return lastPingTimestamp;
}

/** A resume probe is independent of the latency panel's outstanding ping. */
export function probeMuxWebSocket(): Promise<boolean> {
  const socket = muxWs;
  if (!socket || socket.readyState !== WebSocket.OPEN) return Promise.resolve(false);
  return new Promise((resolve) => {
    const finish = (healthy: boolean): void => {
      clearTimeout(timeout);
      socket.removeEventListener('message', received);
      resolve(healthy || muxWs !== socket);
    };
    // Any fresh server frame proves this connection is alive, even if output
    // arrives before the ping reply. Painting is not part of transport health.
    const received = (): void => {
      finish(true);
    };
    const timeout = setTimeout(() => {
      finish(false);
    }, resumeProbeTimeoutMs());
    socket.addEventListener('message', received, { once: true });
    const frame = new Uint8Array(MUX_HEADER_SIZE + 9);
    frame[0] = MUX_TYPE_PING;
    encodeSessionId(frame, 1, $activeSessionId.get() ?? '00000000');
    new DataView(frame.buffer).setFloat64(MUX_HEADER_SIZE + 1, nextPingTimestamp(), true);
    try {
      socket.send(frame);
    } catch {
      finish(false);
    }
  });
}

export function sendPing(sessionId: string, mode: 0 | 1): Promise<number> {
  return new Promise((resolve, reject) => {
    if (!muxWs || muxWs.readyState !== WebSocket.OPEN) {
      reject(new Error('WebSocket not connected'));
      return;
    }

    const timestamp = nextPingTimestamp();
    const timestampBytes = new Float64Array([timestamp]);
    const timestampBuffer = new Uint8Array(timestampBytes.buffer);

    // Frame: [type:1][sessionId:8][mode:1][timestamp:8]
    const frame = new Uint8Array(MUX_HEADER_SIZE + 1 + 8);
    frame[0] = MUX_TYPE_PING;
    encodeSessionId(frame, 1, sessionId);
    frame[MUX_HEADER_SIZE] = mode;
    frame.set(timestampBuffer, MUX_HEADER_SIZE + 1);
    sendFrame(frame);

    const timeout = setTimeout(() => {
      pongCallbacks.delete(timestamp);
      reject(new Error('Ping timeout'));
    }, 5000);

    pongCallbacks.set(timestamp, (pongMode, rtt) => {
      if (pongMode === mode) {
        clearTimeout(timeout);
        pongCallbacks.delete(timestamp);
        resolve(Math.max(0, rtt));
      }
    });
  });
}

/**
 * Measure both server and mthost RTT for a session.
 */
export async function measureLatency(
  sessionId: string,
): Promise<{ serverRtt: number | null; mthostRtt: number | null }> {
  const result = { serverRtt: null as number | null, mthostRtt: null as number | null };

  try {
    result.serverRtt = await sendPing(sessionId, 0);
  } catch {
    /* timeout or disconnect */
  }

  try {
    result.mthostRtt = await sendPing(sessionId, 1);
  } catch {
    /* timeout or disconnect */
  }

  return result;
}

// =============================================================================
// Input→Output RTT Tracking
// =============================================================================

let lastOutputRtt: number | null = null;
type OutputRttListener = (sessionId: string, rtt: number) => void;
const outputRttListeners = new Set<OutputRttListener>();
// WebSocket receipt is too early to reflect what the user sees. This tracker
// holds the timestamp until xterm finishes parsing the first post-input chunk.
const outputRttTracker = createOutputRttTracker();

let lastFlushDelayMs: number | null = null;
let lastServerIoRttMs: number | null = null;

export function getLastOutputRtt(): number | null {
  return lastOutputRtt;
}

export function getLastFlushDelay(): number | null {
  return lastFlushDelayMs;
}

export function getLastServerIoRtt(): number | null {
  return lastServerIoRttMs;
}

export function onOutputRtt(cb: OutputRttListener | null): void {
  if (cb) {
    outputRttListeners.add(cb);
  }
}

export function offOutputRtt(cb: OutputRttListener): void {
  outputRttListeners.delete(cb);
}

function recordInputTimestamp(sessionId: string): void {
  recordOutputRttInput(outputRttTracker, sessionId, performance.now());
}

function armOutputRttMeasurement(sessionId: string): void {
  // We deliberately move the timestamp only when the first post-input output
  // frame actually arrives. The final RTT is then reported when xterm finishes
  // parsing that first frame, which matches visible terminal latency much more
  // closely than measuring at WebSocket receipt time.
  armTrackedOutputRttMeasurement(outputRttTracker, sessionId);
}

function measureCompletedOutputRtt(sessionId: string): void {
  const rtt = consumeCompletedOutputRtt(outputRttTracker, sessionId, performance.now());
  if (rtt === null) {
    return;
  }

  lastOutputRtt = rtt;
  for (const listener of outputRttListeners) {
    listener(sessionId, lastOutputRtt);
  }
}

// Track last hinted session to avoid redundant hints
let lastHintedSessionId: string | null = null;
let currentVisibilityActiveSessionId: string | null = null;
let currentVisibleSessionIds: string[] = [];
let currentBackgroundSessionIds: string[] = [];
let muxSuspendedForBrowserBackground = false;

// =============================================================================
// Per-Session Output Delivery
// =============================================================================
//
// Each session keeps a small owned queue so we can preserve strict in-order
// delivery across async decompression and xterm's async write callback.
//
// We intentionally keep tlbx's own queue shallow. xterm already preserves
// write order internally, so we only use its async callback for "parsed and
// visible" notifications while periodically yielding the main thread to keep
// input responsive during flood output.

interface OutputFrameItem {
  sessionId: string;
  generation: number;
  payload: Uint8Array;
  compressed: boolean;
}

interface SessionOutputQueue {
  items: OutputFrameItem[];
  index: number;
  bytes: number;
  processing: boolean;
}

const MAX_QUEUED_FRAMES_PER_SESSION = 2000;
const MAX_QUEUED_BYTES_PER_SESSION = 4 * 1024 * 1024;
const MAX_PENDING_FRAMES_PER_SESSION = 1000;
const QUEUE_COMPACT_THRESHOLD = 1000;
const OUTPUT_DRAIN_BUDGET_MS = 3;
const MAX_TERMINAL_WRITE_BATCH_BYTES = 64 * 1024;
// xterm checks its time budget between writes, never inside one input chunk.
// Keep large transport batches from becoming indivisible parser long tasks.
const MAX_XTERM_WRITE_BYTES = 4 * 1024;
const MAX_XTERM_UNPARSED_BYTES = 512 * 1024;
const XTERM_PARSE_BARRIER_TIMEOUT_MS = 5000;
const MAX_PRINTABLE_INPUT_COALESCING_MS = 200;

interface TerminalParseDebt {
  bytes: number;
  listeners: Set<() => void>;
}
// Debt belongs to the actual parser, not a drain call or socket generation.
// Retired callbacks can release their own parser's bytes, never a replacement's.
const terminalParseDebt = new WeakMap<TerminalState, TerminalParseDebt>();
const terminalParseWaits = new Map<string, Set<() => void>>();
let terminalParseStallHandler: ((sessionId: string, state: TerminalState) => void) | null = null;
let outputDrainStartedAt: number | null = null;
let outputDrainYield: Promise<void> | null = null;

export function setTerminalParseStallHandler(
  handler: (sessionId: string, state: TerminalState) => void,
): void {
  terminalParseStallHandler = handler;
}

function getTerminalParseDebt(state: TerminalState): TerminalParseDebt {
  let debt = terminalParseDebt.get(state);
  if (!debt) {
    debt = { bytes: 0, listeners: new Set() };
    terminalParseDebt.set(state, debt);
  }
  return debt;
}

function cancelTerminalParseWaits(sessionId?: string): void {
  if (sessionId !== undefined) {
    terminalParseWaits.get(sessionId)?.forEach((finish) => {
      finish();
    });
  } else {
    terminalParseWaits.forEach((waits) => {
      waits.forEach((finish) => {
        finish();
      });
    });
  }
}

function yieldOutputDrains(): Promise<void> {
  outputDrainYield ??= yieldToMain().then(() => {
    outputDrainStartedAt = null;
    outputDrainYield = null;
  });
  return outputDrainYield;
}

const sessionOutputQueues = new Map<string, SessionOutputQueue>();
const scheduledOutputQueues = new Set<string>();
const sessionOutputGenerations = new Map<string, number>();
let nextOutputGeneration = 1;
let yieldToMainChannel: MessageChannel | null = null;
const pendingYieldToMainResolves: Array<() => void> = [];
const printableInputCoalescer = createPrintableInputBurstCoalescer(
  getPrintableInputCoalescingMs,
  sendInputNow,
);

function getPrintableInputCoalescingMs(): number {
  const value = $currentSettings.get()?.terminalInputCoalescingMs;
  return typeof value === 'number' && Number.isFinite(value)
    ? Math.max(0, Math.min(MAX_PRINTABLE_INPUT_COALESCING_MS, value))
    : 0;
}

function compactSessionQueue(queue: SessionOutputQueue): void {
  if (queue.index > 0) {
    queue.items.splice(0, queue.index);
    queue.index = 0;
  }
}

function yieldToMain(): Promise<void> {
  const scheduler = (
    globalThis as typeof globalThis & {
      scheduler?: { yield?: () => Promise<void> };
    }
  ).scheduler;
  if (typeof scheduler?.yield === 'function') {
    return scheduler.yield();
  }

  if (typeof MessageChannel !== 'undefined') {
    if (!yieldToMainChannel) {
      yieldToMainChannel = new MessageChannel();
      yieldToMainChannel.port1.onmessage = () => {
        pendingYieldToMainResolves.shift()?.();
      };
    }

    return new Promise((resolve) => {
      pendingYieldToMainResolves.push(resolve);
      yieldToMainChannel?.port2.postMessage(0);
    });
  }

  return new Promise((resolve) => setTimeout(resolve, 0));
}

function getOrCreateBrowserTransportSnapshot(sessionId: string): BrowserTransportSnapshot {
  let snapshot = browserTransportSnapshots.get(sessionId);
  if (!snapshot) {
    snapshot = {
      receivedSeq: 0n,
      submittedSeq: 0n,
      renderedSeq: 0n,
      dataLossCount: 0,
      lastDataLossReason: null,
      lastReplayReason: null,
      lastReplayBytes: 0,
      recoveryRequested: 0,
      recoveryCoalesced: 0,
      recoveryCompleted: 0,
      recoveryResetCount: 0,
      recoveryGapCount: 0,
      recoveryReplayBytes: 0,
      lastRecoveryCause: null,
    };
    browserTransportSnapshots.set(sessionId, snapshot);
  }

  return snapshot;
}

export function getBrowserTransportSnapshot(sessionId: string): BrowserTransportSnapshot | null {
  return browserTransportSnapshots.get(sessionId) ?? null;
}

/** Await a server recovery boundary and xterm parsing, without resetting output. */
export async function prepareMuxTerminalCapture(sessionIds: readonly string[]): Promise<void> {
  const deadline = Date.now() + 8000;
  const waitUntil = async (ready: () => boolean): Promise<void> => {
    while (!ready()) {
      if (Date.now() >= deadline)
        throw new Error('Terminal capture timed out awaiting fresh output');
      await new Promise((resolve) => setTimeout(resolve, 25));
    }
  };
  await waitUntil(() => $muxWsConnected.get());
  const ids = sessionIds.filter((id) => !isHubSessionId(id) && sessionTerminals.get(id)?.opened);
  for (const id of ids) {
    await waitUntil(() => !recoveryRequestsInFlight.has(id) && !activeSessionRecoveries.has(id));
    const completed = getOrCreateBrowserTransportSnapshot(id).recoveryCompleted;
    requestBufferRefresh(id, 'quickResume', 'browser_capture');
    await waitUntil(() => {
      const snapshot = browserTransportSnapshots.get(id);
      return (
        !!snapshot &&
        snapshot.recoveryCompleted > completed &&
        snapshot.renderedSeq === snapshot.receivedSeq &&
        !sessionTerminals.get(id)?.terminal.modes.synchronizedOutputMode
      );
    });
  }
}

/** Releases every per-session transport owner when a terminal is destroyed. */
export function forgetMuxSession(sessionId: string): void {
  forgetTerminalOutputGrid(sessionId);
  clearQueuedOutput(sessionId);
  pendingOutputFrames.delete(sessionId);
  pendingTerminalReplayModes.delete(sessionId);
  sessionsNeedingResync.delete(sessionId);
  browserTransportSnapshots.delete(sessionId);
  discardSessionRecovery(sessionId);
  clearRecoveryRequestInFlight(sessionId);
  recoveryFollowupCauses.delete(sessionId);
  recoveryPreparationBarrierBypasses.delete(sessionId);
  pendingBufferRefreshes.delete(sessionId);
  bracketedPasteState.delete(sessionId);
  clearBracketedPasteScanState(sessionId);
  sessionOutputGenerations.delete(sessionId);
}

function getPendingFrameCount(queue: SessionOutputQueue): number {
  return queue.items.length - queue.index;
}

function getOrCreateSessionQueue(sessionId: string): SessionOutputQueue {
  let queue = sessionOutputQueues.get(sessionId);
  if (!queue) {
    queue = { items: [], index: 0, bytes: 0, processing: false };
    sessionOutputQueues.set(sessionId, queue);
  }
  return queue;
}

function getOutputGeneration(sessionId: string): number {
  let generation = sessionOutputGenerations.get(sessionId);
  if (generation === undefined) {
    generation = nextOutputGeneration++;
    sessionOutputGenerations.set(sessionId, generation);
  }
  return generation;
}

function isOutputGenerationCurrent(sessionId: string, generation: number): boolean {
  return sessionOutputGenerations.get(sessionId) === generation;
}

function clearQueuedOutput(sessionId?: string): void {
  cancelTerminalParseWaits(sessionId);
  if (sessionId !== undefined) {
    sessionOutputGenerations.set(sessionId, nextOutputGeneration++);
    sessionOutputQueues.delete(sessionId);
    scheduledOutputQueues.delete(sessionId);
    outputRttTracker.inputTimestamps.delete(sessionId);
    outputRttTracker.pendingOutputTimestamps.delete(sessionId);
    return;
  }

  const knownSessionIds = new Set([
    ...sessionOutputGenerations.keys(),
    ...sessionOutputQueues.keys(),
  ]);
  knownSessionIds.forEach((knownSessionId) => {
    sessionOutputGenerations.set(knownSessionId, nextOutputGeneration++);
  });
  sessionOutputQueues.clear();
  scheduledOutputQueues.clear();
  resetOutputRttTracker(outputRttTracker);
}

function noteQueueOverflow(sessionId: string): void {
  log.warn(() => `Output queue full for ${sessionId}, dropping oldest queued frame`);
  $dataLossDetected.set({
    sessionId,
    timestamp: Date.now(),
    reason: 'browser_pending_overflow',
  });
  const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
  snapshot.dataLossCount += 1;
  snapshot.lastDataLossReason = 'browser_pending_overflow';
}

function dequeueOutputFrame(sessionId: string): OutputFrameItem | null {
  const queue = sessionOutputQueues.get(sessionId);
  if (!queue) {
    return null;
  }

  const item = queue.items[queue.index];
  if (!item) {
    queue.items.length = 0;
    queue.index = 0;
    queue.bytes = 0;
    sessionOutputQueues.delete(sessionId);
    return null;
  }

  queue.index++;
  queue.bytes = Math.max(0, queue.bytes - item.payload.byteLength);

  if (getPendingFrameCount(queue) === 0) {
    // Do not remove the queue object yet. The current worker may still be
    // waiting on async decompression or a timed yield, and deleting it early
    // would let a second worker start for the same session and break strict
    // per-session ordering.
    queue.items.length = 0;
    queue.index = 0;
    queue.bytes = 0;
  } else if (queue.index >= QUEUE_COMPACT_THRESHOLD) {
    compactSessionQueue(queue);
  }

  return item;
}

function queueOutputFrame(sessionId: string, payload: Uint8Array, compressed: boolean): void {
  const queue = getOrCreateSessionQueue(sessionId);
  const lastItem = queue.items[queue.items.length - 1];
  if (
    !compressed &&
    lastItem &&
    !lastItem.compressed &&
    queue.bytes + payload.byteLength - 12 <= MAX_QUEUED_BYTES_PER_SESSION
  ) {
    const mergedPayload = tryMergeOutputPayloads(lastItem.payload, payload);
    if (
      mergedPayload &&
      queue.bytes - lastItem.payload.byteLength + mergedPayload.byteLength <=
        MAX_QUEUED_BYTES_PER_SESSION
    ) {
      queue.bytes += mergedPayload.byteLength - lastItem.payload.byteLength;
      lastItem.payload = mergedPayload;
      scheduleSessionOutputQueue(sessionId, getOutputGeneration(sessionId));
      return;
    }
  }

  const pendingCount = getPendingFrameCount(queue);
  if (
    pendingCount >= MAX_QUEUED_FRAMES_PER_SESSION ||
    queue.bytes + payload.byteLength > MAX_QUEUED_BYTES_PER_SESSION
  ) {
    noteQueueOverflow(sessionId);
    queue.items.length = 0;
    queue.index = 0;
    queue.bytes = 0;
    sessionOutputQueues.delete(sessionId);
    sessionsNeedingResync.add(sessionId);
    requestSessionRecovery(sessionId, 'browser_output_queue_overflow');
    return;
  }

  queue.items.push({ sessionId, generation: getOutputGeneration(sessionId), payload, compressed });
  queue.bytes += payload.byteLength;
  scheduleSessionOutputQueue(sessionId, getOutputGeneration(sessionId));
}

function scheduleSessionOutputQueue(sessionId: string, generation: number): void {
  if (scheduledOutputQueues.has(sessionId)) {
    return;
  }

  scheduledOutputQueues.add(sessionId);
  void Promise.resolve().then(() => {
    scheduledOutputQueues.delete(sessionId);
    if (!isOutputGenerationCurrent(sessionId, generation)) {
      return;
    }
    void processSessionOutputQueue(sessionId, generation);
  });
}

// eslint-disable-next-line complexity -- one ordered worker coordinates decompression, batching, main-thread yields, and bounded xterm parse backpressure.
async function processSessionOutputQueue(sessionId: string, generation: number): Promise<void> {
  const queue = sessionOutputQueues.get(sessionId);
  if (!queue || queue.processing) {
    return;
  }

  queue.processing = true;
  let writeBatch: TerminalWriteBatch | null = null;
  const flushWriteBatch = (): Promise<void> | null => {
    if (!writeBatch) {
      return null;
    }

    const latestParseBarrier = deliverTerminalWriteBatch(writeBatch, generation);
    writeBatch = null;
    return latestParseBarrier;
  };

  try {
    while (isOutputGenerationCurrent(sessionId, generation)) {
      outputDrainStartedAt ??= performance.now();
      const item = dequeueOutputFrame(sessionId);
      if (!item) {
        break;
      }

      const processedFrame = processOneFrame(item);
      const delivery = processedFrame instanceof Promise ? await processedFrame : processedFrame;
      if (delivery) {
        if (!canAppendTerminalWriteBatch(writeBatch, delivery)) {
          const parseBarrier = flushWriteBatch();
          if (parseBarrier) {
            await parseBarrier;
          }
        }
        writeBatch = appendTerminalWriteBatch(writeBatch, delivery);
        if (writeBatch.bytes >= MAX_TERMINAL_WRITE_BATCH_BYTES) {
          const parseBarrier = flushWriteBatch();
          if (parseBarrier) {
            await parseBarrier;
          }
        }
      }

      if (!isOutputGenerationCurrent(sessionId, generation)) {
        break;
      }

      // Heavy output must periodically yield so keyboard interrupts like Ctrl+C
      // can be processed promptly instead of waiting behind a long browser-side drain.
      if (performance.now() - outputDrainStartedAt >= OUTPUT_DRAIN_BUDGET_MS) {
        const parseBarrier = flushWriteBatch();
        if (parseBarrier) {
          await parseBarrier;
        }
        await yieldOutputDrains();
      }
    }
  } finally {
    const parseBarrier = flushWriteBatch();
    if (parseBarrier) {
      await parseBarrier;
    }
    queue.processing = false;

    // If new frames landed after the current drain finished, restart the same
    // per-session worker. We keep sequencing at the session boundary so async
    // decompression and timed yields cannot reorder a terminal's output.
    if (isOutputGenerationCurrent(sessionId, generation) && getPendingFrameCount(queue) > 0) {
      void processSessionOutputQueue(sessionId, generation);
    } else if (sessionOutputQueues.get(sessionId) === queue && getPendingFrameCount(queue) === 0) {
      sessionOutputQueues.delete(sessionId);
    }
  }
}

function deliverTerminalWriteBatch(
  batch: TerminalWriteBatch,
  generation: number,
): Promise<void> | null {
  if (!isOutputGenerationCurrent(batch.sessionId, generation)) return null;
  const debt = getTerminalParseDebt(batch.state);
  if (debt.bytes + batch.bytes > MAX_XTERM_UNPARSED_BYTES) {
    return waitForTerminalParser(batch, generation, MAX_XTERM_UNPARSED_BYTES - batch.bytes).then(
      () => deliverTerminalWriteBatch(batch, generation) ?? undefined,
    );
  }
  const data = combineTerminalWriteChunks(batch.chunks, batch.bytes);
  writeToTerminal(
    batch.sessionId,
    batch.state,
    batch.sequenceEnd,
    batch.cols,
    batch.rows,
    data,
    generation,
  );
  return debt.bytes >= MAX_XTERM_UNPARSED_BYTES
    ? waitForTerminalParser(batch, generation, MAX_XTERM_UNPARSED_BYTES - 1)
    : null;
}

function waitForTerminalParser(
  batch: TerminalWriteBatch,
  generation: number,
  limit: number,
): Promise<void> {
  const debt = getTerminalParseDebt(batch.state);
  return new Promise((resolve) => {
    let completed = false;
    const finish = (): void => {
      if (completed) return;
      completed = true;
      window.clearTimeout(timeout);
      debt.listeners.delete(check);
      const waits = terminalParseWaits.get(batch.sessionId);
      waits?.delete(finish);
      if (waits?.size === 0) terminalParseWaits.delete(batch.sessionId);
      resolve();
    };
    const check = (): void => {
      if (debt.bytes <= limit || !isOutputGenerationCurrent(batch.sessionId, generation)) finish();
    };
    const timeout = window.setTimeout(() => {
      if (isOutputGenerationCurrent(batch.sessionId, generation)) {
        log.warn(
          () =>
            `xterm parser stalled for ${batch.sessionId}; replacing parser, not releasing byte credit`,
        );
        clearQueuedOutput(batch.sessionId);
        if (terminalParseStallHandler) terminalParseStallHandler(batch.sessionId, batch.state);
        else restartStalledSessionRecovery(batch.sessionId, 'xterm_parse_stalled');
      }
      finish();
    }, XTERM_PARSE_BARRIER_TIMEOUT_MS);
    debt.listeners.add(check);
    let waits = terminalParseWaits.get(batch.sessionId);
    if (!waits) {
      waits = new Set();
      terminalParseWaits.set(batch.sessionId, waits);
    }
    waits.add(finish);
    check();
  });
}

/**
 * Process a single frame - decompress if needed, then write to terminal.
 */
function bufferPendingFrame(
  sessionId: string,
  sequenceEnd: bigint,
  cols: number,
  rows: number,
  data: Uint8Array,
): void {
  if (data.length <= 0) {
    return;
  }

  const bufferedPayload = new Uint8Array(12 + data.length);
  const view = new DataView(bufferedPayload.buffer);
  view.setBigUint64(0, sequenceEnd, true);
  bufferedPayload[8] = cols & 0xff;
  bufferedPayload[9] = (cols >> 8) & 0xff;
  bufferedPayload[10] = rows & 0xff;
  bufferedPayload[11] = (rows >> 8) & 0xff;
  bufferedPayload.set(data, 12);

  let frames = pendingOutputFrames.get(sessionId);
  if (!frames) {
    frames = [];
    pendingOutputFrames.set(sessionId, frames);
  }
  const lastFrame = frames[frames.length - 1];
  if (lastFrame) {
    const mergedPayload = tryMergeOutputPayloads(lastFrame, bufferedPayload);
    if (mergedPayload) {
      frames[frames.length - 1] = mergedPayload;
      return;
    }
  }
  if (frames.length >= MAX_PENDING_FRAMES_PER_SESSION) {
    log.warn(() => `Pending frames overflow for ${sessionId}, requesting buffer refresh`);
    sessionsNeedingResync.add(sessionId);
    pendingOutputFrames.delete(sessionId);
    const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
    snapshot.dataLossCount += 1;
    snapshot.lastDataLossReason = 'browser_pending_overflow';
    requestSessionRecovery(sessionId, 'browser_pending_output_overflow');
    return;
  }

  frames.push(bufferedPayload);
}

function processOneFrame(
  item: OutputFrameItem,
): TerminalOutputDelivery | null | Promise<TerminalOutputDelivery | null> {
  const recoveryReady = activeSessionRecoveries.get(item.sessionId)?.ready;
  return recoveryReady
    ? recoveryReady.then(() => processOneFrameAfterRecoveryBarrier(item))
    : processOneFrameAfterRecoveryBarrier(item);
}

function processOneFrameAfterRecoveryBarrier(
  item: OutputFrameItem,
): TerminalOutputDelivery | null | Promise<TerminalOutputDelivery | null> {
  try {
    if (item.compressed) {
      return processCompressedFrame(item);
    }

    const frame = parseOutputFrame(item.payload);
    return processParsedOutputFrame(item, frame.sequenceEnd, frame.cols, frame.rows, frame.data);
  } catch (e) {
    log.error(() => `Failed to process frame: ${String(e)}`);
    return null;
  }
}

async function processCompressedFrame(
  item: OutputFrameItem,
): Promise<TerminalOutputDelivery | null> {
  try {
    const frame = await parseCompressedOutputFrame(item.payload);
    return processParsedOutputFrame(item, frame.sequenceEnd, frame.cols, frame.rows, frame.data);
  } catch (e) {
    log.error(() => `Failed to process frame: ${String(e)}`);
    return null;
  }
}

function processParsedOutputFrame(
  item: OutputFrameItem,
  sequenceEnd: bigint,
  cols: number,
  rows: number,
  data: Uint8Array,
): TerminalOutputDelivery | null {
  // A recovery or reconnect can retire this frame while decompression or an
  // xterm preparation barrier is awaited. Retired work must not move cursors.
  if (!isOutputGenerationCurrent(item.sessionId, item.generation)) {
    return null;
  }
  try {
    const snapshot = getOrCreateBrowserTransportSnapshot(item.sessionId);
    const sequence = classifyTerminalFrameSequence(data.length, sequenceEnd, snapshot.receivedSeq);
    if (sequence.kind === 'gap') {
      log.warn(
        () =>
          `Forward sequence gap for ${item.sessionId}: expected ${snapshot.receivedSeq.toString()}, got ${sequence.sequenceStart.toString()}`,
      );
      snapshot.dataLossCount += 1;
      snapshot.recoveryGapCount += 1;
      snapshot.lastDataLossReason = 'browser_forward_sequence_gap';
      $dataLossDetected.set({
        sessionId: item.sessionId,
        timestamp: Date.now(),
        reason: 'browser_forward_sequence_gap',
      });
      sessionsNeedingResync.add(item.sessionId);
      pendingOutputFrames.delete(item.sessionId);
      clearQueuedOutput(item.sessionId);
      if (activeSessionRecoveries.has(item.sessionId)) {
        // A gap inside an ordered snapshot means this socket can no longer prove
        // its transaction boundary. Reconnect is safer than waiting on an end
        // cursor that the cleared queue can never reach.
        muxWs?.close(4400, 'sequence gap during recovery');
        return null;
      }
      requestSessionRecovery(item.sessionId, 'browser_forward_sequence_gap');
      return null;
    }

    const trimmedData = trimFrameToUnseenSuffix(data, sequenceEnd, snapshot.receivedSeq);
    snapshot.receivedSeq = maxSequence(snapshot.receivedSeq, sequenceEnd);
    tryCompleteSessionRecovery(item.sessionId);

    const state = sessionTerminals.get(item.sessionId);

    if (state && state.opened) {
      if (trimmedData.length > 0) {
        return {
          sessionId: item.sessionId,
          state,
          sequenceEnd,
          cols,
          rows,
          data: trimmedData,
        };
      }
    } else if (trimmedData.length > 0) {
      bufferPendingFrame(item.sessionId, sequenceEnd, cols, rows, trimmedData);
    }

    return null;
  } catch (e) {
    log.error(() => `Failed to process frame: ${String(e)}`);
    return null;
  }
}

// Track bracketed paste mode per session
const bracketedPasteState = new Map<string, boolean>();

/** Check if session has bracketed paste mode enabled */
export function isBracketedPasteEnabled(sessionId: string): boolean {
  return bracketedPasteState.get(sessionId) ?? false;
}

export function reconcileSynchronizedOutputCursor(sessionId: string): void {
  const state = sessionTerminals.get(sessionId);
  if (!state?.opened) {
    return;
  }

  // Codex and similar TUIs wrap redraws in DEC synchronized output. xterm buffers row
  // paints for that mode, but the visible cursor can still appear to jump around unless we
  // suppress it until the synchronized update completes.
  reconcileSynchronizedOutputCursorState(state);
}

/**
 * Write data to terminal, resizing if dimensions changed.
 */
function writeTerminalData(
  sessionId: string,
  state: TerminalState,
  sequenceEnd: bigint,
  data: Uint8Array,
  generation: number,
  onParsed?: () => void,
): void {
  // xterm preserves write order internally. Its callback acknowledges parsing
  // (not pixel presentation) and releases the shared parser byte budget.
  const debt = getTerminalParseDebt(state);
  debt.bytes += data.length;
  let released = false;
  const release = (): void => {
    if (released) return;
    released = true;
    debt.bytes -= data.length;
    debt.listeners.forEach((check) => {
      check();
    });
  };
  try {
    for (
      let offset = 0;
      offset + MAX_XTERM_WRITE_BYTES < data.length;
      offset += MAX_XTERM_WRITE_BYTES
    ) {
      state.terminal.write(data.subarray(offset, offset + MAX_XTERM_WRITE_BYTES));
    }
    const finalOffset =
      data.length > 0
        ? Math.floor((data.length - 1) / MAX_XTERM_WRITE_BYTES) * MAX_XTERM_WRITE_BYTES
        : 0;
    state.terminal.write(data.subarray(finalOffset), () => {
      release();
      if (!isOutputGenerationCurrent(sessionId, generation)) {
        onParsed?.();
        return;
      }

      const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
      snapshot.renderedSeq = maxSequence(snapshot.renderedSeq, sequenceEnd);
      tryCompleteSessionRecovery(sessionId);
      measureCompletedOutputRtt(sessionId);
      recordInputTraceOutputParsed(sessionId, sequenceEnd);
      onParsed?.();
    });
  } catch (error) {
    release();
    throw error;
  }
  const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
  snapshot.submittedSeq = maxSequence(snapshot.submittedSeq, sequenceEnd);
}

function processTerminalOutputCursorState(
  state: TerminalState,
  sessionId: string,
  data: Uint8Array,
): {
  data: Uint8Array;
} & ReturnType<typeof processCursorVisibilityControls> {
  scanBracketedPaste(data, sessionId);

  const shouldHideCursor = shouldHideCursorForOutput(state, data);
  const cursorVisibility = processCursorVisibilityControls(
    data,
    shouldHideCursor || state.burstCursorHidden === true,
  );
  if (cursorVisibility.remoteCursorVisible !== null) {
    state.remoteCursorVisible = cursorVisibility.remoteCursorVisible;
  }
  if (shouldHideCursor) {
    hideBurstCursor(state);
  }
  if (data.length > 0) {
    scheduleBurstCursorShow(state);
  }
  return cursorVisibility;
}

function applyTerminalResizeIfNeeded(
  sessionId: string,
  state: TerminalState,
  cols: number,
  rows: number,
): void {
  ({ cols, rows } = getTerminalSizeDimensions(sessionId, cols, rows));
  if (!(cols > 0 && rows > 0 && cols <= 500 && rows <= 500 && state.opened)) {
    return;
  }

  state.serverCols = cols;
  state.serverRows = rows;
  const currentCols = state.terminal.cols;
  const currentRows = state.terminal.rows;
  if (currentCols === cols && currentRows === rows) {
    return;
  }

  try {
    state.terminal.resize(cols, rows);
    state.serverCols = cols;
    state.serverRows = rows;
    applyTerminalScaling(sessionId, state);
  } catch (e: unknown) {
    const message = e instanceof Error ? e.message : String(e);
    log.warn(() => `Terminal resize deferred: ${message}`);
  }
}

function writeOutputDataWithPathScan(
  sessionId: string,
  state: TerminalState,
  sequenceEnd: bigint,
  data: Uint8Array,
  generation: number,
  onParsed?: () => void,
): void {
  if (data.length === 0) {
    // Locally filtered cursor controls still consumed protocol bytes. An empty
    // write acknowledges them after preceding xterm writes, so reconnect never
    // waits for a raw sequence cursor that the parser cannot otherwise reach.
    writeTerminalData(sessionId, state, sequenceEnd, data, generation, onParsed);
    return;
  }

  writeTerminalData(sessionId, state, sequenceEnd, data, generation, () => {
    onParsed?.();
    if (sessionId === $activeSessionId.get()) {
      void yieldToMain().then(() => {
        if (
          isOutputGenerationCurrent(sessionId, generation) &&
          sessionId === $activeSessionId.get()
        ) {
          scanOutputForPaths(sessionId, data);
        }
      });
    }
  });
}

function writeToTerminal(
  sessionId: string,
  state: TerminalState,
  sequenceEnd: bigint,
  cols: number,
  rows: number,
  data: Uint8Array,
  generation: number,
  onParsed?: () => void,
): void {
  if (!isOutputGenerationCurrent(sessionId, generation)) {
    onParsed?.();
    return;
  }
  const cursorVisibility = processTerminalOutputCursorState(state, sessionId, data);
  if (observeTerminalOutputGrid(sessionId, cols, rows)) {
    // Without a confirmation the control state applies again.
    globalThis.setTimeout(() => {
      if (sessionTerminals.get(sessionId) === state) {
        applyTerminalResizeIfNeeded(sessionId, state, cols, rows);
      }
    }, OUTPUT_GRID_CONFIRMATION_MS);
  }
  applyTerminalResizeIfNeeded(sessionId, state, cols, rows);
  writeOutputDataWithPathScan(
    sessionId,
    state,
    sequenceEnd,
    cursorVisibility.data,
    generation,
    onParsed,
  );
}

export function applyOutputFrameToTerminal(
  sessionId: string,
  state: TerminalState,
  sequenceEnd: bigint,
  cols: number,
  rows: number,
  data: Uint8Array,
): void {
  writeToTerminal(sessionId, state, sequenceEnd, cols, rows, data, getOutputGeneration(sessionId));
}

function handleMuxInitFrame(type: number, data: Uint8Array): boolean {
  if (type !== 0xff) {
    return false;
  }

  if (data.length >= MUX_HEADER_SIZE + 2) {
    const dv = new DataView(data.buffer, data.byteOffset, data.byteLength);
    const serverVersion = dv.getUint16(MUX_HEADER_SIZE, true);
    inputProtocolVersion = serverVersion;
    setServerProtocolVersion(serverVersion);
    log.info(
      () => `Server protocol version: ${serverVersion}, client version: ${MUX_PROTOCOL_VERSION}`,
    );

    if (serverVersion < MUX_MIN_COMPATIBLE_VERSION) {
      log.error(
        () =>
          `Server protocol version ${serverVersion} is below minimum ${MUX_MIN_COMPATIBLE_VERSION}`,
      );
    } else if (serverVersion > MUX_PROTOCOL_VERSION) {
      log.warn(
        () => `Server uses newer protocol (v${serverVersion}), client is v${MUX_PROTOCOL_VERSION}`,
      );
    }
  }

  inputChannelReady = true;
  flushPendingInput();
  return true;
}

function handleMuxSyncCompleteFrame(type: number): boolean {
  if (type !== MUX_TYPE_SYNC_COMPLETE) {
    return false;
  }

  syncCompletePending = true;
  finishInitialSyncWhenRecoveriesAreParsed();
  return true;
}

function finishInitialSyncWhenRecoveriesAreParsed(): void {
  if (!syncCompletePending || activeSessionRecoveries.size > 0) {
    return;
  }

  syncCompletePending = false;
  $muxWsConnected.set(true);
  if (syncCompleteTimeout !== null) {
    clearTimeout(syncCompleteTimeout);
    syncCompleteTimeout = null;
  }
  setBellNotificationsSuppressed(false);
}

function handleMuxRecoveryBeginFrame(
  type: number,
  sessionId: string,
  payload: Uint8Array,
): boolean {
  if (type !== MUX_TYPE_RECOVERY_BEGIN) {
    return false;
  }
  if (payload.length < 22) {
    log.warn(() => `Ignoring malformed recovery-begin frame for ${sessionId}`);
    return true;
  }

  const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  const generation = view.getUint32(0, true);
  const resetTerminal = view.getUint8(4) !== 0;
  const reasonCode = view.getUint8(5);
  const sequenceStart = view.getBigUint64(6, true);
  const sourceSequenceEndExclusive = view.getBigUint64(14, true);
  const alternateScreenMode = payload.length >= 24 ? view.getUint16(22, true) : 0;
  const inputModes = payload.length >= 26 ? view.getUint16(24, true) : 0;

  // Invalidate only this session. Async decompression and xterm callbacks from
  // other terminals must remain live while this transaction re-establishes one cursor.
  clearQueuedOutput(sessionId);
  discardSessionRecovery(sessionId);
  clearRecoveryRequestTimer(sessionId);
  pendingOutputFrames.delete(sessionId);
  pendingTerminalReplayModes.delete(sessionId);
  sessionsNeedingResync.delete(sessionId);
  clearBracketedPasteScanState(sessionId);
  bracketedPasteState.delete(sessionId);

  if ((inputModes & 0x8000) !== 0) {
    bracketedPasteState.set(sessionId, (inputModes & (1 << 7)) !== 0);
  }

  const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
  snapshot.lastReplayReason = resolveMuxDataLossReason(reasonCode);
  let releaseRecoveryBarrier: () => void = () => {};
  const recoveryReady = new Promise<void>((resolve) => {
    releaseRecoveryBarrier = resolve;
  });
  const recovery: ActiveSessionRecovery = {
    generation,
    sourceSequenceEndExclusive,
    endReceived: false,
    replayBytes: 0,
    resetTerminal,
    prepared: false,
    ready: recoveryReady,
    releaseBarrier: releaseRecoveryBarrier,
    parseWatchdog: null,
  };
  activeSessionRecoveries.set(sessionId, recovery);

  const prepareRecovery = (): void => {
    if (activeSessionRecoveries.get(sessionId) !== recovery) {
      releaseRecoveryBarrier();
      return;
    }

    const finishPreparation = (): void => {
      if (activeSessionRecoveries.get(sessionId) !== recovery) {
        releaseRecoveryBarrier();
        return;
      }
      snapshot.receivedSeq = sequenceStart;
      snapshot.submittedSeq = sequenceStart;
      snapshot.renderedSeq = sequenceStart;
      recovery.prepared = true;
      recovery.ready = null;
      releaseRecoveryBarrier();
      tryCompleteSessionRecovery(sessionId);
    };

    if (resetTerminal) {
      const terminalState = sessionTerminals.get(sessionId);
      if (terminalState?.opened) {
        // Missing terminal bytes may end inside UTF-8 or ANSI state. reset() is the
        // only operation that repairs parser state; clear() only erases the viewport.
        terminalState.terminal.reset();
        const replayPrefix = createTerminalReplayPrefix(alternateScreenMode, inputModes);
        if (replayPrefix !== null) {
          try {
            terminalState.terminal.write(replayPrefix, finishPreparation);
            return;
          } catch {
            // Fall through and release the barrier so recovery can continue.
          }
        }
      } else if (createTerminalReplayPrefix(alternateScreenMode, inputModes) !== null) {
        pendingTerminalReplayModes.set(sessionId, { alternateScreenMode, inputModes });
      }
    }

    finishPreparation();
  };

  const state = sessionTerminals.get(sessionId);
  const bypassPreparationBarrier = recoveryPreparationBarrierBypasses.delete(sessionId);
  if (state?.opened && !bypassPreparationBarrier) {
    // xterm owns writes once terminal.write returns. This empty write waits for
    // that internal queue before reset/replay without serializing normal output.
    try {
      state.terminal.write('', prepareRecovery);
    } catch {
      prepareRecovery();
    }
  } else {
    prepareRecovery();
  }
  return true;
}

function handleMuxRecoveryEndFrame(type: number, sessionId: string, payload: Uint8Array): boolean {
  if (type !== MUX_TYPE_RECOVERY_END) {
    return false;
  }
  if (payload.length < 16) {
    log.warn(() => `Ignoring malformed recovery-end frame for ${sessionId}`);
    return true;
  }

  const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  const generation = view.getUint32(0, true);
  const recovery = activeSessionRecoveries.get(sessionId);
  if (!recovery || recovery.generation !== generation) {
    return true;
  }

  recovery.sourceSequenceEndExclusive = view.getBigUint64(4, true);
  recovery.replayBytes = Math.max(0, view.getInt32(12, true));
  recovery.endReceived = true;
  watchSessionRecoveryParser(sessionId, recovery);
  tryCompleteSessionRecovery(sessionId);
  return true;
}

function watchSessionRecoveryParser(sessionId: string, recovery: ActiveSessionRecovery): void {
  if (recovery.parseWatchdog !== null) clearTimeout(recovery.parseWatchdog);
  const parsedAtStart = browserTransportSnapshots.get(sessionId)?.renderedSeq;
  recovery.parseWatchdog = setTimeout(() => {
    recovery.parseWatchdog = null;
    if (activeSessionRecoveries.get(sessionId) !== recovery) return;
    const state = sessionTerminals.get(sessionId);
    if (!state?.opened) return;
    if (
      document.visibilityState === 'hidden' ||
      browserTransportSnapshots.get(sessionId)?.renderedSeq !== parsedAtStart
    ) {
      watchSessionRecoveryParser(sessionId, recovery);
      return;
    }
    log.warn(() => `Recovery parser stalled for ${sessionId}; replacing its terminal`);
    clearQueuedOutput(sessionId);
    discardSessionRecovery(sessionId);
    if (terminalParseStallHandler) terminalParseStallHandler(sessionId, state);
    else restartStalledSessionRecovery(sessionId, 'xterm_recovery_parse_stalled');
  }, XTERM_PARSE_BARRIER_TIMEOUT_MS);
}

function tryCompleteSessionRecovery(sessionId: string): void {
  const recovery = activeSessionRecoveries.get(sessionId);
  const snapshot = browserTransportSnapshots.get(sessionId);
  if (
    !recovery?.prepared ||
    !recovery.endReceived ||
    !snapshot ||
    snapshot.receivedSeq < recovery.sourceSequenceEndExclusive ||
    (sessionTerminals.get(sessionId)?.opened &&
      snapshot.renderedSeq < recovery.sourceSequenceEndExclusive)
  ) {
    return;
  }

  discardSessionRecovery(sessionId);
  clearRecoveryRequestInFlight(sessionId);
  sessionsNeedingResync.delete(sessionId);
  snapshot.recoveryCompleted += 1;
  snapshot.recoveryReplayBytes += recovery.replayBytes;
  snapshot.lastReplayBytes = recovery.replayBytes;
  if (recovery.resetTerminal) {
    snapshot.recoveryResetCount += 1;
  }
  runRecoveryFollowup(sessionId);
  finishInitialSyncWhenRecoveriesAreParsed();
}

function handleMuxResyncFrame(type: number, sessionId: string): boolean {
  if (type !== MUX_TYPE_RESYNC) {
    return false;
  }

  log.info(() =>
    sessionId
      ? `Resync: clearing terminal ${sessionId}`
      : 'Resync: clearing terminals for buffer refresh',
  );
  forEachLocalTerminal((state, localSessionId) => {
    if (sessionId && localSessionId !== sessionId) {
      return;
    }

    if (state.opened) {
      // A resync follows transport data loss. The byte hole may have poisoned
      // parser state (charset shifts, pending escape sequences), so only a full
      // reset guarantees the replay renders cleanly; clear() + SGR reset cannot
      // repair a stuck charset.
      state.terminal.reset();
    }
  });
  if (sessionId) {
    pendingOutputFrames.delete(sessionId);
    pendingTerminalReplayModes.delete(sessionId);
    sessionsNeedingResync.delete(sessionId);
    const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
    snapshot.receivedSeq = 0n;
    snapshot.submittedSeq = 0n;
    snapshot.renderedSeq = 0n;
    discardSessionRecovery(sessionId);
    clearRecoveryRequestInFlight(sessionId);
    recoveryFollowupCauses.delete(sessionId);
    clearBracketedPasteScanState(sessionId);
    bracketedPasteState.delete(sessionId);
    clearQueuedOutput(sessionId);
  } else {
    pendingOutputFrames.clear();
    pendingTerminalReplayModes.clear();
    sessionsNeedingResync.clear();
    browserTransportSnapshots.forEach((snapshot) => {
      snapshot.receivedSeq = 0n;
      snapshot.submittedSeq = 0n;
      snapshot.renderedSeq = 0n;
    });
    discardAllSessionRecoveries();
    clearAllRecoveryRequestsInFlight();
    recoveryFollowupCauses.clear();
    clearBracketedPasteScanState();
    bracketedPasteState.clear();
    clearQueuedOutput();
  }
  return true;
}

function handleMuxOutputFrame(type: number, sessionId: string, payload: Uint8Array): boolean {
  if (type !== MUX_TYPE_OUTPUT && type !== MUX_TYPE_COMPRESSED_OUTPUT) {
    return false;
  }

  armOutputRttMeasurement(sessionId);
  recordInputTraceOutputReceived(sessionId, payload);
  if (payload.length >= 4) {
    queueOutputFrame(sessionId, payload, type === MUX_TYPE_COMPRESSED_OUTPUT);
  }
  return true;
}

function handleMuxForegroundChangeFrame(
  type: number,
  sessionId: string,
  payload: Uint8Array,
): boolean {
  if (type !== MUX_TYPE_FOREGROUND_CHANGE) {
    return false;
  }

  try {
    const jsonStr = new TextDecoder().decode(payload);
    const changePayload = JSON.parse(jsonStr) as ForegroundChangePayload;
    handleForegroundChange(sessionId, changePayload);
  } catch (e) {
    log.error(() => `Failed to parse foreground change: ${String(e)}`);
  }

  return true;
}

function handleMuxPongFrame(type: number, payload: Uint8Array): boolean {
  if (type !== MUX_TYPE_PONG) {
    return false;
  }

  if (payload.length >= 9 && pongCallbacks.size > 0) {
    const pdv = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
    const pongMode = pdv.getUint8(0);
    const timestampBytes = payload.slice(1, 9);
    const timestamp = new DataView(timestampBytes.buffer).getFloat64(0, true);
    const rtt = performance.now() - timestamp;
    if (pongMode === 0 && payload.length >= 13) {
      lastFlushDelayMs = pdv.getUint16(9, true);
      lastServerIoRttMs = pdv.getUint16(11, true);
    }
    pongCallbacks.get(timestamp)?.(pongMode, rtt);
  }

  return true;
}

function handleMuxDataLossFrame(type: number, sessionId: string, payload: Uint8Array): boolean {
  if (type !== MUX_TYPE_DATA_LOSS) {
    return false;
  }

  const dataView = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  const droppedBytes = payload.length >= 5 ? dataView.getUint32(1, true) : 0;
  const missingSequenceStart = payload.length >= 21 ? dataView.getBigUint64(5, true) : null;
  const missingSequenceEndExclusive = payload.length >= 21 ? dataView.getBigUint64(13, true) : null;
  log.warn(
    () =>
      `Data loss: session ${sessionId} dropped ${droppedBytes} bytes` +
      (missingSequenceStart !== null && missingSequenceEndExclusive !== null
        ? ` (${missingSequenceStart.toString()}..${missingSequenceEndExclusive.toString()})`
        : '') +
      ', requesting cursor recovery',
  );
  const reasonCode = payload.length >= 1 ? dataView.getUint8(0) : 0;
  const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
  snapshot.dataLossCount += 1;
  snapshot.lastDataLossReason = resolveMuxDataLossReason(reasonCode);
  sessionsNeedingResync.add(sessionId);
  requestSessionRecovery(sessionId, snapshot.lastDataLossReason);
  return true;
}

function retireMuxConnectionState(): void {
  // Explicit socket replacement disables onclose. Both close paths must retire
  // transactions and invalidate async output before releasing their barriers.
  clearQueuedOutput();
  discardAllSessionRecoveries();
  clearAllRecoveryRequestsInFlight();
  recoveryFollowupCauses.clear();
  lastHintedSessionId = null;
  currentVisibilityActiveSessionId = null;
  syncCompletePending = false;
  if (syncCompleteTimeout !== null) {
    clearTimeout(syncCompleteTimeout);
    syncCompleteTimeout = null;
  }
  setBellNotificationsSuppressed(false);
  clearInputLatencyTraceInFlight();
}

/**
 * Connect to the mux WebSocket for terminal I/O.
 * Uses a binary protocol with 9-byte header.
 */
export function connectMuxWebSocket(): void {
  if (muxSuspendedForBrowserBackground) {
    return;
  }

  muxReconnect.cancel();
  closeWebSocket(muxWs, setMuxWs);
  retireMuxConnectionState();
  $muxWsConnected.set(false);

  const activeId = $activeSessionId.get();
  currentVisibilityActiveSessionId = activeId && !isHubSessionId(activeId) ? activeId : null;
  const query = new URLSearchParams();
  if (activeId) {
    query.set('activeSessionId', activeId);
  }
  if (currentVisibleSessionIds.length > 0) {
    query.set('visibleSessionIds', currentVisibleSessionIds.join(','));
  }
  if (currentBackgroundSessionIds.length > 0) {
    query.set('backgroundSessionIds', currentBackgroundSessionIds.join(','));
  }
  const resumeCursors = buildResumeCursorQueryValue(
    sessionTerminals,
    (sessionId) => browserTransportSnapshots.get(sessionId),
    isHubSessionId,
  );
  if (resumeCursors !== null) {
    query.set('resumeCursors', resumeCursors);
  }
  const replayRows = muxSessionRouting.isQuickResumeEnabled()
    ? muxSessionRouting.getReplayRows(activeId)
    : null;
  if (replayRows !== null) {
    query.set('replayRows', String(replayRows));
  }
  const wsPathBase = isSharedSessionRoute() ? '/ws/share/mux' : '/ws/mux';
  const wsPath = query.size > 0 ? `${wsPathBase}?${query.toString()}` : wsPathBase;
  const ws = new WebSocket(createWsUrl(wsPath));
  ws.binaryType = 'arraybuffer';
  setMuxWs(ws);

  ws.onopen = () => {
    if (muxWs !== ws) return;
    inputChannelReady = false;
    inputProtocolVersion = 1;
    muxReconnect.reset();
    syncCompletePending = false;

    // Suppress bell until server sends SyncComplete (10s safety timeout)
    setBellNotificationsSuppressed(true);
    if (syncCompleteTimeout !== null) clearTimeout(syncCompleteTimeout);
    syncCompleteTimeout = window.setTimeout(() => {
      if (muxWs !== ws || ws.readyState !== WebSocket.OPEN) return;
      syncCompletePending = false;
      $muxWsConnected.set(true);
      setBellNotificationsSuppressed(false);
      syncCompleteTimeout = null;
    }, 10000);

    // Detect reconnect: we've connected before AND have terminals to refresh
    const localTerminalCount = countLocalTerminals(sessionTerminals, isHubSessionId);
    const isReconnect = $muxHasConnected.get() && localTerminalCount > 0;

    $muxHasConnected.set(true);

    // On reconnect, check if server version changed (update applied) and reload
    if (isReconnect) {
      void checkVersionAndReload();
      log.info(() => `Reconnected - refreshing ${localTerminalCount} terminals`);
      pendingOutputFrames.clear();
      sessionsNeedingResync.clear();
      clearQueuedOutput();
      forEachLocalTerminal((_, sessionId) => {
        const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
        snapshot.lastReplayReason = 'reconnect_tail_replay';
        // Server pushes all buffers on connect via SendInitialBuffersAsync
      });

      // If state WS is connected, fetch fresh session list to ensure consistency
      // (state WS may have missed updates while mux was disconnected)
      if ($stateWsConnected.get() && !window.__tlbxConnectPreview) {
        void refreshSessionList();
      }
    } else {
      log.info(() => 'Connected (first connection)');
    }

    // Send active session hint so server knows which session to prioritize
    const activeSessionId = $activeSessionId.get();
    if (activeSessionId) {
      sendActiveSessionHint(activeSessionId);
    }
    sendVisibleSessionsHint(currentVisibleSessionIds);
    sendBackgroundSessionsHint(currentBackgroundSessionIds);
    // The active Link relay opens with the mux. Other visible split panes
    // may belong to a different peer and need their own resume request.
    resumeRevealedRemoteTerminals(currentVisibleSessionIds, activeSessionId, []);

    const queuedRefreshes = [...pendingBufferRefreshes.entries()];
    pendingBufferRefreshes.clear();
    queuedRefreshes.forEach(([sessionId, request]) => {
      requestBufferRefresh(sessionId, request.mode, request.recoveryCause);
    });

    // The init frame supplies the input capability before buffered bytes are sent.
  };

  ws.onmessage = (event) => {
    if (muxWs !== ws) return;
    if (!(event.data instanceof ArrayBuffer)) return;

    const data = new Uint8Array(event.data);
    if (data.length < MUX_HEADER_SIZE) return;

    const type = data[0];
    if (type === undefined) return;

    if (handleMuxInitFrame(type, data)) {
      return;
    }

    if (handleMuxSyncCompleteFrame(type)) {
      return;
    }

    const sessionId = decodeSessionId(data, 1);
    const payload = data.subarray(MUX_HEADER_SIZE); // zero-copy view

    if (handleMuxRecoveryBeginFrame(type, sessionId, payload)) {
      return;
    }
    if (handleMuxRecoveryEndFrame(type, sessionId, payload)) {
      return;
    }
    if (handleMuxResyncFrame(type, sessionId)) {
      return;
    }

    if (handleMuxOutputFrame(type, sessionId, payload)) return;
    if (handleMuxForegroundChangeFrame(type, sessionId, payload)) return;
    if (handleMuxPongFrame(type, payload)) return;
    if (handleMuxInputTraceResultFrame(type, sessionId, payload)) return;
    void handleMuxDataLossFrame(type, sessionId, payload);
  };

  ws.onclose = (event) => {
    if (muxWs !== ws) return;
    $muxWsConnected.set(false);
    retireMuxConnectionState();

    // Log close reason
    if (event.code === WS_CLOSE_SERVER_SHUTDOWN) {
      log.info(() => 'Server shutting down, will reconnect');
    } else if (event.code !== 1000 && event.code !== 1001) {
      log.warn(() => `WebSocket closed: code=${event.code}, reason=${event.reason || 'none'}`);
    }

    if (handleAuthenticatedWebSocketClose(event)) {
      return;
    }

    scheduleMuxReconnect();
  };

  ws.onerror = (e) => {
    if (muxWs !== ws) return;
    log.error(() => `WebSocket error: ${e.type}`);
  };
  muxReadiness.watch(
    ws,
    () => muxWs === ws,
    () => $muxWsConnected.get(),
    connectMuxWebSocket,
    // Let the existing five-second xterm parse-stall repair finish first.
    () => (activeSessionRecoveries.size > 0 ? 6000 : SOCKET_PROGRESS_TIMEOUT_MS),
  );
}

/**
 * Send a frame to the mux WebSocket with traffic tracking.
 */
function sendFrame(frame: Uint8Array<ArrayBuffer>): void {
  if (!muxWs || muxWs.readyState !== WebSocket.OPEN) return;
  muxWs.send(frame);
}

export function sendTerminalResponse(sessionId: string, data: string): void {
  if (isHubSessionId(sessionId)) {
    sendHubInput(sessionId, data, false);
    return;
  }
  sendFrame(
    createMuxInputFrame(MUX_HEADER_SIZE, 0x02, sessionId, data, encodeSessionId, textEncoder),
  );
}

export function sendInput(sessionId: string, data: string): void {
  resetMobileTerminalTextInput(sessionId);
  if (isHubSessionId(sessionId)) {
    sendHubInput(sessionId, data);
    return;
  }

  if (data.length > 0 && (!muxWs || muxWs.readyState !== WebSocket.OPEN || !inputChannelReady)) {
    requestSizeControlForCurrentInput(sessionId);
  }

  const inputAtMs = performance.now();
  const state = sessionTerminals.get(sessionId);
  if (state) {
    state.lastLocalInputAtMs = inputAtMs;
    showBurstCursor(state);
    scheduleBurstCursorShow(state);
  }

  if (printableInputCoalescer.enqueue(sessionId, data, inputAtMs)) {
    return;
  }

  sendInputNow(sessionId, data, inputAtMs);
}

function sendInputNow(sessionId: string, data: string, inputAtMs: number, replayed = false): void {
  if (!muxWs || muxWs.readyState !== WebSocket.OPEN || !inputChannelReady) {
    // Buffer input during disconnection (prevents lost keystrokes during reconnect)
    if (pendingInputQueue.length < 100) {
      pendingInputQueue.push({ sessionId, data });
    }
    return;
  }

  const shouldSendActiveHint = sessionId !== lastHintedSessionId;

  maybeSendInputTraceMarker(sessionId, inputAtMs, sendFrame, encodeSessionId);
  recordInputTimestamp(sessionId);

  sendFrame(
    createMuxInputFrame(
      MUX_HEADER_SIZE,
      replayed ? bufferedInputFrameType(inputProtocolVersion) : MUX_TYPE_INPUT,
      sessionId,
      data,
      encodeSessionId,
      textEncoder,
    ),
  );

  if (shouldSendActiveHint) {
    sendActiveSessionHint(sessionId);
    lastHintedSessionId = sessionId;
  }
}

function flushPendingInput(): void {
  // A suspended coalescer may still contain old bytes. Drain it into the replay
  // queue before making the transport live, rather than renewing size ownership.
  const ready = inputChannelReady;
  inputChannelReady = false;
  printableInputCoalescer.flushAll();
  inputChannelReady = ready;
  while (
    pendingInputQueue.length > 0 &&
    inputChannelReady &&
    muxWs?.readyState === WebSocket.OPEN
  ) {
    const item = pendingInputQueue.shift();
    if (!item) break;
    sendInputNow(item.sessionId, item.data, performance.now(), true);
  }
}

interface PendingTerminalResize {
  cols: number;
  rows: number;
  epoch: number;
}

interface TerminalResizeQueue {
  inFlight: boolean;
  pending: PendingTerminalResize | null;
}

const terminalResizeQueues = new Map<string, TerminalResizeQueue>();

export function sendResize(sessionId: string, cols: number, rows: number): void {
  const ownership = getTerminalSizeControl(sessionId);
  if (!ownership?.isOwner) {
    return;
  }

  let queue = terminalResizeQueues.get(sessionId);
  if (!queue) {
    queue = { inFlight: false, pending: null };
    terminalResizeQueues.set(sessionId, queue);
  }
  queue.pending = { cols, rows, epoch: ownership.epoch };
  if (!queue.inFlight) {
    void processTerminalResizeQueue(sessionId, queue);
  }
}

async function processTerminalResizeQueue(
  sessionId: string,
  queue: TerminalResizeQueue,
): Promise<void> {
  queue.inFlight = true;
  try {
    while (queue.pending) {
      const request = queue.pending;
      queue.pending = null;
      const ownership = getTerminalSizeControl(sessionId);
      if (!ownership?.isOwner) {
        break;
      }
      if (ownership.epoch !== request.epoch) continue;

      try {
        const result = await resizeTerminalWithControl(
          sessionId,
          request.cols,
          request.rows,
          ownership.epoch,
        );
        const state = sessionTerminals.get(sessionId);
        if (!state) continue;

        // A resize can have applied before a newer handoff but arrive afterwards.
        // Its acknowledgement must not overwrite the new owner's dimensions.
        const currentOwnership = getTerminalSizeControl(sessionId);
        if (!currentOwnership?.isOwner || currentOwnership.epoch !== ownership.epoch) continue;

        if (result.resizeApplied) {
          applyTerminalResizeIfNeeded(sessionId, state, result.cols, result.rows);
        }
        applyTerminalScaling(sessionId, state);
      } catch (error) {
        log.warn(() => `Terminal resize rejected: ${String(error)}`);
      }
    }
  } finally {
    queue.inFlight = false;
    if (queue.pending) {
      void processTerminalResizeQueue(sessionId, queue);
    } else {
      terminalResizeQueues.delete(sessionId);
    }
  }
}

/**
 * Request buffer refresh for a session via WebSocket.
 */
export function requestBufferRefresh(
  sessionId: string,
  mode: 'fullReplay' | 'quickResume' = 'fullReplay',
  recoveryCause = mode === 'quickResume' ? 'quick_resume' : 'manual_full_replay',
): void {
  if (isHubSessionId(sessionId)) {
    requestHubBufferRefresh(sessionId);
    return;
  }

  if (queueBufferRefreshUntilMuxOpens(sessionId, mode, recoveryCause)) {
    return;
  }

  const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
  if (recoveryRequestsInFlight.has(sessionId) || activeSessionRecoveries.has(sessionId)) {
    snapshot.recoveryCoalesced += 1;
    if (mode === 'fullReplay')
      recoveryFollowupCauses.set(sessionId, { mode, cause: recoveryCause });
    return;
  }
  snapshot.lastReplayReason =
    mode === 'quickResume' ? 'quick_resume_tail_replay' : 'buffer_refresh_tail_replay';
  recoveryRequestsInFlight.add(sessionId);
  armRecoveryRequestTimeout(sessionId);
  snapshot.recoveryRequested += 1;
  snapshot.lastRecoveryCause = recoveryCause;

  const replayRows = mode === 'quickResume' ? muxSessionRouting.getReplayRows(sessionId) : null;
  const resumeSequence =
    mode === 'quickResume' ? getResumeSequence(browserTransportSnapshots.get(sessionId)) : null;
  const frame = createBufferRequestFrame(
    MUX_HEADER_SIZE,
    MUX_TYPE_BUFFER_REQUEST,
    encodeSessionId,
    sessionId,
    mode === 'quickResume',
    replayRows,
    resumeSequence,
  );
  sendFrame(frame);
}

/**
 * Aborts a browser-local recovery whose xterm preparation callback never
 * completed, then starts one clean full replay for the affected session.
 */
export function restartStalledSessionRecovery(
  sessionId: string,
  recoveryCause: string,
  bypassPreparationBarrier = false,
): void {
  clearQueuedOutput(sessionId);
  pendingOutputFrames.delete(sessionId);
  pendingTerminalReplayModes.delete(sessionId);
  sessionsNeedingResync.delete(sessionId);
  discardSessionRecovery(sessionId);
  clearRecoveryRequestInFlight(sessionId);
  recoveryFollowupCauses.delete(sessionId);
  clearBracketedPasteScanState(sessionId);
  bracketedPasteState.delete(sessionId);
  recoveryPreparationBarrierBypasses.delete(sessionId);
  if (bypassPreparationBarrier) {
    // A freshly created xterm has no preceding writes or parser state to drain.
    // Skipping its empty-write callback avoids re-entering the exact barrier
    // whose failure caused the browser-local terminal recreation.
    recoveryPreparationBarrierBypasses.add(sessionId);
  }

  const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
  snapshot.receivedSeq = 0n;
  snapshot.submittedSeq = 0n;
  snapshot.renderedSeq = 0n;
  requestBufferRefresh(sessionId, 'fullReplay', recoveryCause);
}

function queueBufferRefreshUntilMuxOpens(
  sessionId: string,
  mode: 'fullReplay' | 'quickResume',
  recoveryCause: string,
): boolean {
  if (muxWs?.readyState === WebSocket.OPEN) {
    return false;
  }

  const pending = pendingBufferRefreshes.get(sessionId);
  pendingBufferRefreshes.set(sessionId, {
    mode: pending?.mode === 'fullReplay' || mode === 'fullReplay' ? 'fullReplay' : 'quickResume',
    recoveryCause: mode === 'fullReplay' || !pending ? recoveryCause : pending.recoveryCause,
  });
  return true;
}

function requestSessionRecovery(sessionId: string, cause: string): void {
  if (activeSessionRecoveries.has(sessionId) || recoveryRequestsInFlight.has(sessionId)) {
    const snapshot = getOrCreateBrowserTransportSnapshot(sessionId);
    snapshot.recoveryCoalesced += 1;
    if (recoveryFollowupCauses.get(sessionId)?.mode !== 'fullReplay')
      recoveryFollowupCauses.set(sessionId, { mode: 'quickResume', cause });
    return;
  }
  requestBufferRefresh(sessionId, 'quickResume', cause);
}

/**
 * Send active session hint to server for priority delivery.
 */
export function sendActiveSessionHint(sessionId: string | null): void {
  if (sessionId && isHubSessionId(sessionId)) {
    return;
  }

  if (!muxWs || muxWs.readyState !== WebSocket.OPEN) return;

  if (sessionId) {
    printableInputCoalescer.flush(sessionId);
  }

  const frame = new Uint8Array(MUX_HEADER_SIZE);
  frame[0] = MUX_TYPE_ACTIVE_HINT;
  if (sessionId) {
    encodeSessionId(frame, 1, sessionId);
  }
  sendFrame(frame);
  currentVisibilityActiveSessionId = sessionId;
}

export function sendVisibleSessionsHint(sessionIds: readonly string[]): void {
  sendSessionIdsHint(MUX_TYPE_VISIBLE_SESSIONS_HINT, sessionIds);
}

export function sendBackgroundSessionsHint(sessionIds: readonly string[]): void {
  sendSessionIdsHint(MUX_TYPE_BACKGROUND_SESSIONS_HINT, sessionIds);
}

function sendSessionIdsHint(type: number, sessionIds: readonly string[]): void {
  if (!muxWs || muxWs.readyState !== WebSocket.OPEN) return;

  const normalizedSessionIds = muxSessionRouting.normalizeSessionIds(sessionIds);
  const frame = new Uint8Array(MUX_HEADER_SIZE + normalizedSessionIds.length * 8);
  frame[0] = type;
  let offset = MUX_HEADER_SIZE;
  normalizedSessionIds.forEach((sessionId) => {
    encodeSessionId(frame, offset, sessionId);
    offset += 8;
  });
  sendFrame(frame);
}

function resumeRevealedRemoteTerminals(
  sessionIds: readonly string[],
  previousActive: string | null,
  previousVisible: readonly string[],
): void {
  for (const id of sessionIds) {
    if (id === previousActive || previousVisible.includes(id)) continue;
    const session = getSession(id);
    if (session?.originPeerNodeId && !session.appServerControlOnly) {
      // The peer may have reconnected while this pane was hidden. Its new
      // mux has no record of paused output, but this xterm still has a cursor.
      requestBufferRefresh(id, 'quickResume', 'remote_terminal_visible');
    }
  }
}

export function updateTerminalVisibility(
  activeSessionId: string | null,
  visibleSessionIds: readonly string[],
  backgroundSessionIds: readonly string[] = [],
): void {
  const normalizedActiveSessionId =
    activeSessionId && !isHubSessionId(activeSessionId) ? activeSessionId : null;
  const normalizedVisibleSessionIds = muxSessionRouting.normalizeSessionIds(visibleSessionIds);
  const normalizedBackgroundSessionIds =
    muxSessionRouting.normalizeSessionIds(backgroundSessionIds);
  const previousActive = currentVisibilityActiveSessionId;
  const previousVisible = currentVisibleSessionIds;
  const activeChanged =
    normalizedActiveSessionId !== null &&
    normalizedActiveSessionId !== currentVisibilityActiveSessionId;
  const visibleChanged = !sameSessionIds(currentVisibleSessionIds, normalizedVisibleSessionIds);
  const backgroundChanged = !sameSessionIds(
    currentBackgroundSessionIds,
    normalizedBackgroundSessionIds,
  );

  if (normalizedActiveSessionId === null) {
    currentVisibilityActiveSessionId = null;
  }
  currentVisibleSessionIds = normalizedVisibleSessionIds;
  currentBackgroundSessionIds = normalizedBackgroundSessionIds;

  if (muxWs && muxWs.readyState === WebSocket.OPEN) {
    if (activeChanged) sendActiveSessionHint(normalizedActiveSessionId);
    if (visibleChanged) sendVisibleSessionsHint(normalizedVisibleSessionIds);
    if (backgroundChanged) sendBackgroundSessionsHint(normalizedBackgroundSessionIds);
    if (activeChanged || visibleChanged) {
      const shown = new Set(normalizedVisibleSessionIds);
      if (normalizedActiveSessionId) shown.add(normalizedActiveSessionId);
      resumeRevealedRemoteTerminals([...shown], previousActive, previousVisible);
    }
  }
}

function sameSessionIds(left: readonly string[], right: readonly string[]): boolean {
  return (
    left.length === right.length && left.every((sessionId, index) => sessionId === right[index])
  );
}

/**
 * Stop terminal transport while the whole browser document is hidden.
 *
 * PTYs and agents remain live in mthost. Closing this browser-owned mux socket
 * prevents invisible xterm/WebGL parsing and painting from exhausting Chrome's
 * renderer or compositor. The reconnect carries exact per-session cursors, so
 * foreground recovery resumes transactionally without losing terminal bytes.
 */
export function suspendMuxForBrowserBackground(): void {
  if (muxSuspendedForBrowserBackground) {
    return;
  }

  muxSuspendedForBrowserBackground = true;
  muxReconnect.cancel();
  closeWebSocket(muxWs, setMuxWs);
  $muxWsConnected.set(false);
  retireMuxConnectionState();
}

export function recoverVisibleTerminalsAfterBrowserResume(
  activeSessionId: string | null,
  visibleSessionIds: readonly string[],
  options?: { forceReconnect?: boolean },
): void {
  const normalizedVisibleSessionIds = muxSessionRouting.normalizeSessionIds(visibleSessionIds);
  currentVisibleSessionIds = normalizedVisibleSessionIds;

  if (muxSuspendedForBrowserBackground || options?.forceReconnect) {
    muxSuspendedForBrowserBackground = false;
    connectMuxWebSocket();
    return;
  }

  if (!muxWs || muxWs.readyState !== WebSocket.OPEN) {
    connectMuxWebSocket();
    return;
  }

  sendVisibleSessionsHint(normalizedVisibleSessionIds);
  sendBackgroundSessionsHint(currentBackgroundSessionIds);
  sendActiveSessionHint(activeSessionId);
}

/**
 * Encode 8-character session ID into buffer at offset.
 */
export function encodeSessionId(buffer: Uint8Array, offset: number, sessionId: string): void {
  for (let i = 0; i < 8; i++) {
    buffer[offset + i] = i < sessionId.length ? sessionId.charCodeAt(i) : 0;
  }
}

/**
 * Decode 8-character session ID from buffer at offset.
 */
export function decodeSessionId(buffer: Uint8Array, offset: number): string {
  const chars: string[] = [];
  for (let i = 0; i < 8; i++) {
    const byte = buffer[offset + i];
    if (byte !== undefined && byte !== 0) {
      chars.push(String.fromCharCode(byte));
    }
  }
  return chars.join('');
}

/**
 * Schedule mux WebSocket reconnection.
 */
export function scheduleMuxReconnect(): void {
  muxReconnect.schedule(connectMuxWebSocket);
}

/**
 * Write output frame to terminal (used by manager.ts for replay).
 */
export function writeOutputFrame(
  sessionId: string,
  state: TerminalState,
  payload: Uint8Array,
): void {
  const frame = parseOutputFrame(payload);
  writeToTerminal(
    sessionId,
    state,
    frame.sequenceEnd,
    frame.cols,
    frame.rows,
    frame.data,
    getOutputGeneration(sessionId),
  );
}

export function resetMuxChannelRuntimeForTests(): void {
  if (syncCompleteTimeout !== null) {
    clearTimeout(syncCompleteTimeout);
    syncCompleteTimeout = null;
  }
  syncCompletePending = false;

  terminalParseStallHandler = null;
  outputDrainStartedAt = null;
  outputDrainYield = null;
  pongCallbacks.clear();
  lastOutputRtt = null;
  lastFlushDelayMs = null;
  lastServerIoRttMs = null;
  lastHintedSessionId = null;
  currentVisibilityActiveSessionId = null;
  currentVisibleSessionIds = [];
  currentBackgroundSessionIds = [];
  muxSuspendedForBrowserBackground = false;
  browserTransportSnapshots.clear();
  discardAllSessionRecoveries();
  clearAllRecoveryRequestsInFlight();
  recoveryFollowupCauses.clear();
  recoveryPreparationBarrierBypasses.clear();
  bracketedPasteState.clear();
  clearBracketedPasteScanState();
  outputRttListeners.clear();
  resetInputLatencyTraceRuntime(true);
  pendingInputQueue.length = 0;
  pendingYieldToMainResolves.length = 0;
  yieldToMainChannel?.port1.close();
  yieldToMainChannel?.port2.close();
  yieldToMainChannel = null;

  clearQueuedOutput();
  sessionOutputGenerations.clear();
  pendingOutputFrames.clear();
  pendingTerminalReplayModes.clear();
  sessionsNeedingResync.clear();
  pendingBufferRefreshes.clear();
  closeWebSocket(muxWs, setMuxWs);
}

/* eslint-enable max-lines */
