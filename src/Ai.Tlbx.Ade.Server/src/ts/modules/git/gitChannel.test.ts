import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { triggerGitFallback, cancelFallback, setGitReposCallback } from './gitChannel';
import { fetchGitRepos } from './gitApi';
vi.mock('./gitApi', () => ({ fetchGitRepos: vi.fn(), fetchGitStatus: vi.fn() }));
vi.mock('../../utils', () => ({ ReconnectController: class {} }));
it('cancels both a scheduled and an already fetching fallback', async () => {
  vi.useFakeTimers();
  vi.stubGlobal('window', globalThis);
  const callback = vi.fn();
  setGitReposCallback(callback);
  triggerGitFallback('a');
  cancelFallback('a');
  vi.advanceTimersByTime(3000);
  expect(fetchGitRepos).not.toHaveBeenCalled();
  vi.mocked(fetchGitRepos).mockResolvedValue({ repos: [{}] } as never);
  triggerGitFallback('a');
  vi.advanceTimersByTime(3000);
  cancelFallback('a');
  await vi.advanceTimersByTimeAsync(0);
  expect(callback).not.toHaveBeenCalled();
});
