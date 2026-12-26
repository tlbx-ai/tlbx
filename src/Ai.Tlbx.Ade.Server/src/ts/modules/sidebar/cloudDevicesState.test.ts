import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  getSidebarCloudDevices,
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
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetSidebarCloudDevicesForTests();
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
});
