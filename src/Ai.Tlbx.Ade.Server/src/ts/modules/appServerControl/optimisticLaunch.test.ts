import { beforeEach, describe, expect, it } from 'vitest';
import {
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
