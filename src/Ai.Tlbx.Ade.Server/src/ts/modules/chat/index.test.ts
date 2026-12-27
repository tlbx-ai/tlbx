import { afterEach, expect, it, vi } from 'vitest';
import { resetVoiceApprovals, showChatPanel, showToolConfirmation } from './index';
vi.mock('../../utils', () => ({ escapeHtml: String }));
vi.mock('../../utils/markdown', () => ({}));
vi.mock('../i18n', () => ({ t: String }));
vi.mock('../logging', () => ({ createLogger: () => ({ info: vi.fn(), warn: vi.fn() }) }));
afterEach(() => vi.unstubAllGlobals());
it('allows retry after a failed history load while coalescing concurrent opens', async () => {
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(new Response('', { status: 500 }))
    .mockResolvedValue(Response.json({ entries: [] }));
  vi.stubGlobal('fetch', fetch);
  vi.stubGlobal('document', { getElementById: () => ({ classList: { remove: vi.fn() } }) });
  showChatPanel();
  showChatPanel();
  await Promise.resolve();
  showChatPanel();
  expect(fetch).toHaveBeenCalledTimes(2);
});
it('limits auto-approval to the current session and cancels outstanding confirmations', async () => {
  const accept = new EventTarget();
  const container = { appendChild: vi.fn(), children: [] };
  vi.stubGlobal('document', {
    getElementById: () => container,
    createElement: () => ({
      classList: { add: vi.fn() },
      querySelector: (s: string) =>
        s === '.btn-tool-accept' ? accept : Object.assign(new EventTarget(), { checked: true }),
    }),
  });
  const ask = () => showToolConfirmation('session_overview', {}, undefined);
  const first = ask();
  accept.dispatchEvent(new Event('click'));
  expect(await first).toBe(true);
  expect(await ask()).toBe(true);
  resetVoiceApprovals();
  const second = ask();
  resetVoiceApprovals();
  expect(await second).toBe(false);
});
