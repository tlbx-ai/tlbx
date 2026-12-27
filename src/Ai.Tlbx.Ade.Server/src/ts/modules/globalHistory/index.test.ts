import { expect, it, vi } from 'vitest';
import { getGlobalConversations } from '../../api/client';
import { openGlobalHistoryView, closeGlobalHistoryView } from './index';
vi.mock('../../api/client', () => ({ getGlobalConversations: vi.fn() }));
vi.mock('../terminal/fileDrop', () => ({}));
vi.mock('../history/inputHistoryPanel', () => ({}));
vi.mock('../i18n', () => ({ t: (key: string) => key }));
vi.mock('../navigation/backButtonGuard', () => ({ registerBackButtonLayer: () => vi.fn() }));
it('close cancels search and invalidates the response already in flight', async () => {
  vi.useFakeTimers();
  const elements: any[] = [];
  vi.stubGlobal('requestAnimationFrame', vi.fn());
  vi.stubGlobal('document', {
    getElementById: () => null,
    createElement: () => {
      const el = Object.assign(new EventTarget(), {
        append: vi.fn(),
        appendChild: vi.fn(),
        setAttribute: vi.fn(),
        replaceChildren: vi.fn(),
      });
      elements.push(el);
      return el;
    },
  });
  const response = Promise.withResolvers<any>();
  vi.mocked(getGlobalConversations).mockReturnValue(response.promise);
  openGlobalHistoryView();
  const find = (name: string) => elements.find((el) => el.className === 'global-history-' + name);
  find('search').dispatchEvent(new Event('input'));
  closeGlobalHistoryView();
  response.reject(Error('old'));
  await vi.runAllTimersAsync();
  expect(getGlobalConversations).toHaveBeenCalledOnce();
  expect(find('status').textContent).not.toBe('old');
  vi.useRealTimers();
  vi.unstubAllGlobals();
});
