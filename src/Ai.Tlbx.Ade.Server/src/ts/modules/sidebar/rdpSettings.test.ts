import { beforeEach, describe, expect, it, vi } from 'vitest';
import { decodePcm16LeToChannels, protocolVolumeToGain } from './rdpAudio';
import {
  DEFAULT_RDP_SETTINGS,
  RDP_PERF_DISABLE_CURSOR_SHADOW,
  RDP_PERF_DISABLE_FULLWINDOWDRAG,
  RDP_PERF_DISABLE_MENUANIMATIONS,
  RDP_PERF_DISABLE_WALLPAPER,
  RDP_PERF_ENABLE_DESKTOP_COMPOSITION,
  RDP_PERF_ENABLE_FONT_SMOOTHING,
  computeRdpPerformanceFlags,
  bindRdpSettingsPanel,
  formatRdpSettingsSummary,
  loadRdpSettings,
  normalizeRdpSettings,
  saveRdpSettings,
} from './rdpSettings';

describe('rdpSettings', () => {
  const store = new Map<string, string>();

  beforeEach(() => {
    store.clear();
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => store.get(key) ?? null,
      setItem: (key: string, value: string) => {
        store.set(key, value);
      },
    });
  });

  it('defaults to low-bandwidth 24-bit settings with animations off and audio on', () => {
    const defaults = loadRdpSettings();
    expect(defaults).toEqual(DEFAULT_RDP_SETTINGS);
    expect(defaults.colorDepth).toBe(24);
    expect(defaults.animations).toBe(false);
    expect(defaults.wallpaper).toBe(false);
    expect(defaults.fontSmoothing).toBe(true);
    expect(defaults.h264).toBe(true);
    expect(defaults.audioPlayback).toBe(true);

    const flags = computeRdpPerformanceFlags(defaults);
    expect(flags & RDP_PERF_DISABLE_WALLPAPER).not.toBe(0);
    expect(flags & RDP_PERF_DISABLE_FULLWINDOWDRAG).not.toBe(0);
    expect(flags & RDP_PERF_DISABLE_MENUANIMATIONS).not.toBe(0);
    expect(flags & RDP_PERF_DISABLE_CURSOR_SHADOW).not.toBe(0);
    expect(flags & RDP_PERF_ENABLE_FONT_SMOOTHING).not.toBe(0);
    expect(flags & RDP_PERF_ENABLE_DESKTOP_COMPOSITION).toBe(0);
  });

  it('enables desktop composition and clears animation-disable flags when animations are enabled', () => {
    const flags = computeRdpPerformanceFlags({
      ...DEFAULT_RDP_SETTINGS,
      animations: true,
      wallpaper: true,
      fontSmoothing: false,
    });
    expect(flags & RDP_PERF_DISABLE_WALLPAPER).toBe(0);
    expect(flags & RDP_PERF_DISABLE_MENUANIMATIONS).toBe(0);
    expect(flags & RDP_PERF_DISABLE_FULLWINDOWDRAG).toBe(0);
    expect(flags & RDP_PERF_DISABLE_CURSOR_SHADOW).toBe(0);
    expect(flags & RDP_PERF_ENABLE_FONT_SMOOTHING).toBe(0);
    expect(flags & RDP_PERF_ENABLE_DESKTOP_COMPOSITION).not.toBe(0);
  });

  it('persists settings and falls back safely on invalid values', () => {
    saveRdpSettings({
      colorDepth: 16,
      animations: true,
      wallpaper: false,
      fontSmoothing: true,
      h264: false,
      audioPlayback: false,
    });
    expect(loadRdpSettings()).toEqual({
      colorDepth: 16,
      animations: true,
      wallpaper: false,
      fontSmoothing: true,
      h264: false,
      audioPlayback: false,
    });
    expect(formatRdpSettingsSummary(loadRdpSettings())).toBe('16-bit · Animations · Audio off');

    expect(normalizeRdpSettings({ colorDepth: 99, animations: 'yes' })).toEqual(
      DEFAULT_RDP_SETTINGS,
    );
  });

  it('syncs and persists changes through the Settings panel controls', () => {
    const listeners = new Map<string, () => void>();
    const makeControl = (id: string, value = '', checked = false) => ({
      id,
      value,
      checked,
      dataset: {} as Record<string, string>,
      addEventListener: (_event: string, cb: () => void) => {
        listeners.set(id, cb);
      },
    });
    const controls = new Map([
      ['setting-rdp-color-depth', makeControl('setting-rdp-color-depth', '24')],
      ['setting-rdp-animations', makeControl('setting-rdp-animations')],
      ['setting-rdp-wallpaper', makeControl('setting-rdp-wallpaper')],
      ['setting-rdp-font-smoothing', makeControl('setting-rdp-font-smoothing')],
      ['setting-rdp-h264', makeControl('setting-rdp-h264')],
      ['setting-rdp-audio-playback', makeControl('setting-rdp-audio-playback')],
    ]);
    vi.stubGlobal('document', {
      getElementById: (id: string) => controls.get(id) ?? null,
    });

    bindRdpSettingsPanel();
    expect(controls.get('setting-rdp-color-depth')?.value).toBe('24');
    expect(controls.get('setting-rdp-animations')?.checked).toBe(false);
    expect(controls.get('setting-rdp-audio-playback')?.checked).toBe(true);

    controls.get('setting-rdp-color-depth')!.value = '32';
    controls.get('setting-rdp-animations')!.checked = true;
    controls.get('setting-rdp-audio-playback')!.checked = false;
    listeners.get('setting-rdp-color-depth')?.();

    expect(loadRdpSettings()).toEqual({
      colorDepth: 32,
      animations: true,
      wallpaper: false,
      fontSmoothing: true,
      h264: true,
      audioPlayback: false,
    });
  });
});

describe('rdpAudio helpers', () => {
  it('decodes interleaved stereo 16-bit little-endian PCM accurately', () => {
    const buf = new ArrayBuffer(8);
    const view = new DataView(buf);
    view.setInt16(0, 16384, true); // frame 0 left = +0.5
    view.setInt16(2, -16384, true); // frame 0 right = -0.5
    view.setInt16(4, 0, true); // frame 1 left = 0
    view.setInt16(6, -32768, true); // frame 1 right = -1.0

    const channels = decodePcm16LeToChannels(new Uint8Array(buf), 2);
    expect(channels).toHaveLength(2);
    expect(channels[0]![0]).toBeCloseTo(0.5, 5);
    expect(channels[1]![0]).toBeCloseTo(-0.5, 5);
    expect(channels[0]![1]).toBeCloseTo(0, 5);
    expect(channels[1]![1]).toBeCloseTo(-1, 5);
  });

  it('maps logarithmic protocol volume levels cleanly to [0..1]', () => {
    expect(protocolVolumeToGain(0, 0)).toBe(0);
    expect(protocolVolumeToGain(1, 1)).toBe(1);
    const half = protocolVolumeToGain(0.5, 0.5);
    expect(half).toBeGreaterThan(0);
    expect(half).toBeLessThan(0.5);
  });
});
