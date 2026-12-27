import { expect, it, vi } from 'vitest';
import { LauncherRequests } from './launcherRequests';
import { createAntigravityAgentPicker } from './antigravityAgentPicker';
function setup() {
  const state = { requestToken: 0, loading: true, loadingMessage: 'cloning', error: null };
  return { state, requests: new LauncherRequests(state) };
}
it.each([true, false])('unlocks the clone dialog after launch (throws=%s)', async (fail) => {
  const { state, requests } = setup();
  const render = vi.fn();
  await requests.clone(async () => {
    if (fail) throw Error('failed');
  }, render);
  expect(render).toHaveBeenCalledOnce();
  expect(state).toMatchObject({
    loading: false,
    loadingMessage: null,
    error: fail ? 'failed' : null,
  });
});
it('invalidates old work through A-B-A and preserves the new loading state', async () => {
  const { state, requests } = setup();
  const done = Promise.withResolvers<void>();
  const clone = requests.clone(() => done.promise, vi.fn());
  const old = requests.beginInstallations();
  requests.invalidate();
  expect(state.loading).toBe(false);
  expect(state.requestToken).toBe(2);
  requests.invalidate();
  const latest = requests.beginInstallations();
  expect(old()).toBe(false);
  expect(latest()).toBe(true);
  state.loading = true;
  done.reject(Error('old'));
  await clone;
  expect(state).toMatchObject({ loading: true, error: null });
});
it('ignores a late Antigravity result and refetches on re-entry', async () => {
  const elements: any[] = [];
  vi.stubGlobal('document', {
    createElement: () => {
      const el = {
        append: vi.fn(),
        addEventListener: vi.fn(),
        setAttribute: vi.fn(),
        replaceChildren: vi.fn(),
        options: [],
      };
      elements.push(el);
      return el;
    },
  });
  const response = Promise.withResolvers<Response>();
  const fetch = vi.fn(() => response.promise);
  vi.stubGlobal('fetch', fetch);
  const picker = createAntigravityAgentPicker({ insertAdjacentElement: vi.fn() });
  const options = { provider: 'antigravity', surfaceMode: 'acp' };
  picker.sync(options);
  picker.sync({ ...options, provider: 'codex' });
  response.resolve(Response.json([{ name: 'agent' }]));
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(elements[0].hidden).toBe(true);
  picker.sync(options);
  expect(fetch).toHaveBeenCalledTimes(2);
  await new Promise((resolve) => setTimeout(resolve, 0));
  vi.unstubAllGlobals();
});
