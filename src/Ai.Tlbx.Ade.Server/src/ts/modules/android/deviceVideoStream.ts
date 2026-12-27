/**
 * High-framerate live Device screen stream client (/ws/device-stream).
 *
 * Android and USB iPhones use WebCodecs H.264 when available. JPEG and PNG
 * frames remain usable on clients without an H.264 decoder.
 */

import { createWsUrl } from '../../utils/websocket';

const FRAME_H264_KEY = 0x01;
const FRAME_H264_DELTA = 0x02;
const FRAME_PNG = 0x03;
const FRAME_JPEG = 0x04;

export interface SimulatorPose {
  angle?: number;
  preset?: string;
  orientation: string;
  display: 'inner' | 'outer';
  width: number;
  height: number;
}

export interface DeviceStreamMeta {
  type: 'meta';
  mode: 'h264' | 'frames';
  platform: 'android' | 'ios';
  width: number;
  height: number;
  codec: string | null;
  targetFps?: number;
  pose?: SimulatorPose;
  scaled?: boolean;
}

export interface DeviceControlState {
  type: 'control';
  supported: boolean;
  liveTouch?: boolean;
  message?: string;
}

interface VideoPermissionState {
  type: 'videoPermission';
  requestable: boolean;
}

interface DeviceStreamErrorMsg {
  type: 'error';
  message: string;
}

type StreamServerMessage =
  DeviceStreamMeta | DeviceStreamErrorMsg | DeviceControlState | VideoPermissionState;

export interface DeviceVideoStreamCallbacks {
  canvas: HTMLCanvasElement;
  onFirstFrame: () => void;
  onInterrupted: (reconnecting: boolean) => void;
  onControl: (state: DeviceControlState) => void;
  onVideoPermission: (requestable: boolean) => void;
  onDimensions: (width: number, height: number) => void;
  onPose: (pose: SimulatorPose) => void;
  onBadge: (label: string) => void;
  onError: (message: string) => void;
}

function supportsWebCodecs(): boolean {
  return (
    typeof globalThis.VideoDecoder === 'function' &&
    typeof globalThis.EncodedVideoChunk === 'function'
  );
}

const DEFAULT_TARGET_FPS = 10;
const IPHONE_TARGET_FPS = 24;

export function isPhysicalIphone(serial: string | null | undefined): boolean {
  return serial?.startsWith('ios-dev:') === true;
}

function buildStreamUrl(serial: string, sessionId: string, forceFrames: boolean): string {
  const mode = forceFrames || !supportsWebCodecs() ? 'frames' : 'auto';
  const fps = isPhysicalIphone(serial) ? IPHONE_TARGET_FPS : DEFAULT_TARGET_FPS;
  const params = new URLSearchParams({ sessionId, serial, mode, fps: String(fps) });
  return createWsUrl(`/ws/device-stream?${params.toString()}`);
}

/** Map the centered object-fit:contain video rectangle to native screenshot pixels. */
export function mapDevicePoint(
  target: HTMLCanvasElement | HTMLImageElement,
  clientX: number,
  clientY: number,
  touch?: { width: number; height: number },
): { x: number; y: number; height: number } | null {
  const image = target instanceof HTMLImageElement;
  const width = image ? target.naturalWidth : target.width;
  const height = image ? target.naturalHeight : target.height;
  const dims = image ? { width, height } : touch;
  if (!dims?.width || !dims.height || !width || !height) return null;

  const rect = target.getBoundingClientRect();
  const scale = Math.min(target.clientWidth / width, target.clientHeight / height);
  if (scale <= 0) return null;
  const relX = 0.5 + (clientX - rect.left - rect.width / 2) / (width * scale);
  const relY = 0.5 + (clientY - rect.top - rect.height / 2) / (height * scale);
  return {
    x: Math.max(0, Math.min(dims.width - 1, Math.floor(relX * dims.width))),
    y: Math.max(0, Math.min(dims.height - 1, Math.floor(relY * dims.height))),
    height: dims.height,
  };
}

export class DeviceVideoStream {
  private readonly callbacks: DeviceVideoStreamCallbacks;
  private readonly ctx: CanvasRenderingContext2D | null;
  private ws: WebSocket | null = null;
  private decoder: VideoDecoder | null = null;
  private codec: string | null = null;
  private sessionId = '';
  private activeSerial: string | null = null;
  private mode: 'h264' | 'frames' = 'frames';
  private touchWidth = 0;
  private touchHeight = 0;
  private scaled = false;
  private forceFrames = false;
  private sawKeyframe = false;
  private h264RecoveryCount = 0;
  private lastRecoveryAt = 0;
  private hasRenderedFrame = false;
  private decodingBitmap = false;
  private bitmapRevision = 0;
  private nextBitmap: { payload: Uint8Array<ArrayBuffer>; mime: string } | null = null;
  private lastTimestamp = 0;
  private framesThisSecond = 0;
  private targetPaintIntervalMs = Math.round(1000 / DEFAULT_TARGET_FPS);
  private lastPaintAt = 0;
  private pendingFrame: VideoFrame | null = null;
  private paintTimer: ReturnType<typeof globalThis.setTimeout> | null = null;
  private fpsTimer: ReturnType<typeof globalThis.setInterval> | null = null;
  private reconnectTimer: ReturnType<typeof globalThis.setTimeout> | null = null;
  private firstFrameTimer: ReturnType<typeof globalThis.setTimeout> | null = null;
  private reconnectAttempts = 0;
  private stopped = true;

  public constructor(callbacks: DeviceVideoStreamCallbacks) {
    this.callbacks = callbacks;
    this.ctx = callbacks.canvas.getContext('2d');
  }

  public isActive(): boolean {
    return !this.stopped && this.ws !== null && this.ws.readyState === WebSocket.OPEN;
  }

  public isReady(): boolean {
    return this.hasRenderedFrame && this.isActive();
  }

  public getTouchDimensions(): { width: number; height: number } {
    if (!this.isReady()) return { width: 0, height: 0 };
    const cw = this.callbacks.canvas.width;
    const ch = this.callbacks.canvas.height;
    const phone = isPhysicalIphone(this.activeSerial);
    if (this.touchWidth > 0 && this.touchHeight > 0) {
      // Full PNG frames have a 1:1 coordinate space. During a display
      // handoff the new metadata can arrive before the first matching image.
      if (
        this.mode === 'frames' &&
        !this.scaled &&
        (cw !== this.touchWidth || ch !== this.touchHeight)
      ) {
        return { width: 0, height: 0 };
      }
      const canvasLandscape = cw > ch;
      const touchLandscape = this.touchWidth > this.touchHeight;
      if (canvasLandscape !== touchLandscape) {
        if (phone) return { width: 0, height: 0 };
        return { width: this.touchHeight, height: this.touchWidth };
      }
      return { width: this.touchWidth, height: this.touchHeight };
    }
    if (phone && (this.mode === 'h264' || this.scaled)) return { width: 0, height: 0 };
    return { width: cw, height: ch };
  }

  public sendControl(payload: Record<string, unknown>): boolean {
    if (!this.isActive() || !this.ws) return false;
    try {
      this.ws.send(JSON.stringify(payload));
      return true;
    } catch {
      return false;
    }
  }

  public start(serial: string, sessionId: string, forceFrames = false): void {
    // Refreshing discovery must not restart a working video or keyboard session.
    if (
      this.activeSerial === serial &&
      this.sessionId === sessionId &&
      (this.reconnectTimer !== null || (this.ws && this.ws.readyState <= WebSocket.OPEN))
    )
      return;
    this.stop();
    this.stopped = false;
    this.activeSerial = serial;
    this.sessionId = sessionId;
    this.forceFrames = forceFrames;
    this.reconnectAttempts = 0;
    this.h264RecoveryCount = 0;
    this.lastRecoveryAt = 0;
    this.connect();
    this.startFpsTicker();
  }

  public stop(): void {
    this.stopped = true;
    this.clearTimers();
    this.closeSocket();
    this.callbacks.onBadge('');
  }

  private connect(): void {
    if (this.stopped || !this.activeSerial) return;

    const url = buildStreamUrl(this.activeSerial, this.sessionId, this.forceFrames);
    const socket = new WebSocket(url);
    socket.binaryType = 'arraybuffer';
    this.ws = socket;
    this.waitForFirstFrame();

    socket.onmessage = (event: MessageEvent) => {
      if (this.ws !== socket) return;
      if (typeof event.data === 'string') {
        this.handleTextMessage(event.data);
      } else if (event.data instanceof ArrayBuffer) {
        this.handleBinaryFrame(new Uint8Array(event.data));
      }
    };

    socket.onclose = () => {
      if (this.ws !== socket) return;
      this.scheduleReconnect();
    };

    socket.onerror = () => {
      // onclose handles reconnect
    };
  }

  private handleTextMessage(raw: string): void {
    let msg: StreamServerMessage;
    try {
      msg = JSON.parse(raw) as StreamServerMessage;
    } catch {
      return;
    }

    switch (msg.type) {
      case 'error':
        this.callbacks.onError(msg.message);
        break;
      case 'control':
        this.callbacks.onControl(msg);
        break;
      case 'videoPermission':
        this.callbacks.onVideoPermission(msg.requestable);
        break;
      case 'meta':
        this.updateMetadata(msg);
        break;
    }
  }

  private startsNewStream(msg: DeviceStreamMeta): boolean {
    // A replacement iPhone encoder can have the same size and codec. Its
    // first keyframe starts a new timeline, including for pending gestures.
    return (
      (isPhysicalIphone(this.activeSerial) && msg.mode === 'h264' && this.hasRenderedFrame) ||
      msg.mode !== this.mode ||
      msg.width !== this.touchWidth ||
      msg.height !== this.touchHeight
    );
  }

  private updateMetadata(msg: DeviceStreamMeta): void {
    if (this.startsNewStream(msg)) {
      const hadPicture = this.hasRenderedFrame;
      this.resetMedia();
      if (hadPicture) {
        this.callbacks.onInterrupted(false);
        this.waitForFirstFrame();
      }
    }
    this.mode = msg.mode;
    this.scaled = msg.scaled === true;
    if (msg.pose) this.callbacks.onPose(msg.pose);
    if (typeof msg.targetFps === 'number' && msg.targetFps > 0) {
      // The Mac already paces the encoder and drops before compression.
      // A second timer would delay the newest phone frame, especially in a background tab.
      this.targetPaintIntervalMs = isPhysicalIphone(this.activeSerial)
        ? 0
        : Math.max(33, Math.floor(1000 / msg.targetFps));
    }
    if (msg.width > 0 && msg.height > 0) {
      this.touchWidth = msg.width;
      this.touchHeight = msg.height;
    }
    if (msg.mode === 'h264' && msg.codec && supportsWebCodecs()) {
      this.configureH264Decoder(msg.codec);
    }
  }

  private configureH264Decoder(codec: string): void {
    if (this.codec === codec && this.decoder?.state === 'configured') return;
    this.closeDecoder();
    this.sawKeyframe = false;

    try {
      const decoder = new VideoDecoder({
        output: (frame: VideoFrame) => {
          if (this.decoder !== decoder) frame.close();
          else this.drawVideoFrame(frame);
        },
        error: () => {
          if (this.decoder === decoder) this.recoverH264Decoder();
        },
      });
      this.decoder = decoder;
      decoder.configure({
        codec,
        optimizeForLatency: true,
      });
      this.codec = codec;
    } catch {
      this.fallbackToFramesMode();
    }
  }

  private recoverH264Decoder(): void {
    if (this.stopped || this.forceFrames) return;
    if (!this.codec || !this.isActive() || this.h264RecoveryCount >= 3) {
      this.fallbackToFramesMode();
      return;
    }
    const codec = this.codec;
    this.h264RecoveryCount++;
    this.lastRecoveryAt = performance.now();
    this.closeDecoder();
    this.configureH264Decoder(codec);
    this.sendControl({ type: 'resync' });
  }

  private fallbackToFramesMode(): void {
    if (this.stopped || this.forceFrames) return;
    this.forceFrames = true;
    this.closeSocket();
    this.callbacks.onInterrupted(true);
    this.connect();
  }

  private handleBinaryFrame(bytes: Uint8Array<ArrayBuffer>): void {
    if (bytes.length < 2) return;
    const frameType = bytes[0];
    const payload = bytes.subarray(1);

    if (frameType === FRAME_H264_KEY || frameType === FRAME_H264_DELTA) {
      this.decodeH264Packet(frameType === FRAME_H264_KEY, payload);
      return;
    }

    if (frameType === FRAME_PNG || frameType === FRAME_JPEG) {
      const mime = frameType === FRAME_JPEG ? 'image/jpeg' : 'image/png';
      void this.decodeBitmapFrame(payload, mime);
    }
  }

  private decodeH264Packet(isKey: boolean, payload: Uint8Array): void {
    if (!this.decoder || this.decoder.state !== 'configured') return;
    if (!isKey && !this.sawKeyframe) return;
    if (!isKey && this.decoder.decodeQueueSize > 30) {
      this.recoverH264Decoder();
      return;
    }
    if (isKey) this.sawKeyframe = true;

    try {
      this.lastTimestamp = Math.max(this.lastTimestamp + 1, Math.round(performance.now() * 1000));
      const chunk = new EncodedVideoChunk({
        type: isKey ? 'key' : 'delta',
        timestamp: this.lastTimestamp,
        data: payload,
      });
      this.decoder.decode(chunk);
    } catch {
      this.recoverH264Decoder();
    }
  }

  private drawVideoFrame(frame: VideoFrame): void {
    // The full-resolution poster can still be decoding when video starts.
    if (this.decodingBitmap) this.discardBitmaps();
    const now = performance.now();
    if (this.h264RecoveryCount > 0 && now - this.lastRecoveryAt > 5000) {
      this.h264RecoveryCount = 0;
    }
    const elapsed = now - this.lastPaintAt;
    if (!this.hasRenderedFrame || elapsed >= this.targetPaintIntervalMs) {
      this.clearPendingFrame();
      this.lastPaintAt = now;
      try {
        this.drawToCanvas(frame, frame.displayWidth, frame.displayHeight);
      } finally {
        frame.close();
      }
      return;
    }

    // Always paint the last frame even if the device stops producing video when idle.
    if (this.pendingFrame) {
      this.pendingFrame.close();
    }
    this.pendingFrame = frame;
    if (this.paintTimer === null) {
      const waitMs = Math.max(1, Math.round(this.targetPaintIntervalMs - elapsed));
      this.paintTimer = globalThis.setTimeout(() => {
        this.paintTimer = null;
        const queued = this.pendingFrame;
        this.pendingFrame = null;
        if (!queued) return;
        this.lastPaintAt = performance.now();
        try {
          if (!this.stopped) {
            this.drawToCanvas(queued, queued.displayWidth, queued.displayHeight);
          }
        } finally {
          queued.close();
        }
      }, waitMs);
    }
  }

  private clearPendingFrame(): void {
    if (this.paintTimer !== null) {
      globalThis.clearTimeout(this.paintTimer);
      this.paintTimer = null;
    }
    if (this.pendingFrame) {
      try {
        this.pendingFrame.close();
      } catch {
        // ignore close error
      }
      this.pendingFrame = null;
    }
  }

  private async decodeBitmapFrame(payload: Uint8Array<ArrayBuffer>, mime: string): Promise<void> {
    if (this.stopped) return;
    if (this.decodingBitmap) {
      // Identical frames are suppressed on the server. Keep the latest one,
      // otherwise a static cover screen may never be painted.
      this.nextBitmap = { payload, mime };
      return;
    }
    const revision = this.bitmapRevision;
    this.decodingBitmap = true;
    try {
      const blob = new Blob([payload], { type: mime });
      const bitmap = await createImageBitmap(blob);
      try {
        if (revision !== this.bitmapRevision) return;
        this.drawToCanvas(bitmap, bitmap.width, bitmap.height);
      } finally {
        bitmap.close();
      }
    } catch {
      // ignore transient corrupt frame
    } finally {
      if (revision === this.bitmapRevision) {
        this.decodingBitmap = false;
        const next = this.nextBitmap;
        this.nextBitmap = null;
        if (next) void this.decodeBitmapFrame(next.payload, next.mime);
      }
    }
  }

  private drawToCanvas(source: CanvasImageSource, width: number, height: number): void {
    if (!this.ctx || width <= 0 || height <= 0) return;
    const canvas = this.callbacks.canvas;
    const resized = canvas.width !== width || canvas.height !== height;
    if (resized) {
      canvas.width = width;
      canvas.height = height;
    }
    this.ctx.drawImage(source, 0, 0, width, height);
    this.framesThisSecond++;
    if (resized || !this.hasRenderedFrame) {
      this.callbacks.onDimensions(width, height);
    }
    if (!this.hasRenderedFrame) {
      this.clearFrameDeadline();
      this.reconnectAttempts = 0;
      this.hasRenderedFrame = true;
      this.callbacks.onFirstFrame();
      this.callbacks.onBadge(this.mode === 'h264' ? 'H.264' : 'Live');
    }
  }

  private startFpsTicker(): void {
    let previous = performance.now();
    let lastBadge = '';
    this.fpsTimer = globalThis.setInterval(() => {
      if (this.stopped) return;
      if (typeof document !== 'undefined' && document.hidden) {
        this.framesThisSecond = 0;
        previous = performance.now();
        return;
      }
      const now = performance.now();
      const fps = Math.round((1000 * this.framesThisSecond) / Math.max(1, now - previous));
      previous = now;
      this.framesThisSecond = 0;
      if (this.hasRenderedFrame && this.isActive()) {
        const prefix = this.mode === 'h264' ? 'H.264' : 'Live';
        const nextBadge = fps > 0 ? `${prefix} · ${fps} fps` : prefix;
        if (nextBadge !== lastBadge) {
          lastBadge = nextBadge;
          this.callbacks.onBadge(nextBadge);
        }
      }
    }, 1000);
  }

  private scheduleReconnect(): void {
    if (this.stopped || this.reconnectTimer !== null) return;
    this.closeSocket();
    this.callbacks.onInterrupted(true);
    const delay = isPhysicalIphone(this.activeSerial)
      ? Math.min(3000, 150 * 2 ** this.reconnectAttempts++)
      : 1500;
    this.reconnectTimer = globalThis.setTimeout(() => {
      this.reconnectTimer = null;
      if (!this.stopped) this.connect();
    }, delay);
  }

  private waitForFirstFrame(): void {
    if (!isPhysicalIphone(this.activeSerial) && (this.forceFrames || !supportsWebCodecs())) return;
    this.clearFrameDeadline();
    const socket = this.ws;
    this.firstFrameTimer = globalThis.setTimeout(() => {
      if (this.ws !== socket || this.hasRenderedFrame) return;
      if (!this.forceFrames && supportsWebCodecs()) this.fallbackToFramesMode();
      else this.scheduleReconnect();
    }, 12_000);
  }

  private clearFrameDeadline(): void {
    if (this.firstFrameTimer !== null) {
      globalThis.clearTimeout(this.firstFrameTimer);
      this.firstFrameTimer = null;
    }
  }

  private clearTimers(): void {
    if (this.fpsTimer !== null) {
      globalThis.clearInterval(this.fpsTimer);
      this.fpsTimer = null;
    }
    if (this.reconnectTimer !== null) {
      globalThis.clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
  }

  private discardBitmaps(): void {
    this.bitmapRevision++;
    this.nextBitmap = null;
    this.decodingBitmap = false;
  }

  private resetMedia(): void {
    this.discardBitmaps();
    this.closeDecoder();
    this.sawKeyframe = false;
    this.hasRenderedFrame = false;
    this.framesThisSecond = 0;
    this.touchWidth = 0;
    this.touchHeight = 0;
    this.scaled = false;
  }

  private closeSocket(): void {
    this.clearFrameDeadline();
    this.resetMedia();
    this.mode = 'frames';
    if (this.ws) {
      const socket = this.ws;
      this.ws = null;
      try {
        socket.close();
      } catch {
        // ignore close error
      }
    }
  }

  private closeDecoder(): void {
    this.clearPendingFrame();
    this.codec = null;
    if (this.decoder) {
      try {
        if (this.decoder.state !== 'closed') {
          this.decoder.close();
        }
      } catch {
        // ignore close error
      }
      this.decoder = null;
    }
  }
}
