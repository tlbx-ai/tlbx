import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { markLayoutPersistenceReady } from './layoutStore';
import { $focusedSessionId } from '../../stores';
vi.mock('../terminal/manager', () => ({}));
vi.mock('../sessionSurface', () => ({}));
it('retries an unacknowledged layout without another edit and stops after ACK', async () => {
  vi.useFakeTimers();
  vi.stubGlobal('localStorage', { removeItem: vi.fn() });
  $focusedSessionId.set('s');
  const fetch = vi
    .fn()
    .mockRejectedValueOnce(new Error('offline'))
    .mockResolvedValue({
      ok: true,
      json: async () => ({ revision: 2, root: null, focusedSessionId: 's' }),
    });
  vi.stubGlobal('fetch', fetch);
  markLayoutPersistenceReady();
  await vi.advanceTimersByTimeAsync(0);
  expect(fetch).toHaveBeenCalledTimes(1);
  await vi.advanceTimersByTimeAsync(10000);
  expect(fetch).toHaveBeenCalledTimes(2);
});
