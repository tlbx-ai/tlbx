import { expect, it, vi } from 'vitest';
import { getProviderResumeCandidates } from '../../api/client';
import { openProviderResumePicker } from './index';
vi.mock('../../api/client', () => ({ getProviderResumeCandidates: vi.fn() }));
vi.mock('../../utils/dom', () => ({ escapeHtml: String }));
vi.mock('../history/inputHistoryPanel', () => ({ formatRelativeAge: () => '' }));
vi.mock('../i18n', () => ({ t: (key: string) => key, getCurrentLocale: () => 'en' }));
vi.mock('../navigation/backButtonGuard', () => ({ registerBackButtonLayer: () => vi.fn() }));
it('clears rows immediately on scope change and ignores the earlier response', async () => {
  const node = () =>
    Object.assign(new EventTarget(), {
      classList: { toggle: vi.fn() },
      focus: vi.fn(),
      remove: vi.fn(),
      value: '',
      children: [],
      setAttribute: vi.fn(),
      removeAttribute: vi.fn(),
      querySelectorAll: () => [],
    });
  const list = node(),
    scope = node(),
    overlay = node();
  let next = 'all';
  scope.closest = () => ({ dataset: { scope: next } });
  overlay.querySelector = (selector: string) =>
    selector.includes('list') ? list : selector.includes('scope') ? scope : node();
  vi.stubGlobal('HTMLElement', class {});
  vi.stubGlobal(
    'document',
    Object.assign(new EventTarget(), {
      createElement: () => overlay,
      body: { appendChild: vi.fn() },
    }),
  );
  const late = Promise.withResolvers<any>();
  const entry = {
    title: 'initial',
    updatedAtUtc: new Date().toISOString(),
    workingDirectory: 'dir',
  };
  vi.mocked(getProviderResumeCandidates)
    .mockResolvedValueOnce([entry])
    .mockReturnValueOnce(late.promise)
    .mockResolvedValueOnce([{ ...entry, title: 'latest' }]);
  const selection = openProviderResumePicker({ provider: 'codex', workingDirectory: 'dir' });
  await vi.waitFor(() => expect(list.innerHTML).toContain('initial'));
  scope.dispatchEvent(new Event('click'));
  expect(list.innerHTML).toBe('');
  next = 'current';
  scope.dispatchEvent(new Event('click'));
  await vi.waitFor(() => expect(list.innerHTML).toContain('latest'));
  late.resolve([entry]);
  await late.promise;
  expect(list.innerHTML).toContain('latest');
  overlay.dispatchEvent(new Event('click'));
  await selection;
  vi.unstubAllGlobals();
});
