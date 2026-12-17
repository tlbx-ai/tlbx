/**
 * High-framerate live Device screen stream client (/ws/device-stream).
 *
 * Supports hardware-accelerated WebCodecs H.264 decoding (30-60 FPS on Android)
 * with automatic fallback to PNG/JPEG bitmap frames (Android emulators
 * & macOS iOS Simulators/iPhones).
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
}

interface DeviceStreamErrorMsg {
  type: 'error';
  message: string;
}

type StreamServerMessage = DeviceStreamMeta | DeviceStreamErrorMsg;

export interface DeviceVideoStreamCallbacks {
  canvas: HTMLCanvasElement;
  onFirstFrame: () => void;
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

function buildStreamUrl(serial: string, sessionId: string, forceFrames: boolean): string {
  const mode = forceFrames || !supportsWebCodecs() ? 'frames' : 'auto';
  const params = new URLSearchParams({ sessionId, serial, mode, fps: String(DEFAULT_TARGET_FPS) });
  return createWsUrl(`/ws/device-stream?${params.toString()}`);
}

export class DeviceVideoStream {
  private readonly callbacks: DeviceVideoStreamCallbacks;
  private readonly ctx: CanvasRenderingContext2D | null;
  private ws: WebSocket | null = null;
  private decoder: VideoDecoder | null = null;
  private sessionId = '';
  private activeSerial: string | null = null;
  private mode: 'h264' | 'frames' = 'frames';
  private touchWidth = 0;
  private touchHeight = 0;
  private forceFrames = false;
  private sawKeyframe = false;
  private hasRenderedFrame = false;
  private decodingBitmap = false;
  private nextBitmap: { payload: Uint8Array; mime: string } | null = null;
  private frameCounter = 0;
  private framesThisSecond = 0;
  private targetPaintIntervalMs = Math.round(1000 / DEFAULT_TARGET_FPS);
  private lastPaintAt = 0;
  private pendingFrame: VideoFrame | null = null;
  private paintTimer: ReturnType<typeof globalThis.setTimeout> | null = null;
  private fpsTimer: ReturnType<typeof globalThis.setInterval> | null = null;
  private reconnectTimer: ReturnType<typeof globalThis.setTimeout> | null = null;
  private stopped = true;

  public constructor(callbacks: DeviceVideoStreamCallbacks) {
    this.callbacks = callbacks;
    this.ctx = callbacks.canvas.getContext('2d');
  }

  public isActive(): boolean {
    return !this.stopped && this.ws !== null && this.ws.readyState === WebSocket.OPEN;
  }

  public getTouchDimensions(): { width: number; height: number } {
    const cw = this.callbacks.canvas.width;
    const ch = this.callbacks.canvas.height;
    if (this.touchWidth > 0 && this.touchHeight > 0) {
      // Full PNG frames have a 1:1 coordinate space. During a display
      // handoff the new metadata can arrive before the first matching image.
      if (this.mode === 'frames' && (cw !== this.touchWidth || ch !== this.touchHeight)) {
        return { width: 0, height: 0 };
      }
      if (cw > 0 && ch > 0) {
        const canvasLandscape = cw > ch;
        const touchLandscape = this.touchWidth > this.touchHeight;
        if (canvasLandscape !== touchLandscape) {
          return { width: this.touchHeight, height: this.touchWidth };
        }
      }
      return { width: this.touchWidth, height: this.touchHeight };
    }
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
    this.stop();
    this.stopped = false;
    this.activeSerial = serial;
    this.sessionId = sessionId;
    this.forceFrames = forceFrames;
    this.hasRenderedFrame = false;
    this.connect();
    this.startFpsTicker();
  }

  public stop(): void {
    this.stopped = true;
    this.touchWidth = 0;
    this.touchHeight = 0;
    this.clearTimers();
    this.closeSocket();
    this.closeDecoder();
    this.sawKeyframe = false;
    this.framesThisSecond = 0;
    this.callbacks.onBadge('');
  }

  private connect(): void {
    if (this.stopped || !this.activeSerial) return;
    this.closeSocket();
    this.closeDecoder();
    this.sawKeyframe = false;

    const url = buildStreamUrl(this.activeSerial, this.sessionId, this.forceFrames);
    const socket = new WebSocket(url);
    socket.binaryType = 'arraybuffer';
    this.ws = socket;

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
      this.ws = null;
      if (!this.stopped) {
        this.callbacks.onBadge('Reconnecting…');
        this.scheduleReconnect();
      }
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

    if (msg.type === 'error') {
      this.callbacks.onError(msg.message);
      return;
    }

    this.mode = msg.mode;
    if (msg.pose) this.callbacks.onPose(msg.pose);
    if (typeof msg.targetFps === 'number' && msg.targetFps > 0) {
      this.targetPaintIntervalMs = Math.max(33, Math.round(1000 / msg.targetFps));
    }
    if (msg.width > 0 && msg.height > 0) {
      this.touchWidth = msg.width;
      this.touchHeight = msg.height;
      this.callbacks.onDimensions(msg.width, msg.height);
    }
    if (msg.mode === 'h264' && msg.codec && supportsWebCodecs()) {
      this.configureH264Decoder(msg.codec);
    }
  }

  private configureH264Decoder(codec: string): void {
    this.closeDecoder();
    this.sawKeyframe = false;

    const decoder = new VideoDecoder({
      output: (frame: VideoFrame) => {
        if (this.decoder !== decoder) frame.close();
        else this.drawVideoFrame(frame);
      },
      error: () => {
        if (this.decoder === decoder) this.fallbackToFramesMode();
      },
    });

    try {
      decoder.configure({
        codec,
        optimizeForLatency: true,
      });
      this.decoder = decoder;
    } catch {
      try {
        decoder.close();
      } catch {
        // ignore close error
      }
      this.fallbackToFramesMode();
    }
  }

  private fallbackToFramesMode(): void {
    if (this.stopped || this.forceFrames) return;
    this.forceFrames = true;
    this.closeDecoder();
    this.connect();
  }

  private handleBinaryFrame(bytes: Uint8Array): void {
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
    if (isKey) this.sawKeyframe = true;

    try {
      const chunk = new EncodedVideoChunk({
        type: isKey ? 'key' : 'delta',
        timestamp: this.frameCounter++ * 33_333,
        data: payload,
      });
      this.decoder.decode(chunk);
    } catch {
      this.fallbackToFramesMode();
    }
  }

  private drawVideoFrame(frame: VideoFrame): void {
    const now = performance.now();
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

    // Coalesce high-rate H.264 frames to ~10 FPS canvas paints so hardware decoding stays
    // in sync without burning browser CPU, while always painting the final resting frame.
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

  private async decodeBitmapFrame(payload: Uint8Array, mime: string): Promise<void> {
    if (this.stopped) return;
    if (this.decodingBitmap) {
      // Identical frames are suppressed on the server. Keep the latest one,
      // otherwise a static cover screen may never be painted.
      this.nextBitmap = { payload, mime };
      return;
    }
    const socket = this.ws;
    this.decodingBitmap = true;
    try {
      const copy = new Uint8Array(payload.byteLength);
      copy.set(payload);
      const blob = new Blob([copy], { type: mime });
      const bitmap = await createImageBitmap(blob);
      try {
        if (socket !== this.ws) return;
        this.drawToCanvas(bitmap, bitmap.width, bitmap.height);
      } finally {
        bitmap.close();
      }
    } catch {
      // ignore transient corrupt frame
    } finally {
      if (socket === this.ws) {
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
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
      this.callbacks.onDimensions(width, height);
    } else if (!this.hasRenderedFrame) {
      this.callbacks.onDimensions(width, height);
    }
    this.ctx.drawImage(source, 0, 0, width, height);
    this.framesThisSecond++;
    if (!this.hasRenderedFrame) {
      this.hasRenderedFrame = true;
      this.callbacks.onFirstFrame();
    }
  }

  private startFpsTicker(): void {
    this.fpsTimer = globalThis.setInterval(() => {
      if (this.stopped) return;
      const fps = this.framesThisSecond;
      this.framesThisSecond = 0;
      if (this.hasRenderedFrame && this.isActive()) {
        const prefix = this.mode === 'h264' ? 'H.264' : 'Live';
        this.callbacks.onBadge(fps > 0 ? `${prefix} · ${fps} fps` : prefix);
      }
    }, 1000);
  }

  private scheduleReconnect(): void {
    if (this.reconnectTimer !== null) return;
    this.reconnectTimer = globalThis.setTimeout(() => {
      this.reconnectTimer = null;
      if (!this.stopped) this.connect();
    }, 1500);
  }

  private clearTimers(): void {
    this.clearPendingFrame();
    if (this.fpsTimer !== null) {
      globalThis.clearInterval(this.fpsTimer);
      this.fpsTimer = null;
    }
    if (this.reconnectTimer !== null) {
      globalThis.clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
  }

  private closeSocket(): void {
    this.nextBitmap = null;
    this.decodingBitmap = false;
    if (this.ws) {
      try {
        this.ws.close();
      } catch {
        // ignore close error
      }
      this.ws = null;
    }
  }

  private closeDecoder(): void {
    this.clearPendingFrame();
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
