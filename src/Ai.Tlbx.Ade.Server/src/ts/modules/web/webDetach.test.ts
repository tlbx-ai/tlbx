import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { detachPreview, cleanupDetach, isDetachedOpenForSession } from './webDetach';
import { createBrowserPreviewClient } from './webApi';
vi.mock('./webPanel', () => ({}));
vi.mock('./webDock', () => ({}));
vi.mock('../sidebar/voiceSection', () => ({}));
vi.mock('./webApi', () => ({ createBrowserPreviewClient: vi.fn() }));
vi.mock('./webSessionState', () => ({
  setSessionSelectedPreviewName: () => 'preview',
  getSessionPreview: () => null,
}));
it('shares a pending bootstrap, retires it on cleanup and ignores stale completion', async () => {
  const popup = { closed: false, focus: vi.fn(), close: vi.fn(), location: { replace: vi.fn() } };
  const open = vi.fn(() => popup);
  vi.stubGlobal('window', { open });
  vi.mocked(createBrowserPreviewClient).mockResolvedValue({} as never);
  const a = detachPreview('s', 'preview');
  const b = detachPreview('s', 'preview');
  expect(isDetachedOpenForSession('s', 'preview')).toBe(true);
  cleanupDetach();
  expect(open).toHaveBeenCalledTimes(1);
  expect(createBrowserPreviewClient).toHaveBeenCalledTimes(1);
  expect((await a).success).toBe(false);
  expect((await b).success).toBe(false);
  expect(popup.location.replace).not.toHaveBeenCalled();
});
