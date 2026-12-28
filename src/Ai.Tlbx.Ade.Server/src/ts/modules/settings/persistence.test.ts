import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../terminal/scaling', () => ({}));
vi.mock('../terminal/manager', () => ({}));
vi.mock('../sidebar/voiceSection', () => ({}));
vi.mock('./agentChatAppearance', () => ({}));
vi.mock('../../utils/dialog', () => ({}));
vi.mock('../terminal/ligatures', () => ({}));
vi.mock('../terminal/rgbBackgroundTransparency', () => ({}));
vi.mock('../../state', () => ({
  dom: { settingsView: Object.assign(new EventTarget(), { querySelectorAll: () => [] }) },
  sessionTerminals: new Map(),
}));
vi.mock('./registry', () => {
  const entries = () => [
    { controlId: 'setting-font-size', controlType: 'int', key: 'fontSize', fallbackValue: 14 },
    { key: 'theme', saveStrategy: 'preserve' },
  ];
  return {
    getSettingsRegistryControlEntries: entries,
    getSettingsRegistryWritableEntries: entries,
  };
});
vi.mock('../theming/cssThemes', () => ({ applyCssTheme: vi.fn() }));
vi.mock('../theming/themes', () => ({
  cacheTheme: vi.fn(),
  syncEffectiveXtermThemeDomOverrides: vi.fn(),
  getEffectiveXtermThemeForSettings: vi.fn(),
  resolveEffectiveTerminalMinimumContrastRatio: vi.fn(),
}));
vi.mock('../theming/backgroundAppearance', () => ({
  applyBackgroundAppearance: vi.fn(),
  resolveActiveBackgroundImageUrl: vi.fn(),
}));
vi.mock('../theming/backgroundPresets', () => ({ getBuiltInBackgroundPreset: vi.fn() }));
vi.mock('../theming/backgroundVisibility', () => ({
  hasConfiguredBackgroundImageSource: () => false,
}));
vi.mock('../terminal/fontConfig', () => ({
  buildTerminalFontStack: vi.fn(),
  getBundledTerminalFontFamilies: () => [],
  normalizeTerminalFontWeight: vi.fn(),
  normalizeTerminalLetterSpacing: vi.fn(),
  ensureTerminalFontLoaded: vi.fn(),
  DEFAULT_TERMINAL_FONT_WEIGHT: 400,
  DEFAULT_TERMINAL_FONT_WEIGHT_BOLD: 700,
}));
vi.mock('../terminal/fontSize', () => ({ getEffectiveTerminalFontSize: Number }));
vi.mock('../terminal/webglCellBackgroundAlpha', () => ({
  syncWebglTerminalCellBackgroundAlpha: vi.fn(),
}));
vi.mock('./terminalColorSchemeEditor', () => ({
  syncTerminalColorSchemeOptions: vi.fn(),
  bindTerminalColorSchemeEditor: vi.fn(),
}));
vi.mock('./inlineInputState', () => ({ syncInlineTextInputWrappers: vi.fn() }));
vi.mock('../tabTitle', () => ({ updateTabTitle: vi.fn() }));
vi.mock('../../utils', () => ({ setCookie: vi.fn() }));
vi.mock('../i18n', () => ({ setLocale: vi.fn(), t: String }));
vi.mock('../updating/checker', () => ({ renderUpdatePanel: vi.fn() }));
vi.mock('../logging', () => ({ createLogger: () => ({ error: vi.fn() }) }));
vi.mock('../../api/client', () => ({ updateSettings: vi.fn() }));
import { applyReceivedSettings, bindSettingsAutoSave } from './persistence';
import { updateSettings } from '../../api/client';
import { $currentSettings, $settingsOpen } from '../../stores';
it('rebases debounced font input onto websocket settings and ignores superseded failures', async () => {
  vi.useFakeTimers();
  vi.stubGlobal('HTMLSelectElement', class {});
  vi.stubGlobal('window', Object.assign(new EventTarget(), { setTimeout, clearTimeout }));
  const font = Object.assign(new EventTarget(), { validity: { valid: true }, value: '14' });
  vi.stubGlobal('document', {
    documentElement: { dataset: {}, style: { setProperty: vi.fn(), removeProperty: vi.fn() } },
    querySelectorAll: () => [],
    getElementById: (id: string) => (id === 'setting-font-size' ? font : null),
  });
  let reject!: (e: Error) => void;
  vi.mocked(updateSettings).mockReturnValue(
    new Promise((_, no) => {
      reject = no;
    }),
  );
  $settingsOpen.set(true);
  applyReceivedSettings({ fontSize: 14, theme: 'one' } as never);
  bindSettingsAutoSave();
  font.value = '21';
  font.dispatchEvent(new Event('input'));
  applyReceivedSettings({ fontSize: 14, theme: 'two' } as never);
  expect(font.value).toBe('21');
  await vi.advanceTimersByTimeAsync(150);
  expect(updateSettings).toHaveBeenCalledWith(
    expect.objectContaining({ fontSize: 21, theme: 'two' }),
  );
  applyReceivedSettings({ fontSize: 16, theme: 'three' } as never);
  reject(new Error('late'));
  await vi.advanceTimersByTimeAsync(1);
  expect($currentSettings.get()).toMatchObject({ fontSize: 16, theme: 'three' });
});
