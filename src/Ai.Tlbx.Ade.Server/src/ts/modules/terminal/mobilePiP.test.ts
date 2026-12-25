import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { MidTermSettingsPublic } from '../../api/types';

vi.mock('../sidebar/heatIndicator', () => ({
  getDisplayedSessionHeat: () => 0,
  getSessionHeat: () => 0,
}));
vi.mock('../i18n', () => ({ t: (key: string) => key }));

const setActionHandler = vi.fn();
const requestWindow = vi.fn();
let visibilityState = 'visible';
let onVisibilityChange: () => void = () => {};

function settings(enabled?: boolean): MidTermSettingsPublic {
  return { mobilePictureInPicture: enabled } as MidTermSettingsPublic;
}

async function initAsync() {
  const stores = await import('../../stores');
  const pip = await import('./mobilePiP');
  pip.initMobilePiP();
  return stores.$currentSettings;
}

function hidePage(): void {
  visibilityState = 'hidden';
  onVisibilityChange();
}

describe('mobile picture-in-picture setting', () => {
  beforeEach(() => {
    vi.resetModules();
    vi.clearAllMocks();
    visibilityState = 'visible';
    requestWindow.mockRejectedValue(new Error('no window in tests'));
    vi.stubGlobal('navigator', { maxTouchPoints: 1, mediaSession: { setActionHandler } });
    vi.stubGlobal('window', {
      matchMedia: () => ({ matches: true, addEventListener: vi.fn() }),
      addEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
      documentPictureInPicture: { window: null, requestWindow },
    });
    vi.stubGlobal('document', {
      documentElement: { dataset: {} },
      get visibilityState() {
        return visibilityState;
      },
      addEventListener: (type: string, handler: () => void) => {
        if (type === 'visibilitychange') onVisibilityChange = handler;
      },
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it.each([undefined, false])('stays off when the setting is %s', async (value) => {
    const $settings = await initAsync();
    $settings.set(settings(value));
    hidePage();

    expect(setActionHandler).not.toHaveBeenCalled();
    expect(requestWindow).not.toHaveBeenCalled();
  });

  it('opens when enabled and stops as soon as it is disabled', async () => {
    const $settings = await initAsync();
    $settings.set(settings(true));
    expect(setActionHandler).toHaveBeenLastCalledWith(
      'enterpictureinpicture',
      expect.any(Function),
    );
    hidePage();
    expect(requestWindow).toHaveBeenCalledTimes(1);

    $settings.set(settings(false));
    expect(setActionHandler).toHaveBeenLastCalledWith('enterpictureinpicture', null);
    hidePage();
    expect(requestWindow).toHaveBeenCalledTimes(1);
  });
});
