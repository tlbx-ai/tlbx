import { vi, beforeEach, describe, expect, it } from 'vitest';
import {
  cancelClosedAcpLaunch,
  runOptimisticAcpSessionLaunch,
  bindPendingAcpLaunch,
  failPendingAcpLaunch,
  isPendingOrAttachingAcpSession,
  markAcpSessionReady,
  registerPendingAcpLaunch,
  resetOptimisticAcpLaunchesForTests,
  resolveLiveAcpSessionId,
  waitForAcpSessionReady,
} from './optimisticLaunch';

describe('optimisticLaunch', () => {
  beforeEach(() => {
    resetOptimisticAcpLaunchesForTests();
  });

  it.each(['throw', 'reject', 'abort', 'hidden'])('settles launch on %s', async (mode) => {
    vi.stubGlobal('document', Object.assign(new EventTarget(), { hidden: mode === 'hidden' }));
    const clearPending = vi.fn(),
      activateReal = vi.fn();
    let wait!: Promise<string>;
    runOptimisticAcpSessionLaunch({
      tempId: 'pending',
      openPending: (id) => {
        wait = waitForAcpSessionReady(id);
      },
      startBootstrap: () => {
        if (mode === 'throw') throw Error('sync');
        if (mode === 'reject') return Promise.reject(Error('offline'));
        if (mode === 'abort') failPendingAcpLaunch('pending', Error('cancelled'));
        return Promise.resolve({ data: { session: { id: 'real' } } });
      },
      transferState: vi.fn(),
      clearPending,
      activateReal,
      onError: vi.fn(),
    });
    await expect(wait).rejects.toThrow();
    expect(clearPending).toHaveBeenCalledTimes(1);
    expect(isPendingOrAttachingAcpSession('real')).toBe(false);
    if (mode === 'abort') expect(activateReal).not.toHaveBeenCalled();
    vi.unstubAllGlobals();
  });

  it('settles when a tab hides during attach and removes its visibility listener', async () => {
    const tab = Object.assign(new EventTarget(), { hidden: false });
    vi.stubGlobal('document', tab);
    const removed = vi.spyOn(tab, 'removeEventListener');
    runOptimisticAcpSessionLaunch({
      tempId: 'attaching',
      openPending: vi.fn(),
      startBootstrap: async () => ({ data: { session: { id: 'real' } } }),
      transferState: vi.fn(),
      clearPending: cancelClosedAcpLaunch,
      activateReal: vi.fn(),
      onError: vi.fn(),
    });
    const waiting = waitForAcpSessionReady('attaching');
    await Promise.resolve();
    expect(isPendingOrAttachingAcpSession('real')).toBe(true);
    tab.hidden = true;
    tab.dispatchEvent(new Event('visibilitychange'));
    await expect(waiting).rejects.toThrow('background');
    expect(removed).toHaveBeenCalledOnce();
    vi.unstubAllGlobals();
  });

  it('queues turn readiness across pending -> real session binding -> attach ready', async () => {
    registerPendingAcpLaunch('pending-1');
    expect(isPendingOrAttachingAcpSession('pending-1')).toBe(true);
    expect(resolveLiveAcpSessionId('pending-1')).toBe('pending-1');

    const waitFromTemp = waitForAcpSessionReady('pending-1');

    bindPendingAcpLaunch('pending-1', 'sess-42');
    expect(resolveLiveAcpSessionId('pending-1')).toBe('sess-42');
    expect(isPendingOrAttachingAcpSession('sess-42')).toBe(true);

    const waitFromReal = waitForAcpSessionReady('sess-42');
    markAcpSessionReady('sess-42');

    await expect(waitFromTemp).resolves.toBe('sess-42');
    await expect(waitFromReal).resolves.toBe('sess-42');
    expect(isPendingOrAttachingAcpSession('pending-1')).toBe(false);
    expect(isPendingOrAttachingAcpSession('sess-42')).toBe(false);
  });

  it('rejects queued waiters cleanly if session creation or attach fails', async () => {
    registerPendingAcpLaunch('pending-2');
    const wait = waitForAcpSessionReady('pending-2');
    failPendingAcpLaunch('pending-2', new Error('attach failed'));

    await expect(wait).rejects.toThrow('attach failed');
    expect(isPendingOrAttachingAcpSession('pending-2')).toBe(false);
  });
});
