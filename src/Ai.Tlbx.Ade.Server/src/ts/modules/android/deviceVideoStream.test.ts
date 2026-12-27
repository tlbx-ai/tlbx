import { expect, it, vi } from 'vitest';
import { DeviceVideoStream } from './deviceVideoStream';
vi.mock('../../utils/websocket', () => ({ createWsUrl: (path: string) => path }));
it('falls back without metadata and preserves backoff across discovery', () => {
  vi.useFakeTimers();
  const sockets: Socket[] = [];
  class Socket {
    static OPEN = 1;
    readyState = 1;
    close = vi.fn();
    onclose?: () => void;
    constructor(public url: string) {
      sockets.push(this);
    }
  }
  vi.stubGlobal('WebSocket', Socket);
  vi.stubGlobal('VideoDecoder', class {});
  vi.stubGlobal('EncodedVideoChunk', class {});
  const stream = new DeviceVideoStream({
    canvas: { getContext: () => null },
    onBadge: vi.fn(),
    onInterrupted: vi.fn(),
  } as never);
  try {
    stream.start('android', 's');
    vi.advanceTimersByTime(12000);
    expect(sockets[1]?.url).toContain('mode=frames');
    sockets[1]?.onclose?.();
    stream.start('android', 's');
    expect(sockets).toHaveLength(2);
    vi.advanceTimersByTime(1500);
    expect(sockets).toHaveLength(3);
  } finally {
    stream.stop();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  }
});
