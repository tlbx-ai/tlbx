import { expect, it, vi } from 'vitest';
import { SessionSendLock, PointerClickGuard } from './inputGuards';
import {
  dispatchPendingPrompt,
  interruptBeforeDispatch,
  enqueuePendingComposerPrompt,
  getPendingComposerPrompts,
} from './pendingPromptBar';

vi.mock('../appServerControl/input', () => ({
  hasInterruptibleAppServerControlTurnWork: () => true,
  handleAppServerControlEscape: vi.fn(),
}));
import { handleAppServerControlEscape } from '../appServerControl/input';

it('interrupts only manual delivery and restores the head on stop failure', async () => {
  const item = enqueuePendingComposerPrompt('cancel', {
    text: 'first',
    draft: { parts: [], nextOrdinalByKind: {} },
    attachments: [],
  });
  expect(await interruptBeforeDispatch('cancel', item, { interruptActiveTurn: false })).toBe(true);
  expect(handleAppServerControlEscape).not.toHaveBeenCalled();
  vi.mocked(handleAppServerControlEscape).mockResolvedValue(false);
  await dispatchPendingPrompt(
    'cancel',
    async (id, prompt, options) => {
      expect(await interruptBeforeDispatch(id, prompt, options)).toBe(false);
    },
    item.id,
  );
  expect(handleAppServerControlEscape).toHaveBeenCalledWith('cancel');
  expect(getPendingComposerPrompts('cancel')).toEqual([item]);
});

it('locks explicit send-now against automatic and manual dequeue', async () => {
  const push = () =>
    enqueuePendingComposerPrompt('q', {
      text: 'one',
      draft: { parts: [], nextOrdinalByKind: {} },
      attachments: [],
    });
  const first = push(),
    next = push();
  const pending = Promise.withResolvers<void>();
  const dispatch = vi.fn(() => pending.promise);
  const sending = dispatchPendingPrompt('q', dispatch, first.id);
  await dispatchPendingPrompt('q', dispatch);
  await dispatchPendingPrompt('q', dispatch, next.id);
  expect(dispatch).toHaveBeenCalledExactlyOnceWith('q', first, { interruptActiveTurn: true });
  expect(getPendingComposerPrompts('q')).toEqual([next]);
  pending.resolve();
  await sending;
  await dispatchPendingPrompt('q', dispatch);
  expect(dispatch).toHaveBeenLastCalledWith('q', next, { interruptActiveTurn: false });
});
it('locks terminal sends through staging and releases after rejection', async () => {
  const lock = new SessionSendLock();
  const gate = Promise.withResolvers<void>();
  const send = vi.fn(() => gate.promise);
  const initial = lock.run('a', send);
  await lock.run('a', send);
  expect(send).toHaveBeenCalledTimes(1);
  gate.reject(Error('offline'));
  await expect(initial).rejects.toThrow();
  await lock.run('a', async () => {});
  expect(
    await lock
      .run('a', async () => {
        throw Error('retry');
      })
      .catch((e) => e.message),
  ).toBe('retry');
});
it('suppresses only the click from the same pointer gesture', () => {
  const guard = new PointerClickGuard();
  guard.suppress();
  expect(guard.consume({ detail: 1 })).toBe(true);
  guard.suppress();
  expect(guard.consume({ detail: 0 })).toBe(false);
  guard.suppress();
  guard.reset();
  expect(guard.consume({ detail: 1 })).toBe(false);
});
