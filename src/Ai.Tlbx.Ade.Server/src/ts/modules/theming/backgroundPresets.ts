import { ASSET_VERSION } from '../../constants';
import type { ThemeName } from '../../types';

export type BuiltInBackgroundPresetId = 'alpine-dusk' | 'studio-slate' | 'morning-mist';

export interface BuiltInBackgroundPreset {
  id: BuiltInBackgroundPresetId;
  fileName: string;
  labelKey: string;
  fallbackLabel: string;
  recommendedTheme: ThemeName;
}

export const BUILT_IN_BACKGROUND_PRESETS: readonly BuiltInBackgroundPreset[] = [
  {
    id: 'alpine-dusk',
    fileName: 'alpine-dusk.webp',
    labelKey: 'settings.appearance.presetAlpineDusk',
    fallbackLabel: 'Alpine Dusk',
    recommendedTheme: 'dark',
  },
  {
    id: 'studio-slate',
    fileName: 'studio-slate.webp',
    labelKey: 'settings.appearance.presetStudioSlate',
    fallbackLabel: 'Studio Slate',
    recommendedTheme: 'dim',
  },
  {
    id: 'morning-mist',
    fileName: 'morning-mist.webp',
    labelKey: 'settings.appearance.presetMorningMist',
    fallbackLabel: 'Morning Mist',
    recommendedTheme: 'light',
  },
] as const;

const PRESET_MAP = new Map<string, BuiltInBackgroundPreset>(
  BUILT_IN_BACKGROUND_PRESETS.map((preset) => [preset.id, preset]),
);

export function getBuiltInBackgroundPreset(
  presetId: string | null | undefined,
): BuiltInBackgroundPreset | null {
  if (!presetId) {
    return null;
  }

  return PRESET_MAP.get(presetId.trim().toLowerCase()) ?? null;
}

export function getBuiltInBackgroundUrl(presetId: BuiltInBackgroundPresetId): string {
  const preset = PRESET_MAP.get(presetId);
  const fileName = preset ? preset.fileName : `${presetId}.webp`;
  return `/img/backgrounds/${fileName}?v=${encodeURIComponent(ASSET_VERSION)}`;
}
