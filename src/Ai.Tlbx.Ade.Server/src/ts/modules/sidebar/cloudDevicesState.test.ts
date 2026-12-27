import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  getActiveCloudSessions,
  getSidebarCloudDevices,
  initSidebarCloudDevices,
  isCloudSessionActive,
  isSidebarCloudDeviceExpanded,
  prepareCloudSessionLaunch,
  refreshSidebarCloudDevices,
  resetSidebarCloudDevicesForTests,
  toggleSidebarCloudDevice,
} from './cloudDevicesState';

describe('cloudDevicesState', () => {
  beforeEach(() => {
    const store = new Map<string, string>();
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => store.get(key) ?? null,
      setItem: (key: string, value: string) => {
        store.set(key, value);
      },
      removeItem: (key: string) => {
        store.delete(key);
      },
      clear: () => {
        store.clear();
      },
    });
    resetSidebarCloudDevicesForTests();
  });

  afterEach(() => {
    resetSidebarCloudDevicesForTests();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('loads cloud devices from API and auto-expands devices that have sessions', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(
        JSON.stringify({
          enabled: true,
          refreshedAtUtc: '2026-12-26T15:00:00Z',
          devices: [
            {
              id: 'anthropic',
              name: 'Anthropic Cloud',
              providerLabel: 'Anthropic',
              badge: 'CLOUD',
              cliName: 'claude',
              online: true,
              authMode: 'subscription',
              supportsCreate: true,
              supportsAttach: true,
              supportsTeleport: true,
              supportsBrowse: false,
              supportsLiveList: false,
              sessions: [
                {
                  id: 'cloud-anthropic-1',
                  providerId: 'anthropic',
                  externalId: 'session_123',
                  title: 'Refactor auth',
                  status: 'running',
                  source: 'tracked',
                  updatedAtUtc: '2026-12-26T15:00:00Z',
                },
              ],
            },
            {
              id: 'openai',
              name: 'OpenAI Cloud',
              providerLabel: 'OpenAI',
              badge: 'CLOUD',
              cliName: 'codex',
              online: true,
              authMode: 'subscription',
              supportsCreate: true,
              supportsAttach: true,
              supportsTeleport: false,
              supportsBrowse: true,
              supportsLiveList: false,
              sessions: [],
            },
          ],
        }),
        { status: 200, headers: { 'Content-Type': 'application/json' } },
      ),
    );

    await refreshSidebarCloudDevices(true);

    const devices = getSidebarCloudDevices();
    expect(devices).toHaveLength(2);
    expect(devices[0]?.badge).toBe('CLOUD');
    expect(isSidebarCloudDeviceExpanded('anthropic')).toBe(true);
    expect(isSidebarCloudDeviceExpanded('openai')).toBe(false);

    toggleSidebarCloudDevice('anthropic');
    expect(isSidebarCloudDeviceExpanded('anthropic')).toBe(false);

    // Expanding a cloud device automatically triggers a forced refresh (auto-discovery).
    const fetchSpy = vi.spyOn(globalThis, 'fetch');
    toggleSidebarCloudDevice('openai');
    expect(isSidebarCloudDeviceExpanded('openai')).toBe(true);
    expect(fetchSpy).toHaveBeenCalledWith(
      '/api/cloud/devices?refresh=true',
      expect.objectContaining({ cache: 'no-store' }),
    );
  });

  it('clears devices when disabled by air-gapped policy (HTTP 403)', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('', { status: 403 }));
    await refreshSidebarCloudDevices(true);
    expect(getSidebarCloudDevices()).toEqual([]);
  });

  it('skips redundant onChange notifications when polled payload is unchanged', async () => {
    vi.stubGlobal('window', {
      setInterval: vi.fn(() => 1),
      clearInterval: vi.fn(),
    });
    const payload = JSON.stringify({ enabled: true, refreshedAtUtc: 't1', devices: [] });
    vi.spyOn(globalThis, 'fetch').mockImplementation(() =>
      Promise.resolve(
        new Response(payload, { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    );
    const onChange = vi.fn();
    initSidebarCloudDevices(onChange);
    await Promise.resolve();
    await refreshSidebarCloudDevices(true);
    await refreshSidebarCloudDevices(true);
    expect(onChange).toHaveBeenCalledTimes(1);
  });

  it('surfaces backend error detail from prepareCloudSessionLaunch', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(JSON.stringify({ error: 'API key only is not supported' }), {
        status: 409,
        headers: { 'Content-Type': 'application/json' },
      }),
    );

    await expect(
      prepareCloudSessionLaunch('openai', { action: 'create', prompt: 'test' }),
    ).rejects.toThrow('API key only is not supported');
  });

  it('filters sidebar cloud sessions to active or open local sessions only', () => {
    const running = {
      id: 'anthropic:1',
      providerId: 'anthropic',
      title: 'Active run',
      status: 'running',
      source: 'live',
      updatedAtUtc: '2026-12-27T11:00:00Z',
    };
    const queued = {
      id: 'openai:2',
      providerId: 'openai',
      title: 'Queued task',
      status: 'queued',
      source: 'live',
      updatedAtUtc: '2026-12-27T11:00:00Z',
    };
    const idle = {
      id: 'anthropic:3',
      providerId: 'anthropic',
      title: 'Idle thread',
      status: 'idle',
      source: 'live',
      updatedAtUtc: '2026-12-27T11:00:00Z',
    };
    const completed = {
      id: 'openai:4',
      providerId: 'openai',
      title: 'Finished task',
      status: 'completed',
      source: 'live',
      updatedAtUtc: '2026-12-27T11:00:00Z',
    };
    const linked = {
      id: 'openai:5',
      providerId: 'openai',
      title: 'Open local terminal',
      status: 'tracked',
      source: 'tracked',
      localSessionId: 'local-1',
      updatedAtUtc: '2026-12-27T11:00:00Z',
    };

    expect(isCloudSessionActive(running)).toBe(true);
    expect(isCloudSessionActive(queued)).toBe(true);
    expect(isCloudSessionActive(idle)).toBe(false);
    expect(isCloudSessionActive(completed)).toBe(false);
    expect(isCloudSessionActive(linked)).toBe(false);
    expect(isCloudSessionActive(linked, (s) => s.localSessionId === 'local-1')).toBe(true);

    const active = getActiveCloudSessions(
      {
        id: 'anthropic',
        name: 'Anthropic Cloud',
        providerLabel: 'Anthropic',
        badge: 'CLOUD',
        cliName: 'claude',
        online: true,
        authMode: 'subscription',
        supportsCreate: true,
        supportsAttach: true,
        supportsTeleport: true,
        supportsBrowse: false,
        supportsLiveList: true,
        sessions: [running, queued, idle, completed, linked],
      },
      (s) => s.localSessionId === 'local-1',
    );
    expect(active.map((s) => s.id)).toEqual(['anthropic:1', 'openai:2', 'openai:5']);
  });
});
