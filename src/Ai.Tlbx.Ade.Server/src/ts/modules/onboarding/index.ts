import type { MidTermSettingsPublic, ThemeName } from '../../types';
import { updateSettings, type ShellInfoDto } from '../../api/client';
import { $currentSettings, $sessionList } from '../../stores';
import { getBootstrapData, getShells } from '../bootstrap';
import { t } from '../i18n';
import { createLogger } from '../logging';
import { openSettings, switchSettingsTab } from '../settings';
import { applySettingsToTerminals, populateSettingsForm } from '../settings/persistence';
import { applyBackgroundAppearance } from '../theming/backgroundAppearance';
import { BUILT_IN_BACKGROUND_PRESETS, getBuiltInBackgroundUrl } from '../theming/backgroundPresets';
import { applyCssTheme } from '../theming/cssThemes';
import { cacheTheme } from '../theming/themes';

const log = createLogger('onboarding');
const OVERLAY_ID = 'tlbx-onboarding-overlay';
const TOTAL_STEPS = 3;

interface OnboardingDraft {
  theme: ThemeName;
  backgroundImagePreset: string;
  backgroundImageEnabled: boolean;
  uiTransparency: number;
  terminalTransparency: number;
  terminalCellBackgroundTransparency: number;
  defaultShell: MidTermSettingsPublic['defaultShell'];
  defaultWorkingDirectory: string;
}

let activeOverlay: HTMLElement | null = null;
let keydownHandler: ((event: KeyboardEvent) => void) | null = null;
let initialized = false;

export function initOnboarding(): void {
  if (initialized) {
    return;
  }
  initialized = true;
  window.addEventListener('tlbx:open-onboarding', () => {
    openOnboardingWizard();
  });
}

export function maybeAutoOpenOnboarding(settings: MidTermSettingsPublic): void {
  if (settings.onboardingCompleted) {
    return;
  }
  if (window.__tlbxConnectPreview) {
    return;
  }
  if ($sessionList.get().length > 0) {
    return;
  }
  openOnboardingWizard();
}

export function openOnboardingWizard(): void {
  if (activeOverlay) {
    return;
  }

  const settings = $currentSettings.get();
  if (!settings) {
    return;
  }

  const draft = createDraftFromSettings(settings);
  let step = 1;

  const overlay = document.createElement('div');
  overlay.id = OVERLAY_ID;
  overlay.className = 'onboarding-overlay';
  overlay.setAttribute('role', 'dialog');
  overlay.setAttribute('aria-modal', 'true');
  overlay.setAttribute('aria-labelledby', 'onboarding-title');

  const card = document.createElement('div');
  card.className = 'onboarding-card';
  overlay.appendChild(card);

  const render = (): void => {
    card.replaceChildren(
      buildHeader(step, () => {
        void finishOnboarding(settings, draft, false, true);
      }),
      buildBody(step, draft, getShells(), render),
      buildFooter(step, {
        onBack: () => {
          step = Math.max(1, step - 1);
          render();
        },
        onNext: () => {
          step = Math.min(TOTAL_STEPS, step + 1);
          render();
        },
        onFinish: () => {
          void finishOnboarding(settings, draft, false, false);
        },
        onOpenLink: () => {
          void finishOnboarding(settings, draft, true, false);
        },
      }),
    );
  };

  render();
  document.body.appendChild(overlay);
  activeOverlay = overlay;

  keydownHandler = (event: KeyboardEvent): void => {
    if (event.key === 'Escape') {
      event.preventDefault();
      void finishOnboarding(settings, draft, false, true);
    }
  };
  document.addEventListener('keydown', keydownHandler);
}

export function closeOnboardingWizard(): void {
  if (keydownHandler) {
    document.removeEventListener('keydown', keydownHandler);
    keydownHandler = null;
  }
  activeOverlay?.remove();
  activeOverlay = null;
}

function createDraftFromSettings(settings: MidTermSettingsPublic): OnboardingDraft {
  return {
    theme: settings.theme,
    backgroundImagePreset: settings.backgroundImagePreset,
    backgroundImageEnabled: settings.backgroundImageEnabled,
    uiTransparency: settings.uiTransparency,
    terminalTransparency: settings.terminalTransparency ?? settings.uiTransparency,
    terminalCellBackgroundTransparency:
      settings.terminalCellBackgroundTransparency ??
      settings.terminalTransparency ??
      settings.uiTransparency,
    defaultShell: settings.defaultShell,
    defaultWorkingDirectory: settings.defaultWorkingDirectory,
  };
}

function previewDraft(draft: OnboardingDraft): void {
  const current = $currentSettings.get();
  if (!current) {
    return;
  }
  const previewSettings: MidTermSettingsPublic = {
    ...current,
    theme: draft.theme,
    backgroundImagePreset: draft.backgroundImagePreset,
    backgroundImageEnabled: draft.backgroundImageEnabled,
    uiTransparency: draft.uiTransparency,
    terminalTransparency: draft.terminalTransparency,
    terminalCellBackgroundTransparency: draft.terminalCellBackgroundTransparency,
  };
  applyCssTheme(draft.theme);
  applyBackgroundAppearance(previewSettings);
}

async function finishOnboarding(
  originalSettings: MidTermSettingsPublic,
  draft: OnboardingDraft,
  openLinkAfter: boolean,
  skipped: boolean,
): Promise<void> {
  closeOnboardingWizard();

  const patch: Partial<MidTermSettingsPublic> = skipped
    ? { onboardingCompleted: true }
    : {
        theme: draft.theme,
        backgroundImagePreset: draft.backgroundImagePreset,
        backgroundImageEnabled: draft.backgroundImageEnabled,
        uiTransparency: draft.uiTransparency,
        terminalTransparency: draft.terminalTransparency,
        terminalCellBackgroundTransparency: draft.terminalCellBackgroundTransparency,
        defaultShell: draft.defaultShell,
        defaultWorkingDirectory: draft.defaultWorkingDirectory.trim(),
        onboardingCompleted: true,
      };

  const merged: MidTermSettingsPublic = {
    ...(skipped ? originalSettings : { ...originalSettings, ...patch }),
    onboardingCompleted: true,
  };

  $currentSettings.set(merged);
  applyCssTheme(merged.theme);
  cacheTheme(merged.theme);
  applySettingsToTerminals(merged);
  populateSettingsForm(merged);

  try {
    const { response } = await updateSettings(patch);
    if (!response.ok) {
      log.warn(() => `Failed to persist onboarding completion: HTTP ${String(response.status)}`);
    }
  } catch (error: unknown) {
    log.warn(() => `Failed to persist onboarding completion: ${String(error)}`);
  }

  if (openLinkAfter) {
    openSettings();
    switchSettingsTab('link');
  }
}

function buildHeader(step: number, onSkip: () => void): HTMLElement {
  const header = document.createElement('div');
  header.className = 'onboarding-header';

  const titleWrap = document.createElement('div');
  titleWrap.className = 'onboarding-title-wrap';

  const stepBadge = document.createElement('span');
  stepBadge.className = 'onboarding-step-badge';
  stepBadge.textContent = `${String(step)} / ${String(TOTAL_STEPS)}`;

  const title = document.createElement('h2');
  title.id = 'onboarding-title';
  title.className = 'onboarding-title';
  title.textContent = getStepTitle(step);

  titleWrap.append(stepBadge, title);

  const skipBtn = document.createElement('button');
  skipBtn.type = 'button';
  skipBtn.className = 'onboarding-skip-btn';
  skipBtn.textContent = t('onboarding.skip');
  skipBtn.addEventListener('click', onSkip);

  header.append(titleWrap, skipBtn);
  return header;
}

function getStepTitle(step: number): string {
  if (step === 1) return t('onboarding.step1Title');
  if (step === 2) return t('onboarding.step2Title');
  return t('onboarding.step3Title');
}

function buildBody(
  step: number,
  draft: OnboardingDraft,
  shells: ShellInfoDto[],
  rerender: () => void,
): HTMLElement {
  const body = document.createElement('div');
  body.className = 'onboarding-body';

  if (step === 1) {
    body.appendChild(buildAppearanceStep(draft, rerender));
  } else if (step === 2) {
    body.appendChild(buildWorkspaceStep(draft, shells));
  } else {
    body.appendChild(buildReadyStep());
  }

  return body;
}

function buildAppearanceStep(draft: OnboardingDraft, rerender: () => void): HTMLElement {
  const wrap = document.createElement('div');
  wrap.className = 'onboarding-step-content';

  const subtitle = document.createElement('p');
  subtitle.className = 'onboarding-subtitle';
  subtitle.textContent = t('onboarding.step1Subtitle');
  wrap.appendChild(subtitle);

  const themeHeading = document.createElement('div');
  themeHeading.className = 'onboarding-field-label';
  themeHeading.textContent = t('settings.appearance.theme');
  wrap.appendChild(themeHeading);

  const themeGrid = document.createElement('div');
  themeGrid.className = 'theme-card-grid';
  const themeChoices: Array<{ id: ThemeName; labelKey: string }> = [
    { id: 'dark', labelKey: 'settings.options.themeDark' },
    { id: 'dim', labelKey: 'settings.options.themeDim' },
    { id: 'light', labelKey: 'settings.options.themeLight' },
  ];

  for (const choice of themeChoices) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'theme-card' + (draft.theme === choice.id ? ' active' : '');
    btn.dataset.onboardingTheme = choice.id;
    btn.setAttribute('aria-pressed', String(draft.theme === choice.id));
    btn.append(
      buildThemePreviewSwatch(choice.id),
      buildLabelSpan('theme-card-label', t(choice.labelKey)),
    );
    btn.addEventListener('click', () => {
      draft.theme = choice.id;
      previewDraft(draft);
      rerender();
    });
    themeGrid.appendChild(btn);
  }
  wrap.appendChild(themeGrid);

  const bgHeading = document.createElement('div');
  bgHeading.className = 'onboarding-field-label';
  bgHeading.textContent = t('settings.appearance.backgroundImage');
  wrap.appendChild(bgHeading);

  const bgGrid = document.createElement('div');
  bgGrid.className = 'wallpaper-preset-grid onboarding-wallpaper-grid';

  bgGrid.appendChild(
    buildWallpaperOptionButton({
      id: 'none',
      label: t('settings.appearance.presetNone'),
      active: !draft.backgroundImageEnabled,
      imageUrl: null,
      onClick: () => {
        draft.backgroundImageEnabled = false;
        draft.backgroundImagePreset = '';
        previewDraft(draft);
        rerender();
      },
    }),
  );

  for (const preset of BUILT_IN_BACKGROUND_PRESETS) {
    const isSelected = draft.backgroundImageEnabled && draft.backgroundImagePreset === preset.id;
    bgGrid.appendChild(
      buildWallpaperOptionButton({
        id: preset.id,
        label: t(preset.labelKey),
        active: isSelected,
        imageUrl: getBuiltInBackgroundUrl(preset.id),
        onClick: () => {
          draft.backgroundImageEnabled = true;
          draft.backgroundImagePreset = preset.id;
          if (draft.uiTransparency === 0) draft.uiTransparency = 65;
          if (draft.terminalTransparency === 0) draft.terminalTransparency = 55;
          previewDraft(draft);
          rerender();
        },
      }),
    );
  }
  wrap.appendChild(bgGrid);

  return wrap;
}

function buildThemePreviewSwatch(themeId: ThemeName): HTMLElement {
  const preview = document.createElement('span');
  preview.className = `theme-card-preview theme-card-preview-${themeId}`;
  preview.setAttribute('aria-hidden', 'true');

  const sidebar = document.createElement('span');
  sidebar.className = 'theme-card-sidebar';

  const main = document.createElement('span');
  main.className = 'theme-card-main';

  const bar = document.createElement('span');
  bar.className = 'theme-card-bar';
  const line1 = document.createElement('span');
  line1.className = 'theme-card-line';
  const line2 = document.createElement('span');
  line2.className = 'theme-card-line short';

  main.append(bar, line1, line2);
  preview.append(sidebar, main);
  return preview;
}

function buildWallpaperOptionButton(options: {
  id: string;
  label: string;
  active: boolean;
  imageUrl: string | null;
  onClick: () => void;
}): HTMLButtonElement {
  const btn = document.createElement('button');
  btn.type = 'button';
  btn.className = 'wallpaper-preset-card' + (options.active ? ' active' : '');
  btn.dataset.onboardingWallpaper = options.id;
  btn.setAttribute('aria-pressed', String(options.active));

  const thumb = document.createElement('span');
  thumb.className =
    'wallpaper-preset-thumb' + (options.imageUrl ? '' : ' wallpaper-preset-thumb-none');
  if (options.imageUrl) {
    const img = document.createElement('img');
    img.src = options.imageUrl;
    img.alt = '';
    thumb.appendChild(img);
  } else {
    const mark = document.createElement('span');
    mark.className = 'wallpaper-preset-none-mark';
    thumb.appendChild(mark);
  }

  btn.append(thumb, buildLabelSpan('wallpaper-preset-label', options.label));
  btn.addEventListener('click', options.onClick);
  return btn;
}

function buildWorkspaceStep(draft: OnboardingDraft, shells: ShellInfoDto[]): HTMLElement {
  const wrap = document.createElement('div');
  wrap.className = 'onboarding-step-content';

  const subtitle = document.createElement('p');
  subtitle.className = 'onboarding-subtitle';
  subtitle.textContent = t('onboarding.step2Subtitle');
  wrap.appendChild(subtitle);

  const shellField = document.createElement('div');
  shellField.className = 'onboarding-field';
  const shellLabel = document.createElement('label');
  shellLabel.htmlFor = 'onboarding-default-shell';
  shellLabel.className = 'onboarding-field-label';
  shellLabel.textContent = t('settings.behavior.defaultShell');

  const shellSelect = document.createElement('select');
  shellSelect.id = 'onboarding-default-shell';
  shellSelect.className = 'onboarding-input';
  for (const shell of shells) {
    const opt = document.createElement('option');
    opt.value = shell.type;
    opt.textContent =
      shell.displayName + (shell.isAvailable ? '' : ' ' + t('settings.options.shellNotFound'));
    opt.disabled = !shell.isAvailable;
    opt.selected = shell.type === draft.defaultShell;
    shellSelect.appendChild(opt);
  }
  shellSelect.addEventListener('change', () => {
    draft.defaultShell = shellSelect.value as MidTermSettingsPublic['defaultShell'];
  });
  shellField.append(shellLabel, shellSelect);
  wrap.appendChild(shellField);

  const cwdField = document.createElement('div');
  cwdField.className = 'onboarding-field';
  const cwdLabel = document.createElement('label');
  cwdLabel.htmlFor = 'onboarding-working-dir';
  cwdLabel.className = 'onboarding-field-label';
  cwdLabel.textContent = t('settings.behavior.defaultWorkingDir');

  const cwdInput = document.createElement('input');
  cwdInput.type = 'text';
  cwdInput.id = 'onboarding-working-dir';
  cwdInput.className = 'onboarding-input';
  cwdInput.value = draft.defaultWorkingDirectory;
  cwdInput.placeholder = t('settings.behavior.defaultWorkingDirHint');
  cwdInput.addEventListener('input', () => {
    draft.defaultWorkingDirectory = cwdInput.value;
  });
  cwdField.append(cwdLabel, cwdInput);
  wrap.appendChild(cwdField);

  return wrap;
}

function buildReadyStep(): HTMLElement {
  const wrap = document.createElement('div');
  wrap.className = 'onboarding-step-content';

  const subtitle = document.createElement('p');
  subtitle.className = 'onboarding-subtitle';
  subtitle.textContent = t('onboarding.step3Subtitle');
  wrap.appendChild(subtitle);

  const isMac = /mac|darwin/i.test(getBootstrapData()?.platform ?? navigator.userAgent);
  const modKey = isMac ? '⌘' : 'Ctrl';

  const shortcutsList = document.createElement('div');
  shortcutsList.className = 'onboarding-shortcuts-list';

  const items: Array<{ keys: string; desc: string }> = [
    { keys: `${modKey}+K`, desc: t('onboarding.shortcutCommandPalette') },
    { keys: 'Alt+N', desc: t('onboarding.shortcutNewSession') },
    { keys: 'Esc', desc: t('onboarding.shortcutClosePanels') },
  ];

  for (const item of items) {
    const row = document.createElement('div');
    row.className = 'onboarding-shortcut-row';
    const kbd = document.createElement('kbd');
    kbd.textContent = item.keys;
    const desc = document.createElement('span');
    desc.textContent = item.desc;
    row.append(kbd, desc);
    shortcutsList.appendChild(row);
  }
  wrap.appendChild(shortcutsList);

  const linkNote = document.createElement('p');
  linkNote.className = 'onboarding-link-note';
  linkNote.textContent = t('onboarding.linkHint');
  wrap.appendChild(linkNote);

  return wrap;
}

function buildFooter(
  step: number,
  actions: {
    onBack: () => void;
    onNext: () => void;
    onFinish: () => void;
    onOpenLink: () => void;
  },
): HTMLElement {
  const footer = document.createElement('div');
  footer.className = 'onboarding-footer';

  const left = document.createElement('div');
  left.className = 'onboarding-footer-left';
  if (step > 1) {
    const backBtn = document.createElement('button');
    backBtn.type = 'button';
    backBtn.className = 'btn-secondary';
    backBtn.textContent = t('onboarding.back');
    backBtn.addEventListener('click', actions.onBack);
    left.appendChild(backBtn);
  }

  const right = document.createElement('div');
  right.className = 'onboarding-footer-right';
  if (step < TOTAL_STEPS) {
    const nextBtn = document.createElement('button');
    nextBtn.type = 'button';
    nextBtn.className = 'btn-primary';
    nextBtn.textContent = t('onboarding.next');
    nextBtn.addEventListener('click', actions.onNext);
    right.appendChild(nextBtn);
  } else {
    const linkBtn = document.createElement('button');
    linkBtn.type = 'button';
    linkBtn.className = 'btn-secondary';
    linkBtn.textContent = t('onboarding.setupLink');
    linkBtn.addEventListener('click', actions.onOpenLink);

    const finishBtn = document.createElement('button');
    finishBtn.type = 'button';
    finishBtn.className = 'btn-primary';
    finishBtn.textContent = t('onboarding.startWorking');
    finishBtn.addEventListener('click', actions.onFinish);

    right.append(linkBtn, finishBtn);
  }

  footer.append(left, right);
  return footer;
}

function buildLabelSpan(className: string, text: string): HTMLSpanElement {
  const span = document.createElement('span');
  span.className = className;
  span.textContent = text;
  return span;
}
