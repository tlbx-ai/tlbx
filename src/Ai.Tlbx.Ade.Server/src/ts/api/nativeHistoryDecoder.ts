import { decodeNativeHistory } from './nativeHistory';

const WORKER_IDLE_TERMINATE_MS = 30_000;

/** One worker per ordered history socket; binary buffers transfer without copying. */
export class NativeHistoryDecoder {
  private worker: Worker | null = null;
  private idleTimer: ReturnType<typeof globalThis.setTimeout> | null = null;
  private nextId = 0;
  private readonly pending = new Map<
    number,
    { resolve(value: unknown): void; reject(error: Error): void }
  >();

  private clearIdleTimer(): void {
    if (this.idleTimer !== null) {
      globalThis.clearTimeout(this.idleTimer);
      this.idleTimer = null;
    }
  }

  private scheduleIdleTerminate(): void {
    this.clearIdleTimer();
    if (!this.worker || this.pending.size > 0) return;
    this.idleTimer = globalThis.setTimeout(() => {
      this.idleTimer = null;
      if (this.pending.size > 0) return;
      this.worker?.terminate();
      this.worker = null;
    }, WORKER_IDLE_TERMINATE_MS);
  }

  private ensureWorker(): Worker | null {
    if (this.worker || typeof Worker === 'undefined') return this.worker;
    const source = `const decode = ${decodeNativeHistory.toString()};
      self.onmessage = ({data}) => {
        try { self.postMessage({id:data.id, value:decode(data.packet)}); }
        catch(error) { self.postMessage({id:data.id, error:String(error)}); }
      };`;
    const url = URL.createObjectURL(new Blob([source], { type: 'text/javascript' }));
    try {
      this.worker = new Worker(url);
      this.worker.onmessage = (
        event: MessageEvent<{ id: number; value?: unknown; error?: string }>,
      ) => {
        const result = this.pending.get(event.data.id);
        this.pending.delete(event.data.id);
        if (event.data.error) result?.reject(new Error(event.data.error));
        else result?.resolve(event.data.value);
        this.scheduleIdleTerminate();
      };
      this.worker.onerror = () => {
        this.dispose();
      };
    } finally {
      URL.revokeObjectURL(url);
    }
    return this.worker;
  }

  decode(packet: ArrayBuffer): Promise<unknown> {
    this.clearIdleTimer();
    const worker = this.ensureWorker();
    if (!worker) return Promise.resolve(decodeNativeHistory(packet));
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      worker.postMessage({ id, packet }, [packet]);
    });
  }

  dispose(): void {
    this.clearIdleTimer();
    this.worker?.terminate();
    this.worker = null;
    for (const request of this.pending.values())
      request.reject(new Error('Native history decoder closed.'));
    this.pending.clear();
  }
}
