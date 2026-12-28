import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const showConfirmMock = vi.fn();

vi.mock('../../utils/dialog', () => ({
  showConfirm: (...args: unknown[]) => showConfirmMock(...args),
}));

vi.mock('../i18n', () => ({
  t: (key: string) => key,
}));

describe('nativeAiConsent', () => {
  const storage = new Map<string, string>();
  const listeners = new Map<string, Set<(event: Event) => void>>();
  const dataset: Record<string, string | undefined> = {};

  beforeEach(() => {
    vi.resetModules();
    showConfirmMock.mockReset();
    storage.clear();
    listeners.clear();
    for (const key of Object.keys(dataset)) delete dataset[key];

    vi.stubGlobal('localStorage', {
      getItem: (key: string) => storage.get(key) ?? null,
      setItem: (key: string, value: string) => {
        storage.set(key, value);
      },
      removeItem: (key: string) => {
        storage.delete(key);
      },
      clear: () => {
        storage.clear();
      },
    });
    vi.stubGlobal('document', {
      documentElement: { dataset },
    });
    vi.stubGlobal('window', {
      addEventListener: (type: string, cb: (event: Event) => void) => {
        const set = listeners.get(type) ?? new Set();
        set.add(cb);
        listeners.set(type, set);
      },
      dispatchEvent: (event: Event) => {
        for (const cb of listeners.get(event.type) ?? []) cb(event);
        return !event.defaultPrevented;
      },
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('does not prompt outside native mobile shells', async () => {
    const mod = await import('./nativeAiConsent');
    await mod.requireNativeProviderConsent('antigravity', null);
    expect(showConfirmMock).not.toHaveBeenCalled();
  });

  it('prompts once and persists forever across providers and reloads until revoked', async () => {
    dataset.tlbxAndroid = '1';
    showConfirmMock.mockResolvedValue(true);

    const mod = await import('./nativeAiConsent');
    await mod.requireNativeProviderConsent('antigravity', null);
    expect(showConfirmMock).toHaveBeenCalledTimes(1);
    expect(storage.get('tlbx:native-ai-consent:v1')).toBe('always');

    // Subsequent calls for other providers or audio must not prompt again.
    await mod.requireNativeProviderConsent('codex', null);
    await mod.requireNativeAudioConsent('openai');
    expect(showConfirmMock).toHaveBeenCalledTimes(1);

    // Simulated reload (fresh module instance) still respects the persistent grant.
    vi.resetModules();
    const reloaded = await import('./nativeAiConsent');
    await reloaded.requireNativeProviderConsent('claude', null);
    expect(showConfirmMock).toHaveBeenCalledTimes(1);

    // Revoking from app settings clears both in-memory and localStorage grants.
    const revokeEvent = new Event(reloaded.REVOKE_NATIVE_AI_CONSENT, { cancelable: true });
    window.dispatchEvent(revokeEvent);
    expect(revokeEvent.defaultPrevented).toBe(true);
    expect(storage.get('tlbx:native-ai-consent:v1')).toBeUndefined();

    await reloaded.requireNativeProviderConsent('codex', null);
    expect(showConfirmMock).toHaveBeenCalledTimes(2);
  });

  it('rejects and does not persist when user cancels', async () => {
    dataset.tlbxIos = '1';
    showConfirmMock.mockResolvedValue(false);

    const mod = await import('./nativeAiConsent');
    await expect(mod.requireNativeProviderConsent('codex', null)).rejects.toThrow();
    expect(storage.get('tlbx:native-ai-consent:v1')).toBeUndefined();
  });
});
