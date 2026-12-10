import { describe, expect, it, vi } from 'vitest';

vi.mock('../../utils/dialog', () => ({ showConfirm: vi.fn() }));
vi.mock('../settings', () => ({ openSettings: vi.fn(), switchSettingsTab: vi.fn() }));

import {
  partitionLinkPeers,
  resolveLinkPanelVisibility,
  type SwarmDiagnosticsSnapshot,
} from './settings';

function createSnapshot(
  overrides: Partial<SwarmDiagnosticsSnapshot> = {},
): SwarmDiagnosticsSnapshot {
  return {
    enrolled: true,
    serverUrl: 'https://lnk.tlbx.ai',
    scopeId: 'scope-1',
    scopeName: 'JoUniverse',
    nodeId: '2f1776f0aaaa',
    boxName: 'Brain',
    peerMcpPolicy: 'off',
    signalingConnected: true,
    signalingConnectedAt: 1,
    lastError: null,
    reconnectAttempts: 0,
    epoch: 0,
    revokedCount: 0,
    activeIncomingTunnels: 1,
    activeOutgoingTunnels: 0,
    machineName: 'BRAIN-PC',
    peers: [
      {
        nodeId: 'd31ae2a9',
        name: 'ATR57',
        kind: 'box',
        online: true,
        certVerified: true,
        revoked: false,
        os: 'Windows',
        sessionCount: 2,
        needsAttention: false,
      },
      {
        nodeId: '58fd4396',
        name: 'Browser',
        kind: 'browser',
        online: true,
        certVerified: true,
        revoked: false,
        sessionCount: 0,
        needsAttention: false,
      },
      {
        nodeId: 'c3118b36',
        name: 'Browser',
        kind: 'browser',
        online: true,
        certVerified: true,
        revoked: false,
        sessionCount: 0,
        needsAttention: false,
      },
      {
        nodeId: '7f3580a8',
        name: 'jomacneo',
        kind: 'box',
        online: true,
        certVerified: true,
        revoked: false,
        os: 'macOS',
        sessionCount: 0,
        needsAttention: false,
      },
    ],
    issues: [],
    ...overrides,
  };
}

describe('Link settings view model', () => {
  it('lists this machine plus box peers and counts online browsers separately', () => {
    const summary = partitionLinkPeers(createSnapshot());

    expect(summary.machines.map((m) => m.name)).toEqual(['Brain', 'ATR57', 'jomacneo']);
    expect(summary.machines[0]).toMatchObject({
      name: 'Brain',
      isSelf: true,
      online: true,
      activeTunnels: 1,
    });
    expect(summary.onlineMachineCount).toBe(3);
    expect(summary.onlineBrowserCount).toBe(2);
    expect(summary.visibleIssues).toEqual([]);
  });

  it('hides machines and suppresses not_enrolled info issue when not linked', () => {
    const summary = partitionLinkPeers(
      createSnapshot({
        enrolled: false,
        issues: [{ code: 'not_enrolled', severity: 'info', message: 'Not enrolled' }],
      }),
    );

    expect(summary.machines).toEqual([]);
    expect(summary.visibleIssues).toEqual([]);
  });

  it('shows only the matching controls for locked, unlocked, enrolled, and remote states', () => {
    expect(resolveLinkPanelVisibility({ enrolled: true, unlocked: false, isRemote: false })).toEqual(
      {
        showMachines: true,
        showReadonlyPolicy: true,
        showRemoteNote: false,
        showLockGate: true,
        showJoinForm: false,
        showEnrolledControls: false,
      },
    );

    expect(resolveLinkPanelVisibility({ enrolled: true, unlocked: true, isRemote: false })).toEqual({
      showMachines: true,
      showReadonlyPolicy: false,
      showRemoteNote: false,
      showLockGate: false,
      showJoinForm: false,
      showEnrolledControls: true,
    });

    expect(resolveLinkPanelVisibility({ enrolled: false, unlocked: true, isRemote: false })).toEqual(
      {
        showMachines: false,
        showReadonlyPolicy: false,
        showRemoteNote: false,
        showLockGate: false,
        showJoinForm: true,
        showEnrolledControls: false,
      },
    );

    expect(resolveLinkPanelVisibility({ enrolled: true, unlocked: true, isRemote: true })).toEqual({
      showMachines: true,
      showReadonlyPolicy: true,
      showRemoteNote: true,
      showLockGate: false,
      showJoinForm: false,
      showEnrolledControls: false,
    });
  });
});
