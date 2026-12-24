import type { MidTermSettingsPublic } from '../../types';
import { MOBILE_BREAKPOINT } from '../../constants';
import { getBuiltInBackgroundPreset } from './backgroundPresets';

export function isMobileBackgroundSuppressed(
  settings: Pick<MidTermSettingsPublic, 'hideBackgroundImageOnMobile'> | null | undefined,
): boolean {
  return isMobilePresentationContext() && settings?.hideBackgroundImageOnMobile === true;
}

export function hasConfiguredBackgroundImageSource(
  settings:
    | Pick<
        MidTermSettingsPublic,
        'backgroundImagePreset' | 'backgroundImageFileName' | 'backgroundImageRevision'
      >
    | null
    | undefined,
): boolean {
  if (!settings) {
    return false;
  }

  if (getBuiltInBackgroundPreset(settings.backgroundImagePreset) !== null) {
    return true;
  }

  return Boolean(settings.backgroundImageFileName && settings.backgroundImageRevision > 0);
}

export function shouldRenderBackgroundImage(
  settings:
    | Pick<
        MidTermSettingsPublic,
        | 'backgroundImageEnabled'
        | 'backgroundImagePreset'
        | 'backgroundImageFileName'
        | 'backgroundImageRevision'
        | 'hideBackgroundImageOnMobile'
      >
    | null
    | undefined,
): boolean {
  return Boolean(
    settings?.backgroundImageEnabled &&
    hasConfiguredBackgroundImageSource(settings) &&
    !isMobileBackgroundSuppressed(settings),
  );
}

export function isMobilePresentationContext(): boolean {
  if (typeof window === 'undefined') {
    return false;
  }

  return window.matchMedia(`(max-width: ${MOBILE_BREAKPOINT}px)`).matches;
}
