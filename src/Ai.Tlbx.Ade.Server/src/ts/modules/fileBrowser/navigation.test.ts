import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../fileViewer/imageGallery', () => ({}));
vi.mock('../filePicker', () => ({}));
vi.mock('./places', () => ({}));
vi.mock('../fileAddress', () => ({}));
vi.mock('../i18n', () => ({}));
vi.mock('./treeApi', () => ({}));
vi.mock('../fileViewer/visibility', () => ({}));
vi.mock('../navigation/backButtonGuard', () => ({}));
vi.mock('./uploadApi', () => ({}));
vi.mock('../fileViewer/navigationApi', () => ({ readFileNavigation: async () => null }));
import { BrowserNavigation } from './navigation';
it('retires the previous directory refresh before starting navigation', async () => {
  vi.useFakeTimers();
  const stale = vi.fn();
  const nav = Object.assign(Object.create(BrowserNavigation.prototype), {
    generation: 0,
    root: { isConnected: false },
    refreshTimer: setTimeout(stale, 100),
    error: {},
    navigation: { setAttribute: vi.fn() },
    syncControls: vi.fn(),
  });
  await nav.navigate('/next');
  vi.advanceTimersByTime(200);
  expect(stale).not.toHaveBeenCalled();
});
