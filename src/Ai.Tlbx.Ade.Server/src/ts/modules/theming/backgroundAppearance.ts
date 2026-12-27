/**
 * Background Appearance Module
 *
 * Applies wallpaper and pane transparency without fading text content.
 */

import type { MidTermSettingsPublic } from '../../types';
import { getCssThemePalette } from './cssThemes';
import { getBuiltInBackgroundPreset, getBuiltInBackgroundUrl } from './backgroundPresets';
import {
  isMobileBackgroundSuppressed,
  isMobilePresentationContext,
  shouldRenderBackgroundImage,
} from './backgroundVisibility';
import { getTerminalThemeByName } from './terminalColorSchemes';
import { createReadingPalette, READING_COLOR_KEYS } from './readingPalette';

const BACKGROUND_VARS_STYLE_ID = 'tlbx-background-vars';

const UI_BACKGROUND_VARIABLES: Array<{ name: string; boost?: number }> = [
  { name: '--bg-primary', boost: 0.16 },
  { name: '--bg-elevated', boost: 0.22 },
  { name: '--bg-sidebar', boost: 0.22 },
  { name: '--bg-surface', boost: 0.28 },
  { name: '--bg-input', boost: 0.28 },
  { name: '--bg-dropdown', boost: 0.28 },
  { name: '--bg-hover', boost: 0.34 },
  { name: '--bg-active', boost: 0.4 },
  { name: '--bg-session-hover', boost: 0.32 },
  { name: '--bg-session-active', boost: 0.38 },
  { name: '--bg-settings', boost: 0.22 },
  { name: '--bg-tertiary', boost: 0.22 },
];

const OPAQUE_SURFACE_VARIABLES: Array<{ name: string; source: string }> = [
  { name: '--bg-primary-opaque', source: '--bg-primary' },
  { name: '--bg-elevated-opaque', source: '--bg-elevated' },
  { name: '--bg-sidebar-opaque', source: '--bg-sidebar' },
  { name: '--bg-settings-opaque', source: '--bg-settings' },
  { name: '--bg-dropdown-opaque', source: '--bg-dropdown' },
  { name: '--bg-session-hover-opaque', source: '--bg-session-hover' },
  { name: '--bg-session-active-opaque', source: '--bg-session-active' },
  { name: '--bg-hover-opaque', source: '--bg-hover' },
  { name: '--bg-active-opaque', source: '--bg-active' },
  { name: '--bg-dialog', source: '--bg-dialog' },
  { name: '--bg-dialog-muted', source: '--bg-dialog-muted' },
  { name: '--bg-dialog-chrome', source: '--bg-dialog-chrome' },
];

const DERIVED_BACKGROUND_VARIABLES: Array<{
  name: string;
  source: string;
  mode: 'ui' | 'terminal';
  response?: number;
}> = [
  { name: '--terminal-canvas-background', source: '--bg-terminal', mode: 'terminal' },
  {
    name: '--command-bay-control-background',
    source: '--bg-terminal',
    mode: 'terminal',
    response: 0.2,
  },
  { name: '--terminal-ui-background', source: '--bg-terminal', mode: 'ui' },
  { name: '--app-chrome-background', source: '--bg-terminal', mode: 'ui', response: 0.25 },
  { name: '--web-preview-pane-background', source: '--bg-primary', mode: 'ui', response: 0.15 },
  {
    name: '--web-preview-pane-chrome-background',
    source: '--bg-elevated',
    mode: 'ui',
    response: 0.15,
  },
  {
    name: '--web-preview-pane-surface-background',
    source: '--bg-surface',
    mode: 'ui',
    response: 0.15,
  },
  { name: '--text-input-background', source: '--bg-input', mode: 'ui', response: 0.2 },
  {
    name: '--sidebar-item-hover-background',
    source: '--bg-session-hover',
    mode: 'ui',
    response: 0.6,
  },
  {
    name: '--sidebar-item-active-background',
    source: '--bg-session-active',
    mode: 'ui',
    response: 0.6,
  },
];

const TERMINAL_SCHEME_BACKGROUND_VARIABLES = new Set([
  '--terminal-canvas-background',
  '--command-bay-control-background',
]);
const BACKGROUND_KEN_BURNS_MIN_SCALE = 1.5;
const BACKGROUND_KEN_BURNS_MAX_SCALE = 3;
const BACKGROUND_KEN_BURNS_MAX_SPEED_PX_PER_SECOND = 120;
const BACKGROUND_KEN_BURNS_REFERENCE_SIZE_PX = 720;
const BACKGROUND_KEN_BURNS_PATH_MULTIPLIER = Math.PI * 2 * 0.46;
const BACKGROUND_KEN_BURNS_PAN_X_FACTOR = 0.24;
const BACKGROUND_KEN_BURNS_PAN_Y_FACTOR = 0.16;

interface RgbColor {
  r: number;
  g: number;
  b: number;
}

export function getBackgroundImageUrl(revision: number): string {
  // Bypass pre-normalization browser caches so existing images reach the migration endpoint.
  return `/api/settings/background-image?v=${encodeURIComponent(`${revision}`)}&encoding=2`;
}

export function resolveActiveBackgroundImageUrl(
  settings: Pick<
    MidTermSettingsPublic,
    'backgroundImagePreset' | 'backgroundImageFileName' | 'backgroundImageRevision'
  >,
): string | null {
  const preset = getBuiltInBackgroundPreset(settings.backgroundImagePreset);
  if (preset) {
    return getBuiltInBackgroundUrl(preset.id);
  }

  if (settings.backgroundImageFileName && settings.backgroundImageRevision > 0) {
    return getBackgroundImageUrl(settings.backgroundImageRevision);
  }

  return null;
}

function getOrCreateBackgroundStyleElement(): HTMLStyleElement {
  let styleEl = document.getElementById(BACKGROUND_VARS_STYLE_ID) as HTMLStyleElement | null;
  if (!styleEl) {
    styleEl = document.createElement('style');
    styleEl.id = BACKGROUND_VARS_STYLE_ID;
    // Insert strictly before any mod stylesheets so unlayered UI Mods always win
    // over both @layer tlbx-theme and @layer tlbx-background without needing !important.
    const firstModEl =
      document.head.querySelector('link[data-tlbx-mod-style]') ??
      document.getElementById('tlbx-mod-setting-vars');
    if (firstModEl) {
      document.head.insertBefore(styleEl, firstModEl);
    } else {
      document.head.appendChild(styleEl);
    }
  }
  return styleEl;
}

function resolveEffectiveTransparency(
  rawValue: number,
  mobilePresentation: boolean,
  mobileSuppressed: boolean,
  hasImage: boolean,
): number {
  if (mobileSuppressed) return 0;
  if (mobilePresentation) return hasImage ? clamp(rawValue, 0, 82) : 0;
  return clamp(rawValue, 0, 100);
}

function appendTranslucentSurfaceDeclarations(
  pushVar: (name: string, value: string) => void,
  palette: Record<string, string>,
  terminalBackgroundColor: string,
  uiTransparency: number,
  terminalTransparency: number,
): void {
  const uiBaseAlpha = Math.max(0, 1 - uiTransparency / 100);
  applyWorkspaceReading(pushVar, palette, uiBaseAlpha);

  for (const variable of OPAQUE_SURFACE_VARIABLES) {
    const value = palette[variable.source];
    if (value) {
      pushVar(variable.name, value);
    }
  }

  for (const variable of UI_BACKGROUND_VARIABLES) {
    const rgb = parseColor(palette[variable.name]);
    if (!rgb) {
      continue;
    }

    const alpha = clamp(uiBaseAlpha * (1 + (variable.boost ?? 0)), 0, 1);
    pushVar(variable.name, toRgba(rgb, alpha));
  }

  for (const variable of DERIVED_BACKGROUND_VARIABLES) {
    const value = TERMINAL_SCHEME_BACKGROUND_VARIABLES.has(variable.name)
      ? terminalBackgroundColor
      : palette[variable.source];
    const rgb = parseColor(value);
    if (!rgb) {
      continue;
    }

    const transparency = variable.mode === 'terminal' ? terminalTransparency : uiTransparency;
    pushVar(variable.name, toRgba(rgb, transparencyToAlpha(transparency, variable.response ?? 1)));
  }
}

export function applyBackgroundAppearance(settings: MidTermSettingsPublic): void {
  const palette = getCssThemePalette(settings.theme);
  const terminalBackgroundColor = getTerminalBackgroundColor(settings, palette);
  const hasImage = shouldRenderBackgroundImage(settings);
  const activeImageUrl = hasImage ? resolveActiveBackgroundImageUrl(settings) : null;
  const mobileSuppressed = isMobileBackgroundSuppressed(settings);
  const mobilePresentation = isMobilePresentationContext();
  const uiTransparency = resolveEffectiveTransparency(
    settings.uiTransparency,
    mobilePresentation,
    mobileSuppressed,
    hasImage,
  );
  const terminalTransparency = resolveEffectiveTransparency(
    settings.terminalTransparency ?? settings.uiTransparency,
    mobilePresentation,
    mobileSuppressed,
    hasImage,
  );
  const declarations: string[] = [];
  const pushVar = (name: string, value: string): void => {
    declarations.push(`  ${name}: ${value};`);
  };

  if (hasImage || uiTransparency > 0 || terminalTransparency > 0) {
    appendTranslucentSurfaceDeclarations(
      pushVar,
      palette,
      terminalBackgroundColor,
      uiTransparency,
      terminalTransparency,
    );
  }

  pushVar('--app-background-image', activeImageUrl ? `url("${activeImageUrl}")` : 'none');
  pushVar('--app-background-size', 'cover');
  pushVar('--app-background-repeat', 'no-repeat');
  pushVar('--app-background-position', 'center center');
  syncBackgroundKenBurnsEffect(pushVar, settings, hasImage);

  const styleEl = getOrCreateBackgroundStyleElement();
  styleEl.textContent = `@layer tlbx-background {\n:root {\n${declarations.join('\n')}\n}\n}`;

  document.body.classList.toggle('has-app-background', hasImage);
  document.body.classList.toggle(
    'hide-app-background-on-mobile',
    isMobileBackgroundSuppressed(settings),
  );
  document.body.classList.toggle('opaque-terminal-surfaces', terminalTransparency === 0);
}

function applyWorkspaceReading(
  pushVar: (name: string, value: string) => void,
  palette: Record<string, string>,
  uiBaseAlpha: number,
): void {
  const readingColors: Record<string, RgbColor> = {};
  for (const key of [
    ...READING_COLOR_KEYS,
    '--bg-primary',
    '--bg-elevated',
    '--bg-input',
    '--bg-active',
    '--bg-hover',
  ]) {
    const color = parseColor(palette[key]);
    if (color) readingColors[key] = color;
  }
  const reading = createReadingPalette(readingColors, uiBaseAlpha);
  const readingBase = readingColors['--bg-primary'];
  const readingChrome = readingColors['--bg-elevated'];
  if (readingBase) pushVar('--workspace-reading-background', toRgba(readingBase, reading.alpha));
  if (readingChrome)
    pushVar(
      '--workspace-reading-chrome-background',
      toRgba(readingChrome, Math.max(reading.alpha, Math.min(1, uiBaseAlpha * 1.22))),
    );
  for (const [key, color] of Object.entries(reading.colors))
    pushVar('--workspace-reading' + key.slice(1), toRgba(color, 1));
}

function getTerminalBackgroundColor(
  settings: MidTermSettingsPublic,
  palette: Record<string, string>,
): string {
  const colorScheme = settings.terminalColorScheme;
  const themeName = colorScheme === 'auto' ? settings.theme : colorScheme;
  const terminalTheme = getTerminalThemeByName(settings, themeName);
  if (terminalTheme) {
    return terminalTheme.background;
  }

  const fallbackBackground = palette['--bg-terminal'];
  return fallbackBackground || '#000000';
}

function parseColor(value: string | undefined): RgbColor | null {
  if (!value) return null;

  const trimmed = value.trim();
  if (trimmed.startsWith('#')) {
    return parseHexColor(trimmed);
  }

  const rgbMatch = trimmed.match(/rgba?\(([^)]+)\)/i);
  if (!rgbMatch) {
    return null;
  }

  const parts = rgbMatch[1]?.split(',').map((part) => Number.parseFloat(part.trim()));
  if (!parts || parts.length < 3) {
    return null;
  }

  const r = parts[0];
  const g = parts[1];
  const b = parts[2];
  if (
    r === undefined ||
    g === undefined ||
    b === undefined ||
    ![r, g, b].every((part) => Number.isFinite(part))
  ) {
    return null;
  }

  return { r, g, b };
}

function parseHexColor(value: string): RgbColor | null {
  const hex = value.slice(1);
  if (hex.length === 3) {
    const [r, g, b] = hex.split('');
    if (!r || !g || !b) return null;
    return {
      r: Number.parseInt(r + r, 16),
      g: Number.parseInt(g + g, 16),
      b: Number.parseInt(b + b, 16),
    };
  }

  if (hex.length === 6 || hex.length === 8) {
    return {
      r: Number.parseInt(hex.slice(0, 2), 16),
      g: Number.parseInt(hex.slice(2, 4), 16),
      b: Number.parseInt(hex.slice(4, 6), 16),
    };
  }

  return null;
}

function toRgba(color: RgbColor, alpha: number): string {
  return `rgba(${Math.round(color.r)}, ${Math.round(color.g)}, ${Math.round(color.b)}, ${alpha.toFixed(3)})`;
}

function transparencyToAlpha(transparency: number, response: number): number {
  return clamp(1 - (clamp(transparency, 0, 100) / 100) * response, 0, 1);
}

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value));
}

function syncBackgroundKenBurnsEffect(
  pushVar: (name: string, value: string) => void,
  settings: MidTermSettingsPublic,
  hasImage: boolean,
): void {
  const enabled = hasImage && settings.backgroundKenBurnsEnabled;
  const scale = enabled
    ? clamp(
        settings.backgroundKenBurnsZoomPercent / 100,
        BACKGROUND_KEN_BURNS_MIN_SCALE,
        BACKGROUND_KEN_BURNS_MAX_SCALE,
      )
    : 1;
  const speedPxPerSecond = clamp(
    settings.backgroundKenBurnsSpeedPxPerSecond,
    0,
    BACKGROUND_KEN_BURNS_MAX_SPEED_PX_PER_SECOND,
  );
  const overflow = Math.max(0, scale - 1);
  const panXPercent = overflow * BACKGROUND_KEN_BURNS_PAN_X_FACTOR * 100;
  const panYPercent = overflow * BACKGROUND_KEN_BURNS_PAN_Y_FACTOR * 100;

  pushVar('--app-background-transform', `translate3d(0px, 0px, 0) scale(${scale.toFixed(3)})`);
  pushVar('--app-background-ken-burns-scale', scale.toFixed(3));
  pushVar('--app-background-ken-burns-pan-x', `${panXPercent.toFixed(3)}%`);
  pushVar('--app-background-ken-burns-pan-y', `${panYPercent.toFixed(3)}%`);

  const kenBurnsActive = enabled && speedPxPerSecond > 0;
  if (typeof document !== 'undefined') {
    document.body.classList.toggle('app-bg-ken-burns-active', kenBurnsActive);
  }

  if (!kenBurnsActive) {
    pushVar('--app-background-animation', 'none');
    return;
  }

  pushVar(
    '--app-background-animation',
    `tlbx-app-background-ken-burns ${computeBackgroundKenBurnsDurationSeconds(scale, speedPxPerSecond).toFixed(3)}s linear infinite`,
  );
}

function computeBackgroundKenBurnsDurationSeconds(scale: number, speedPxPerSecond: number): number {
  if (speedPxPerSecond <= 0) {
    return 0;
  }

  const travelDistancePx =
    getBackgroundKenBurnsReferenceSizePx() *
    Math.max(0, scale - 1) *
    BACKGROUND_KEN_BURNS_PATH_MULTIPLIER;
  return clamp(travelDistancePx / speedPxPerSecond, 0.1, 86400);
}

function getBackgroundKenBurnsReferenceSizePx(): number {
  return BACKGROUND_KEN_BURNS_REFERENCE_SIZE_PX;
}
