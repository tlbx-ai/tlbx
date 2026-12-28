import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { applyModRuntimeSnapshot, onModRuntimeChange, getMountedModErrors } from './modRuntime';
vi.mock('../theming/themes', () => ({
  applyXtermThemeToTerminals: vi.fn(),
  setModTerminalThemeOverrides: vi.fn(),
}));
vi.mock('../logging', () => ({ createLogger: () => ({ error: vi.fn() }) }));
it('enables scripts after styles-only, retries a failed revision and arms the watchdog only at boot', async () => {
  let mode = 'styles-only';
  const watchdog = vi.fn();
  vi.stubGlobal('window', {
    sessionStorage: { setItem: watchdog, removeItem: vi.fn() },
    localStorage: { getItem: () => mode },
    location: { origin: 'https://test.local' },
  });
  vi.stubGlobal('CSS', { escape: String });
  vi.stubGlobal('document', {
    querySelectorAll: () => [],
    head: { querySelectorAll: () => [] },
    getElementById: () => null,
  });
  vi.stubGlobal('fetch', vi.fn());
  const item = {
    id: 'theme',
    revision: 1,
    styles: [],
    settings: {},
    slots: [],
    scripts: ['../bad'],
  };
  const apply = () =>
    new Promise<void>((resolve) => {
      const stop = onModRuntimeChange(() => {
        stop();
        resolve();
      });
      applyModRuntimeSnapshot({ revision: 1, allowScriptMods: true, activeMods: [item] } as never);
    });
  await apply();
  expect(getMountedModErrors().size).toBe(0);
  mode = 'default';
  await apply();
  expect(getMountedModErrors().has('theme')).toBe(true);
  item.scripts = [];
  await apply();
  expect(getMountedModErrors().size).toBe(0);
  expect(watchdog).toHaveBeenCalledTimes(1);
});
