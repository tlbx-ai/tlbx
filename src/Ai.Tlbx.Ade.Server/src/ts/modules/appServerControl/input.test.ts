import { expect, it, vi } from 'vitest';
import { interruptAppServerControlTurn } from '../../api/client';
import {
  registerPendingAcpLaunch,
  bindPendingAcpLaunch,
  markAcpSessionReady,
} from './optimisticLaunch';
import {
  submitAppServerControlComposerPrompt as submit,
  handleAppServerControlEscape as stop,
  hasInterruptibleAppServerControlTurnWork as busy,
  isAppServerControlStopPending as stopping,
  syncAppServerControlTurnExecutionState as sync,
} from './input';

vi.mock('../../api/client', () => ({ interruptAppServerControlTurn: vi.fn() }));
vi.mock('./quickSettings', () => ({
  getAppServerControlStartupState: () => 'ready',
  createAppServerControlTurnRequestWithQuickSettings: () => ({ attachments: [] }),
  acceptAppServerControlQuickSettings: vi.fn(),
}));
vi.mock('../sessionTabs', () => ({ getActiveTab: vi.fn() }));
vi.mock('../../utils/dialog', () => ({ showAlert: vi.fn() }));
vi.mock('./goals', () => ({ clearGoalSession: vi.fn() }));
const request = { text: 'test', attachments: [] };
it('migrates a queued escape and retains it through an overlapping failed submit', async () => {
  registerPendingAcpLaunch('temp');
  const slow = Promise.withResolvers<any>();
  const first = submit('temp', request, () => slow.promise);
  const second = submit('temp', request, async () => {
    throw Error('offline');
  });
  await stop('temp');
  bindPendingAcpLaunch('temp', 'real');
  markAcpSessionReady('real');
  await expect(second).rejects.toThrow('offline');
  expect(busy('temp')).toBe(false);
  expect(stopping('temp')).toBe(false);
  expect(busy('real')).toBe(true);
  expect(stopping('real')).toBe(true);
  slow.resolve({ turnId: 'one' });
  await first;
  expect(interruptAppServerControlTurn).toHaveBeenCalledWith('real', { turnId: 'one' });
  expect(stopping('real')).toBe(false);
});
it.each(['running', 'starting', 'pending'])(
  'stops %s before the turn id arrives',
  async (state) => {
    sync(state, { state, turnId: null });
    expect(await stop(state)).toBe(true);
    expect(interruptAppServerControlTurn).toHaveBeenCalledWith(state, { turnId: null });
  },
);
