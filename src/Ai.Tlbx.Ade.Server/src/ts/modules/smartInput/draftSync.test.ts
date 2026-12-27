import { afterEach, expect, it, vi } from 'vitest';
import {
  schedulePromptDraftSync as schedule,
  handleIncomingPromptDraftUpdate as receive,
  forgetPromptDraftSyncSession,
} from './draftSync';
vi.mock('../../utils/cookies', () => ({ getOrCreateTabId: () => 'local' }));
afterEach(() => {
  forgetPromptDraftSyncSession('s');
  vi.useRealTimers();
  vi.unstubAllGlobals();
});
it.each(['http', 'network'])(
  'allows retry of the identical draft after %s failure',
  async (mode) => {
    const push = vi.fn(() =>
      mode === 'http' ? Promise.resolve({ ok: false }) : Promise.reject(Error()),
    );
    vi.stubGlobal('fetch', push);
    schedule('s', null, [], true);
    await Promise.resolve();
    schedule('s', null, [], true);
    expect(push).toHaveBeenCalledTimes(2);
  },
);
it('cancels the local debounce only for newer remote updates', () => {
  vi.useFakeTimers();
  const push = vi.fn();
  vi.stubGlobal('fetch', push);
  schedule('s', { parts: [], nextOrdinalByKind: { image: 1 } }, []);
  receive({
    sessionId: 's',
    sourceClientId: 'other',
    revision: 4,
    attachments: [],
    composerDraftJson: null,
    updatedAtUtc: '',
  });
  vi.runAllTimers();
  expect(push).not.toHaveBeenCalled();
});
