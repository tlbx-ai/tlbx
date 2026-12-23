export type RdpColorDepth = 16 | 24 | 32;

export interface RdpSessionSettings {
  colorDepth: RdpColorDepth;
  animations: boolean;
  wallpaper: boolean;
  fontSmoothing: boolean;
  h264: boolean;
  audioPlayback: boolean;
}

// MS-RDPBCGR 2.2.1.11.1.1.1 Extended Info Packet performanceFlags
export const RDP_PERF_DISABLE_WALLPAPER = 0x00000001;
export const RDP_PERF_DISABLE_FULLWINDOWDRAG = 0x00000002;
export const RDP_PERF_DISABLE_MENUANIMATIONS = 0x00000004;
export const RDP_PERF_DISABLE_CURSOR_SHADOW = 0x00000020;
export const RDP_PERF_ENABLE_FONT_SMOOTHING = 0x00000080;
export const RDP_PERF_ENABLE_DESKTOP_COMPOSITION = 0x00000100;

const STORAGE_KEY = 'tlbx-rdp-settings-v1';

export const DEFAULT_RDP_SETTINGS: Readonly<RdpSessionSettings> = Object.freeze({
  colorDepth: 24,
  animations: false,
  wallpaper: false,
  fontSmoothing: true,
  h264: true,
  audioPlayback: true,
});

function normalizeColorDepth(value: unknown): RdpColorDepth {
  return value === 16 || value === 24 || value === 32 ? value : DEFAULT_RDP_SETTINGS.colorDepth;
}

export function normalizeRdpSettings(raw: unknown): RdpSessionSettings {
  if (typeof raw !== 'object' || raw === null) {
    return { ...DEFAULT_RDP_SETTINGS };
  }
  const obj = raw as Record<string, unknown>;
  return {
    colorDepth: normalizeColorDepth(obj.colorDepth),
    animations:
      typeof obj.animations === 'boolean' ? obj.animations : DEFAULT_RDP_SETTINGS.animations,
    wallpaper: typeof obj.wallpaper === 'boolean' ? obj.wallpaper : DEFAULT_RDP_SETTINGS.wallpaper,
    fontSmoothing:
      typeof obj.fontSmoothing === 'boolean'
        ? obj.fontSmoothing
        : DEFAULT_RDP_SETTINGS.fontSmoothing,
    h264: typeof obj.h264 === 'boolean' ? obj.h264 : DEFAULT_RDP_SETTINGS.h264,
    audioPlayback:
      typeof obj.audioPlayback === 'boolean'
        ? obj.audioPlayback
        : DEFAULT_RDP_SETTINGS.audioPlayback,
  };
}

export function loadRdpSettings(): RdpSessionSettings {
  try {
    const stored = localStorage.getItem(STORAGE_KEY);
    if (!stored) return { ...DEFAULT_RDP_SETTINGS };
    return normalizeRdpSettings(JSON.parse(stored));
  } catch {
    return { ...DEFAULT_RDP_SETTINGS };
  }
}

export function saveRdpSettings(settings: RdpSessionSettings): RdpSessionSettings {
  const normalized = normalizeRdpSettings(settings);
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(normalized));
  } catch {
    // Storage may be blocked in restricted browser contexts.
  }
  return normalized;
}

export function computeRdpPerformanceFlags(settings: RdpSessionSettings): number {
  let flags = 0;
  if (!settings.wallpaper) {
    flags |= RDP_PERF_DISABLE_WALLPAPER;
  }
  if (!settings.animations) {
    flags |=
      RDP_PERF_DISABLE_FULLWINDOWDRAG |
      RDP_PERF_DISABLE_MENUANIMATIONS |
      RDP_PERF_DISABLE_CURSOR_SHADOW;
  } else {
    flags |= RDP_PERF_ENABLE_DESKTOP_COMPOSITION;
  }
  if (settings.fontSmoothing) {
    flags |= RDP_PERF_ENABLE_FONT_SMOOTHING;
  }
  return flags;
}

export function formatRdpSettingsSummary(settings: RdpSessionSettings): string {
  const parts = [
    `${settings.colorDepth}-bit`,
    settings.animations ? 'Animations' : 'No animations',
    settings.audioPlayback ? 'Audio on' : 'Audio off',
  ];
  return parts.join(' · ');
}
