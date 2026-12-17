import { describe, expect, it } from 'vitest';
import type { Session } from '../../types';
import {
  buildSelfHealPrompt,
  didUpdateLeaveVersionUnchanged,
  resolveLastUsedAgentProfile,
} from './selfHeal';
import {
  canUpdateTlbx,
  deviceApiUrl,
  summarizeDeviceActions,
  summarizeDeviceHarnessActions,
  summarizeFleetActions,
  type FleetDeviceHealth,
} from './fleet';

function session(id: string, overrides: Partial<Session>): Session {
  return {
    id,
    name: id,
    appServerControlOnly: true,
    profileHint: 'codex',
    createdAt: '2026-12-12T10:00:00Z',
    ...overrides,
  } as Session;
}

describe('System Health self-heal helpers', () => {
  it('detects unchanged version after update when update is still available', () => {
    expect(
      didUpdateLeaveVersionUnchanged({
        beforeVersion: '0.175.0',
        afterVersion: '0.175.0',
        afterUpdateAvailable: true,
      }),
    ).toBe(true);

    expect(
      didUpdateLeaveVersionUnchanged({
        beforeVersion: '0.175.0',
        afterVersion: '0.177.3',
        afterUpdateAvailable: false,
      }),
    ).toBe(false);

    expect(
      didUpdateLeaveVersionUnchanged({
        backendFlag: true,
        beforeVersion: null,
        afterVersion: null,
        afterUpdateAvailable: false,
      }),
    ).toBe(true);
  });

  it('picks the active or most recently used agent controller profile', () => {
    const sessions: Record<string, Session> = {
      s1: session('s1', { profileHint: 'codex', createdAt: '2026-12-12T10:00:00Z' }),
      s2: session('s2', { profileHint: 'antigravity', createdAt: '2026-12-12T11:30:00Z' }),
      s3: session('s3', {
        appServerControlOnly: false,
        profileHint: 'claude',
        createdAt: '2026-12-12T11:59:00Z',
      }),
    };

    expect(resolveLastUsedAgentProfile(sessions, 's1', [])).toBe('codex');
    expect(resolveLastUsedAgentProfile(sessions, 's3', [])).toBe('antigravity');
    expect(resolveLastUsedAgentProfile({}, null, [
      { profile: 'claude', name: 'Claude Code', installed: true, updateAvailable: false },
    ])).toBe('claude');
  });

  it('includes version transition, binary path, command and log tail in self-heal prompt', () => {
    const prompt = buildSelfHealPrompt({
      profile: 'codex',
      harnessName: 'Codex',
      beforeVersion: '0.175.0',
      afterVersion: '0.175.0',
      latestVersion: '0.177.3',
      executablePath: 'C:\\Users\\johan\\AppData\\Roaming\\npm\\codex.cmd',
      updateCommand: 'npm i -g @openai/codex@latest',
      message: 'Updater exited 0, but Codex is still v0.175.0 (expected v0.177.3).',
      output: 'changed 1 package in 2s',
      workspace: 'Q:\\repos\\Jpa',
      reason: 'version_unchanged',
    });

    expect(prompt).toContain('Codex (v0.175.0 -> v0.177.3)');
    expect(prompt).toContain('immer noch v0.175.0');
    expect(prompt).toContain('C:\\Users\\johan\\AppData\\Roaming\\npm\\codex.cmd');
    expect(prompt).toContain('npm i -g @openai/codex@latest');
    expect(prompt).toContain('changed 1 package in 2s');
  });
});

describe('System Health fleet tlbx update helpers', () => {
  it('counts remote tlbx updates in device and fleet action summaries', () => {
    const remote: FleetDeviceHealth = {
      deviceId: 'peer-mac',
      isLocal: false,
      name: 'jomacneo',
      os: 'macOS 27.2',
      online: true,
      version: '12.20.14-dev',
      error: null,
      loading: false,
      report: {
        overallStatus: 'warning',
        tlbxVersion: '12.20.14-dev',
        tlbxLauncherPath: '/usr/local/lib/tlbx/tlbx',
        tlbxUpdateAvailable: true,
        tlbxLatestVersion: '12.21.6-dev',
        checkedAtUtc: '2026-12-17T07:12:04Z',
        harnesses: [],
      },
    };

    expect(canUpdateTlbx(remote)).toBe(true);
    expect(summarizeDeviceHarnessActions(remote)).toEqual({
      repairCount: 0,
      updateCount: 0,
      total: 0,
    });
    expect(summarizeDeviceActions(remote)).toEqual({
      repairCount: 0,
      updateCount: 1,
      total: 1,
    });
    expect(summarizeFleetActions([remote])).toEqual({
      repairCount: 0,
      updateCount: 1,
      total: 1,
    });
    expect(deviceApiUrl(remote.deviceId, '/api/update/apply')).toBe(
      '/api/connect/v3/peer-proxy/peer-mac/api/update/apply',
    );
  });
});
