/**
 * Global HTTP/HTTPS and WebSocket traffic monitor.
 *
 * Counts exact byte lengths for all WebSocket frames (mux, state, settings,
 * git, agent-control, voice, hub) and all HTTP/HTTPS transfers (fetch TX/RX
 * plus PerformanceResourceTiming for images, scripts, PDFs, fonts, XHR, etc.),
 * falling back to conservative header/body estimates when wire sizes are hidden.
 */
import { addWsRxBytes, addWsTxBytes } from '../../state';

const WS_FRAME_OVERHEAD_BYTES = 4;
const HTTP_REQUEST_OVERHEAD_BYTES = 220;
const HTTP_RESPONSE_HEADER_OVERHEAD_BYTES = 200;
const HTTP_UNKNOWN_RESPONSE_ESTIMATE_BYTES = 512;
const RESOURCE_DEDUPE_WINDOW_MS = 1500;

let installed = false;
let resourceObserver: PerformanceObserver | null = null;
const recentlyCountedResourceUrls = new Map<string, number>();

function utf8ByteLength(text: string): number {
  let bytes = 0;
  for (let index = 0; index < text.length; index += 1) {
    const code = text.charCodeAt(index);
    if (code < 0x80) {
      bytes += 1;
    } else if (code < 0x800) {
      bytes += 2;
    } else if (code >= 0xd800 && code <= 0xdbff && index + 1 < text.length) {
      bytes += 4;
      index += 1;
    } else {
      bytes += 3;
    }
  }
  return bytes;
}

export function measurePayloadBytes(data: unknown): number {
  if (data == null) return 0;
  if (typeof data === 'string') return utf8ByteLength(data);
  if (data instanceof ArrayBuffer) return data.byteLength;
  if (ArrayBuffer.isView(data)) return data.byteLength;
  if (typeof Blob !== 'undefined' && data instanceof Blob) return data.size;
  if (typeof URLSearchParams !== 'undefined' && data instanceof URLSearchParams) {
    return utf8ByteLength(data.toString());
  }
  if (typeof FormData !== 'undefined' && data instanceof FormData) {
    let total = 0;
    data.forEach((value, key) => {
      total += utf8ByteLength(key) + 64;
      total += typeof value === 'string' ? utf8ByteLength(value) : value.size;
    });
    return total;
  }
  return 0;
}

function resolveRequestUrl(input: RequestInfo | URL): string {
  if (typeof input === 'string') {
    try {
      return new URL(input, window.location.href).href;
    } catch {
      return input;
    }
  }
  if (input instanceof URL) return input.href;
  return input.url;
}

function estimateHeadersBytes(headers: HeadersInit | undefined): number {
  if (!headers) return 0;
  let bytes = 0;
  if (headers instanceof Headers) {
    headers.forEach((value, key) => {
      bytes += key.length + value.length + 4;
    });
    return bytes;
  }
  if (Array.isArray(headers)) {
    for (const [key, value] of headers) {
      bytes += key.length + value.length + 4;
    }
    return bytes;
  }
  for (const [key, value] of Object.entries(headers)) {
    bytes += key.length + value.length + 4;
  }
  return bytes;
}

function estimateFetchRequestBytes(input: RequestInfo | URL, init?: RequestInit): number {
  const url = resolveRequestUrl(input);
  const headerBytes = estimateHeadersBytes(
    init?.headers ??
      (typeof Request !== 'undefined' && input instanceof Request ? input.headers : undefined),
  );
  const bodyBytes = measurePayloadBytes(init?.body);
  return HTTP_REQUEST_OVERHEAD_BYTES + url.length + headerBytes + bodyBytes;
}

function markResourceUrlCounted(url: string): void {
  const now = Date.now();
  recentlyCountedResourceUrls.set(url, now);
  if (recentlyCountedResourceUrls.size > 200) {
    for (const [key, timestamp] of recentlyCountedResourceUrls) {
      if (now - timestamp > RESOURCE_DEDUPE_WINDOW_MS) {
        recentlyCountedResourceUrls.delete(key);
      }
    }
  }
}

function wasResourceUrlRecentlyCounted(url: string): boolean {
  const timestamp = recentlyCountedResourceUrls.get(url);
  return timestamp !== undefined && Date.now() - timestamp <= RESOURCE_DEDUPE_WINDOW_MS;
}

function measureResourceTimingBytes(entry: PerformanceResourceTiming): number {
  if (entry.transferSize > 0) return entry.transferSize;
  if (entry.encodedBodySize > 0) {
    return entry.encodedBodySize + HTTP_RESPONSE_HEADER_OVERHEAD_BYTES;
  }
  if (entry.decodedBodySize > 0) {
    return entry.decodedBodySize + HTTP_RESPONSE_HEADER_OVERHEAD_BYTES;
  }
  return 0;
}

function installResourceObserver(): void {
  if (typeof PerformanceObserver !== 'function') return;
  try {
    resourceObserver = new PerformanceObserver((list) => {
      for (const rawEntry of list.getEntries()) {
        const entry = rawEntry as PerformanceResourceTiming;
        const bytes = measureResourceTimingBytes(entry);
        if (bytes > 0) {
          markResourceUrlCounted(entry.name);
          addWsRxBytes(bytes);
        }
      }
    });
    resourceObserver.observe({ type: 'resource', buffered: false });
  } catch {
    resourceObserver = null;
  }
}

function installWebSocketMonitor(): void {
  const OriginalWebSocket = window.WebSocket;
  if (typeof OriginalWebSocket !== 'function') return;

  // Keep the transport's own prototype. noVNC inspects only the instance and its
  // immediate prototype for channel members such as close and binaryType.
  window.WebSocket = new Proxy(OriginalWebSocket, {
    construct(target, args, newTarget) {
      const socket = Reflect.construct(target, args, newTarget) as WebSocket;
      socket.addEventListener('message', (event: MessageEvent<unknown>) => {
        const bytes = measurePayloadBytes(event.data);
        if (bytes > 0) addWsRxBytes(bytes + WS_FRAME_OVERHEAD_BYTES);
      });
      const send = socket.send.bind(socket);
      socket.send = (data) => {
        send(data);
        const bytes = measurePayloadBytes(data);
        if (bytes > 0) addWsTxBytes(bytes + WS_FRAME_OVERHEAD_BYTES);
      };
      return socket;
    },
  });
}

function parseContentLength(response: Response): number {
  const raw = response.headers.get('content-length');
  if (!raw) return 0;
  const parsed = Number.parseInt(raw, 10);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : 0;
}

function installFetchMonitor(): void {
  if (typeof window.fetch !== 'function') return;
  const originalFetch = window.fetch.bind(window);

  window.fetch = function trackedFetch(
    input: RequestInfo | URL,
    init?: RequestInit,
  ): Promise<Response> {
    const url = resolveRequestUrl(input);
    const txBytes = estimateFetchRequestBytes(input, init);
    if (txBytes > 0) addWsTxBytes(txBytes);

    return originalFetch(input, init).then((response) => {
      const contentLength = parseContentLength(response);
      const fallbackRx =
        contentLength > 0
          ? contentLength + HTTP_RESPONSE_HEADER_OVERHEAD_BYTES
          : HTTP_RESPONSE_HEADER_OVERHEAD_BYTES + HTTP_UNKNOWN_RESPONSE_ESTIMATE_BYTES;
      window.setTimeout(() => {
        if (!wasResourceUrlRecentlyCounted(url)) {
          addWsRxBytes(fallbackRx);
        }
      }, 60);
      return response;
    });
  };
}

export function initTrafficMonitor(): void {
  if (installed || typeof window === 'undefined') return;
  installed = true;
  installWebSocketMonitor();
  installResourceObserver();
  installFetchMonitor();
}

export function destroyTrafficMonitor(): void {
  resourceObserver?.disconnect();
  resourceObserver = null;
}
