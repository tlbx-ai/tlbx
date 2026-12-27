import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { handleAuthenticatedWebSocketClose } from '../auth/sessionLifetime';
import { beginServerRestartLifecycle, initUpdateRuntime } from '../updating/runtime';
import { $muxWsConnected, $stateWsConnected } from '../../stores';
vi.mock('../i18n', () => ({ t: () => '' }));
vi.mock('../updating/appShellState', () => ({ reloadAppShell: vi.fn() }));
it('coalesces authentication closes only during an active refresh', async () => {
  vi.useFakeTimers();
  const fetch = vi.fn().mockRejectedValue(new Error('offline'));
  vi.stubGlobal('fetch', fetch);
  vi.stubGlobal('window', Object.assign(new EventTarget(), { setTimeout }));
  const close = () => handleAuthenticatedWebSocketClose({ code: 4401 } as CloseEvent);
  close();
  close();
  await vi.advanceTimersByTimeAsync(300);
  expect(fetch).toHaveBeenCalledOnce();
  close();
  await vi.advanceTimersByTimeAsync(300);
  expect(fetch).toHaveBeenCalledTimes(2);
});
it('keeps rollback details intact when sockets recover', async () => {
  vi.useFakeTimers();
  const overlay = { innerHTML: '', remove: vi.fn(), querySelector: () => null };
  vi.stubGlobal('document', { createElement: () => overlay, body: { appendChild: vi.fn() } });
  vi.stubGlobal('window', globalThis);
  vi.stubGlobal(
    'fetch',
    vi
      .fn()
      .mockRejectedValueOnce(new Error('down'))
      .mockResolvedValue({
        ok: true,
        text: async () => '1.0',
        json: async () => ({
          found: true,
          success: false,
          rollbackAttempted: true,
          details: 'broken install',
        }),
      }),
  );
  initUpdateRuntime();
  beginServerRestartLifecycle('update', { expectedServerVersion: '2.0' });
  await vi.advanceTimersByTimeAsync(5000);
  expect(overlay.innerHTML).toContain('broken install');
  $stateWsConnected.set(true);
  $muxWsConnected.set(true);
  await vi.advanceTimersByTimeAsync(5000);
  expect(overlay.innerHTML).toContain('broken install');
  expect(vi.getTimerCount()).toBe(0);
});
