import { afterEach, describe, expect, it, vi } from 'vitest';
import { uploadFilesToDirectory, type FileUploadProgress } from './uploadApi';

describe('uploadFilesToDirectory', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('streams a file in chunks matching server chunkSize and reports progress', async () => {
    const calls: Array<{ url: string; method: string; bodySize?: number }> = [];
    const receivedChunks: Uint8Array[] = [];

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      if (url.startsWith('/api/files/upload/init')) {
        calls.push({ url, method });
        return new Response(JSON.stringify({ uploadId: 'u-1', chunkSize: 4 }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      if (url.includes('/chunk?')) {
        const bytes = new Uint8Array(await (init?.body as Blob).arrayBuffer());
        receivedChunks.push(bytes);
        calls.push({ url, method, bodySize: bytes.byteLength });
        return new Response(
          JSON.stringify({ uploadId: 'u-1', bytesWritten: receivedChunks.reduce((s, c) => s + c.byteLength, 0) }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      if (url.includes('/complete?')) {
        calls.push({ url, method });
        return new Response(
          JSON.stringify({ name: 'big.bin', path: 'Q:\\tmp\\big.bin', size: 10 }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      throw new Error(`Unexpected request: ${method} ${url}`);
    });
    vi.stubGlobal('fetch', fetchMock);

    const payload = new Uint8Array([0, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
    const file = new File([payload], 'big.bin', { type: 'application/octet-stream' });
    const progress: FileUploadProgress[] = [];

    const result = await uploadFilesToDirectory('Q:\\tmp', 'sess-1', [file], {
      onProgress: (entry) => progress.push(entry),
    });

    expect(result.errors).toEqual([]);
    expect(result.uploaded).toEqual([{ name: 'big.bin', path: 'Q:\\tmp\\big.bin', size: 10 }]);
    expect(calls.map((c) => c.method)).toEqual(['POST', 'PUT', 'PUT', 'PUT', 'POST']);
    expect(calls.filter((c) => c.method === 'PUT').map((c) => c.bodySize)).toEqual([4, 4, 2]);
    expect(calls[1]!.url).toContain('offset=0');
    expect(calls[2]!.url).toContain('offset=4');
    expect(calls[3]!.url).toContain('offset=8');
    expect(progress.map((p) => p.uploadedBytes)).toEqual([0, 4, 8, 10]);
  });

  it('aborts the server upload session when a chunk fails', async () => {
    const methods: string[] = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      methods.push(`${method} ${url.split('?')[0]}`);
      if (url.startsWith('/api/files/upload/init')) {
        return new Response(JSON.stringify({ uploadId: 'u-err', chunkSize: 4 }), { status: 200 });
      }
      if (url.includes('/chunk?')) {
        return new Response(JSON.stringify({ message: 'Disk full' }), { status: 400 });
      }
      if (method === 'DELETE') {
        return new Response(null, { status: 204 });
      }
      throw new Error(`Unexpected request: ${method} ${url}`);
    });
    vi.stubGlobal('fetch', fetchMock);

    const file = new File([new Uint8Array(8)], 'fail.bin');
    const result = await uploadFilesToDirectory('Q:\\tmp', 'sess-1', [file]);

    expect(result.uploaded).toEqual([]);
    expect(result.errors).toEqual(['fail.bin: Disk full']);
    expect(methods).toContain('DELETE /api/files/upload/u-err');
  });

  it('supports empty 0-byte files without chunk requests', async () => {
    const methods: string[] = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      methods.push(method);
      if (url.startsWith('/api/files/upload/init')) {
        return new Response(JSON.stringify({ uploadId: 'u-empty', chunkSize: 4 }), { status: 200 });
      }
      if (url.includes('/complete?')) {
        return new Response(
          JSON.stringify({ name: 'empty.txt', path: 'Q:\\tmp\\empty.txt', size: 0 }),
          { status: 200 },
        );
      }
      throw new Error(`Unexpected request: ${method} ${url}`);
    });
    vi.stubGlobal('fetch', fetchMock);

    const file = new File([], 'empty.txt');
    const result = await uploadFilesToDirectory('Q:\\tmp', 'sess-1', [file]);

    expect(result.errors).toEqual([]);
    expect(result.uploaded).toEqual([{ name: 'empty.txt', path: 'Q:\\tmp\\empty.txt', size: 0 }]);
    expect(methods).toEqual(['POST', 'POST']);
  });
});
