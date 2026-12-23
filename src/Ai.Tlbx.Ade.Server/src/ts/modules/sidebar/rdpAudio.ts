export interface RdpAudioWaveMessage {
  type: 'wave';
  sampleRate: number;
  channels: number;
  data: Uint8Array;
}

export interface RdpAudioVolumeMessage {
  type: 'volume';
  left: number;
  right: number;
}

export interface RdpAudioCloseMessage {
  type: 'close';
}

export type RdpAudioMessage = RdpAudioWaveMessage | RdpAudioVolumeMessage | RdpAudioCloseMessage;

export interface RdpAudioPlayer {
  handleMessage: (message: unknown) => void;
  isMuted: () => boolean;
  setMuted: (muted: boolean) => void;
  dispose: () => void;
}

const MAX_LEAD_SECONDS = 0.35;
const INITIAL_JITTER_SECONDS = 0.025;

/**
 * Converts a normalized logarithmic RDP protocol volume level [0..1]
 * into a linear Web Audio gain [0..1].
 */
export function protocolVolumeToGain(left: number, right: number): number {
  const clampedLeft = Number.isFinite(left) ? Math.max(0, Math.min(1, left)) : 1;
  const clampedRight = Number.isFinite(right) ? Math.max(0, Math.min(1, right)) : 1;
  const level = Math.max(clampedLeft, clampedRight);
  if (level <= 0.0001) return 0;
  if (level >= 0.9999) return 1;
  // Map [0..1] logarithmic level across a 40 dB perceptual range.
  return Math.pow(10, ((level - 1) * 40) / 20);
}

/**
 * Decodes interleaved 16-bit little-endian signed PCM into per-channel Float32Arrays [-1..1].
 */
export function decodePcm16LeToChannels(pcm: Uint8Array, channels: number): Float32Array[] {
  const channelCount = Math.max(1, Math.min(8, Math.floor(channels) || 1));
  const bytesPerFrame = channelCount * 2;
  const frameCount = Math.floor(pcm.byteLength / bytesPerFrame);
  const outputs: Float32Array[] = [];
  for (let ch = 0; ch < channelCount; ch++) {
    outputs.push(new Float32Array(frameCount));
  }
  if (frameCount === 0) return outputs;

  const view = new DataView(pcm.buffer, pcm.byteOffset, frameCount * bytesPerFrame);
  let byteOffset = 0;
  for (let frame = 0; frame < frameCount; frame++) {
    for (let ch = 0; ch < channelCount; ch++) {
      const channelBuffer = outputs[ch];
      if (channelBuffer) {
        channelBuffer[frame] = view.getInt16(byteOffset, true) / 32768;
      }
      byteOffset += 2;
    }
  }
  return outputs;
}

function isAudioMessage(value: unknown): value is RdpAudioMessage {
  return (
    typeof value === 'object' &&
    value !== null &&
    typeof (value as { type?: unknown }).type === 'string'
  );
}

function createAudioContext(sampleRate?: number): AudioContext | null {
  const win = window as unknown as {
    AudioContext?: typeof AudioContext;
    webkitAudioContext?: typeof AudioContext;
  };
  const AudioCtx = win.AudioContext ?? win.webkitAudioContext;
  if (!AudioCtx) return null;
  try {
    return sampleRate && sampleRate >= 8000 ? new AudioCtx({ sampleRate }) : new AudioCtx();
  } catch {
    try {
      return new AudioCtx();
    } catch {
      return null;
    }
  }
}

function parseWaveParams(
  msg: RdpAudioWaveMessage,
): { sampleRate: number; channels: number } | null {
  if (!(msg.data instanceof Uint8Array) || msg.data.byteLength < 2) return null;
  const sampleRate = Math.floor(msg.sampleRate);
  if (!Number.isFinite(sampleRate) || sampleRate < 8000 || sampleRate > 192000) return null;
  const channels = Math.max(1, Math.min(8, Math.floor(msg.channels) || 1));
  return { sampleRate, channels };
}

export function createRdpAudioPlayer(host: HTMLElement, signal: AbortSignal): RdpAudioPlayer {
  let context: AudioContext | null = null;
  let gainNode: GainNode | null = null;
  let nextPlayTime = 0;
  let muted = false;
  let protocolGain = 1;
  let disposed = false;

  const applyGain = (): void => {
    if (!gainNode) return;
    gainNode.gain.value = muted ? 0 : protocolGain;
  };

  const ensureContext = (sampleRate?: number): AudioContext | null => {
    if (disposed || signal.aborted) return null;
    if (!context) {
      context = createAudioContext(sampleRate);
      if (!context) return null;
      gainNode = context.createGain();
      applyGain();
      gainNode.connect(context.destination);
    }
    if (context.state === 'suspended') {
      void context.resume().catch(() => {});
    }
    return context;
  };

  const resumeOnInteraction = (): void => {
    if (disposed || signal.aborted) return;
    if (context && context.state === 'suspended') {
      void context.resume().catch(() => {});
    }
  };
  host.addEventListener('pointerdown', resumeOnInteraction, { signal, passive: true });
  window.addEventListener('keydown', resumeOnInteraction, { signal, passive: true });
  // Prime AudioContext during the sign-in user gesture so playback starts immediately.
  ensureContext();

  const scheduleBuffer = (
    ctx: AudioContext,
    gain: GainNode,
    decoded: Float32Array[],
    sampleRate: number,
  ): void => {
    const frameCount = decoded[0]?.length ?? 0;
    if (frameCount === 0) return;
    const buffer = ctx.createBuffer(decoded.length, frameCount, sampleRate);
    for (let ch = 0; ch < decoded.length; ch++) {
      const channelData = decoded[ch];
      if (channelData) {
        buffer.copyToChannel(channelData as Float32Array<ArrayBuffer>, ch);
      }
    }
    const now = ctx.currentTime;
    if (nextPlayTime < now || nextPlayTime > now + MAX_LEAD_SECONDS) {
      nextPlayTime = now + INITIAL_JITTER_SECONDS;
    }
    const source = ctx.createBufferSource();
    source.buffer = buffer;
    source.connect(gain);
    source.start(nextPlayTime);
    nextPlayTime += buffer.duration;
  };

  const handleWave = (msg: RdpAudioWaveMessage): void => {
    const params = parseWaveParams(msg);
    if (!params) return;
    const ctx = ensureContext(params.sampleRate);
    if (!ctx || !gainNode) return;
    if (ctx.state === 'suspended') {
      // Do not queue stale audio while autoplay is suspended; wait for interaction.
      nextPlayTime = 0;
      return;
    }
    scheduleBuffer(
      ctx,
      gainNode,
      decodePcm16LeToChannels(msg.data, params.channels),
      params.sampleRate,
    );
  };

  const handleMessage = (raw: unknown): void => {
    if (disposed || signal.aborted || !isAudioMessage(raw)) return;
    switch (raw.type) {
      case 'wave':
        handleWave(raw);
        break;
      case 'volume':
        protocolGain = protocolVolumeToGain(raw.left, raw.right);
        applyGain();
        break;
      case 'close':
        nextPlayTime = 0;
        break;
    }
  };

  const dispose = (): void => {
    if (disposed) return;
    disposed = true;
    nextPlayTime = 0;
    gainNode = null;
    if (context) {
      const toClose = context;
      context = null;
      void toClose.close().catch(() => {});
    }
  };

  signal.addEventListener('abort', dispose, { once: true });

  return {
    handleMessage,
    isMuted: () => muted,
    setMuted: (next: boolean) => {
      muted = next;
      applyGain();
    },
    dispose,
  };
}
