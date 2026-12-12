import { $voiceAvailable } from '../../stores';
import type {
  AppServerControlQuickSettingsOption,
  AppServerControlQuickSettingsSummary,
} from '../../api/types';
import { t } from '../i18n';
import {
  getRunningTurnPermission,
  getAppServerControlRuntimeSettingStatus,
  type AppServerControlRuntimeSettingStatus,
  type AppServerControlRuntimeSettingField,
  getAppServerControlQuickSettingsDraft,
  getAppServerControlQuickSettingsEffective,
  getAppServerControlQuickSettingsProvider,
  getAppServerControlResolvedProviderModel,
  supportsAntigravityAutoMode,
} from '../appServerControl/quickSettings';
import { hasInterruptibleAppServerControlTurnWork } from '../appServerControl/input';
import { syncNativeConfigControls } from './nativeConfigControls';
import {
  getAppServerControlEffortOptions,
  getAppServerControlModelOptions,
  supportsAppServerControlFastMode,
} from '../appServerControl/modelOptions';
import {
  ADAPTIVE_FOOTER_RESERVED_HEIGHT_CHANGED_EVENT,
  calculateAdaptiveFooterReservedHeight,
} from './layout';
import {
  shouldShowAppServerControlQuickSettings,
  type SmartInputVisibilityState,
} from './visibility';
import {
  formatAppServerControlQuickSettingsSummary,
  localizeEffortLabel,
  setAppServerControlQuickSettingsDropdownDisabled,
  setAppServerControlQuickSettingsDropdownOptions,
} from './smartInputView';
import { getCollapsedSmartInputTextareaHeight } from './smartInputMetrics';

export function canUseSmartInputVoice(): boolean {
  return $voiceAvailable.get();
}

export function getMicButtons(footerDock: HTMLDivElement | null): HTMLButtonElement[] {
  return footerDock
    ? Array.from(footerDock.querySelectorAll<HTMLButtonElement>('.smart-input-mic-btn'))
    : [];
}

export function updateAutoSendVisibility(args: {
  dockedBar: HTMLDivElement | null;
  sendBtn: HTMLButtonElement | null;
  autoSendEnabled: boolean;
}): void {
  const active = args.autoSendEnabled && canUseSmartInputVoice();
  args.dockedBar?.classList.toggle('autosend-active', active);
  args.sendBtn?.classList.toggle('autosend-latched', active);
  if (args.sendBtn) {
    args.sendBtn.setAttribute('data-autosend', active ? 'true' : 'false');
    args.sendBtn.title = active ? t('smartInput.autoSendOnHint') : t('smartInput.sendGestureHint');
  }
}

export function syncVoiceInputAvailability(args: {
  footerDock: HTMLDivElement | null;
  dockedBar: HTMLDivElement | null;
  sendBtn: HTMLButtonElement | null;
  autoSendEnabled: boolean;
  isRecording: boolean;
  endRecording: () => void;
}): void {
  const enabled = canUseSmartInputVoice();
  getMicButtons(args.footerDock).forEach((button) => {
    button.hidden = !enabled;
  });

  if (!enabled && args.isRecording) {
    args.endRecording();
  }

  updateAutoSendVisibility({
    dockedBar: args.dockedBar,
    sendBtn: args.sendBtn,
    autoSendEnabled: args.autoSendEnabled,
  });
}

export function shouldIgnoreFooterTransientUiDocumentClick(target: Node): boolean {
  return (
    target instanceof HTMLElement && Boolean(target.closest('.provider-resume-picker-overlay'))
  );
}

export function syncAppServerControlQuickSettingsControls(args: {
  appServerControlQuickSettingsRow: HTMLDivElement | null;
  appServerControlQuickSettingsActions: HTMLDivElement | null;
  appServerControlModelSelect: HTMLSelectElement | null;
  appServerControlEffortSelect: HTMLSelectElement | null;
  appServerControlFastToggle: HTMLButtonElement | null;
  appServerControlPlanSelect: HTMLSelectElement | null;
  appServerControlPermissionSelect: HTMLSelectElement | null;
  appServerControlSettingsSummaryBtn: HTMLButtonElement | null;
  dockedBar: HTMLDivElement | null;
  controlsLocked?: boolean;
  getVisibilityState: () => SmartInputVisibilityState;
  setAppServerControlQuickSettingsSheetOpen: (open: boolean) => void;
}): void {
  const {
    appServerControlQuickSettingsRow,
    appServerControlQuickSettingsActions,
    appServerControlModelSelect,
    appServerControlEffortSelect,
    appServerControlFastToggle,
    appServerControlPlanSelect,
    appServerControlPermissionSelect,
    appServerControlSettingsSummaryBtn,
    dockedBar,
  } = args;
  if (!appServerControlQuickSettingsRow || !appServerControlQuickSettingsActions) {
    return;
  }
  const requiredSelects = resolveQuickSettingsSelects(
    appServerControlModelSelect,
    appServerControlEffortSelect,
    appServerControlPlanSelect,
    appServerControlPermissionSelect,
  );
  if (!requiredSelects) {
    return;
  }
  const { modelSelect, effortSelect, planSelect, permissionSelect } = requiredSelects;

  const visibilityState = args.getVisibilityState();
  if (!shouldShowAppServerControlQuickSettings(visibilityState)) {
    if (dockedBar) {
      dockedBar.dataset.appServerControlSession = 'false';
    }
    appServerControlQuickSettingsRow.hidden = true;
    appServerControlQuickSettingsActions.replaceChildren();
    appServerControlQuickSettingsActions.hidden = true;
    delete appServerControlQuickSettingsRow.dataset.provider;
    args.setAppServerControlQuickSettingsSheetOpen(false);
    return;
  }

  const sessionId = visibilityState.activeSessionId as string;
  const provider = getAppServerControlQuickSettingsProvider(sessionId);
  const draft = getAppServerControlQuickSettingsDraft(sessionId);
  const effective = getAppServerControlQuickSettingsEffective(sessionId);
  const resolvedProviderModel = getAppServerControlResolvedProviderModel(provider);
  const locked = Boolean(args.controlsLocked);
  const nativeConfigLocked = locked || hasInterruptibleAppServerControlTurnWork(sessionId);
  if (dockedBar) {
    dockedBar.dataset.appServerControlSession = 'true';
  }
  appServerControlQuickSettingsRow.dataset.provider = provider ?? '';
  appServerControlQuickSettingsRow.dataset.locked = locked ? 'true' : 'false';
  syncNativeConfigControls(
    appServerControlQuickSettingsRow,
    sessionId,
    draft.configOptions,
    nativeConfigLocked,
  );

  setAppServerControlQuickSettingsDropdownOptions(
    modelSelect,
    getAppServerControlModelOptions({
      provider,
      currentValues: [draft.model, effective.model],
      defaultLabel: t('smartInput.modelInherit'),
      catalogOptions: preferQuickSettingsOptions(draft, effective, 'modelOptions'),
    }),
  );

  setAppServerControlQuickSettingsDropdownOptions(
    effortSelect,
    getAppServerControlEffortOptions({
      model: draft.model,
      modelOptions: preferQuickSettingsOptions(draft, effective, 'modelOptions'),
      currentValues: [draft.effort, effective.effort],
      catalogOptions: preferQuickSettingsOptions(draft, effective, 'effortOptions'),
    }).map((option) => ({
      ...option,
      label:
        option.value === ''
          ? t('smartInput.effortDefault')
          : localizeEffortLabel(option.value) || option.label,
    })),
  );

  syncAppServerControlQuickSettingSelect(modelSelect, draft.model ?? '');
  syncAppServerControlQuickSettingSelect(effortSelect, draft.effort ?? '');
  syncAppServerControlQuickSettingSelect(planSelect, draft.planMode);
  syncPermissionOptions(
    permissionSelect,
    provider,
    draft,
    effective,
    getRunningTurnPermission(sessionId),
  );
  setAppServerControlQuickSettingsDropdownDisabled(modelSelect, locked);
  syncEffortControlAvailability(effortSelect, locked);
  setAppServerControlQuickSettingsDropdownDisabled(planSelect, locked);
  setAppServerControlQuickSettingsDropdownDisabled(permissionSelect, locked);
  syncAppServerControlFastModeToggle({
    toggle: appServerControlFastToggle,
    available: supportsAppServerControlFastMode(
      provider,
      draft.model,
      preferQuickSettingsOptions(draft, effective, 'modelOptions'),
      draft.configOptions ?? effective.configOptions,
    ),
    locked,
    enabled: draft.fastMode === 'on',
  });

  syncRuntimeSettingControlStatus(modelSelect, sessionId, 'model');
  syncRuntimeSettingControlStatus(effortSelect, sessionId, 'effort');
  syncRuntimeSettingControlStatus(planSelect, sessionId, 'planMode');
  syncRuntimeSettingControlStatus(permissionSelect, sessionId, 'permissionMode');
  syncRuntimeSettingControlStatus(appServerControlFastToggle, sessionId, 'fastMode');

  syncSettingsSummaryButton(
    appServerControlSettingsSummaryBtn,
    draft,
    effective,
    resolvedProviderModel,
    provider,
  );
}

function resolveQuickSettingsSelects(
  modelSelect: HTMLSelectElement | null,
  effortSelect: HTMLSelectElement | null,
  planSelect: HTMLSelectElement | null,
  permissionSelect: HTMLSelectElement | null,
): {
  modelSelect: HTMLSelectElement;
  effortSelect: HTMLSelectElement;
  planSelect: HTMLSelectElement;
  permissionSelect: HTMLSelectElement;
} | null {
  if (!modelSelect || !effortSelect || !planSelect || !permissionSelect) {
    return null;
  }
  return { modelSelect, effortSelect, planSelect, permissionSelect };
}

function syncSettingsSummaryButton(
  button: HTMLButtonElement | null,
  draft: AppServerControlQuickSettingsSummary,
  effective: AppServerControlQuickSettingsSummary,
  resolvedProviderModel: string | null,
  provider: string | null,
): void {
  if (!button) return;
  button.textContent = formatAppServerControlQuickSettingsSummary(
    {
      ...draft,
      model: draft.model ?? resolvedProviderModel,
      modelOptions: preferQuickSettingsOptions(draft, effective, 'modelOptions') ?? [],
    },
    provider,
  );
  button.dataset.planMode = draft.planMode;
}

function syncPermissionOptions(
  select: HTMLSelectElement,
  provider: string | null,
  draft: AppServerControlQuickSettingsSummary,
  effective: AppServerControlQuickSettingsSummary,
  running: string | undefined,
): void {
  const options: AppServerControlQuickSettingsOption[] = [
    {
      value: 'manual',
      label: t(provider === 'codex' ? 'smartInput.codexWorkspace' : 'smartInput.permissionManual'),
    },
  ];
  if (provider !== 'antigravity' || supportsAntigravityAutoMode(effective)) {
    options.push({
      value: 'auto',
      label: t(
        provider === 'codex' ? 'smartInput.permissionFullAccess' : 'smartInput.permissionAuto',
      ),
    });
  }
  if (provider === 'antigravity') {
    options.push({
      value: 'full-access',
      label: t('smartInput.permissionFullAccess'),
      description: t('smartInput.permissionFullAccessDescription'),
    });
  }
  if (provider === 'codex' && running && running !== draft.permissionMode) {
    const current = options.find((option) => option.value === running);
    const next = options.find((option) => option.value === draft.permissionMode);
    if (current && next) next.label = `${current.label} â†’ ${next.label}`;
  }
  setAppServerControlQuickSettingsDropdownOptions(select, options);
  syncAppServerControlQuickSettingSelect(
    select,
    options.some((option) => option.value === draft.permissionMode)
      ? draft.permissionMode
      : 'manual',
  );
}

export function formatRuntimeSettingStatus(
  status: AppServerControlRuntimeSettingStatus | undefined,
): string {
  switch (status?.state) {
    case 'pending':
      return t('smartInput.settingPending');
    case 'targetUnavailable':
      return status.detail || t('smartInput.settingTargetUnavailable');
    case 'unconfirmed':
      return status.detail || t('smartInput.settingUnconfirmed');
    case 'partial':
      return status.detail || t('smartInput.settingPartial');
    case 'acknowledged':
    case 'applied':
    case undefined:
      return '';
  }
}

function syncRuntimeSettingControlStatus(
  control: HTMLElement | null,
  sessionId: string,
  field: AppServerControlRuntimeSettingField,
): void {
  const container = control?.closest<HTMLElement>('.smart-input-appServerControl-field');
  if (!container) return;
  const status = getAppServerControlRuntimeSettingStatus(sessionId, field);
  const description = formatRuntimeSettingStatus(status);
  const name = container.dataset.settingName ?? '';
  container.title = [name, description].filter(Boolean).join(' · ');
  container.dataset.configureState = status?.state ?? '';
  container.setAttribute('aria-busy', status?.state === 'pending' ? 'true' : 'false');
  const trigger =
    container.querySelector<HTMLElement>('.smart-input-appServerControl-dropdown-trigger') ??
    control;
  if (description) trigger?.setAttribute('aria-description', description);
  else trigger?.removeAttribute('aria-description');
}

function syncEffortControlAvailability(select: HTMLSelectElement, locked: boolean): void {
  setAppServerControlQuickSettingsDropdownDisabled(select, locked || select.options.length <= 1);
}

function syncAppServerControlFastModeToggle(args: {
  toggle: HTMLButtonElement | null;
  available: boolean;
  locked: boolean;
  enabled: boolean;
}): void {
  if (!args.toggle) {
    return;
  }
  const field = args.toggle.closest<HTMLElement>('[data-app-server-control-field="fast-mode"]');
  if (field) {
    field.hidden = !args.available;
  }
  args.toggle.disabled = args.locked || !args.available;
  args.toggle.setAttribute('aria-pressed', args.enabled ? 'true' : 'false');
  args.toggle.textContent = args.enabled
    ? t('smartInput.appServerControlFastModeOn')
    : t('smartInput.appServerControlFastModeOff');
}

function preferQuickSettingsOptions(
  draft: AppServerControlQuickSettingsSummary,
  effective: AppServerControlQuickSettingsSummary,
  key: 'modelOptions' | 'effortOptions',
): readonly AppServerControlQuickSettingsOption[] | undefined {
  const draftOptions = draft[key];
  return draftOptions && draftOptions.length > 0 ? draftOptions : effective[key];
}

function syncAppServerControlQuickSettingSelect(
  select: HTMLSelectElement,
  nextValue: string,
): void {
  if (select.value === nextValue) {
    return;
  }

  select.value = nextValue;
  select.dispatchEvent(new Event('midterm:sync'));
}

export function queueFooterReserveSync(args: {
  footerResizeQueued: boolean;
  setFooterResizeQueued: (queued: boolean) => void;
  updateFooterReservedHeight: () => void;
}): void {
  if (args.footerResizeQueued) {
    return;
  }

  args.setFooterResizeQueued(true);
  requestAnimationFrame(() => {
    args.setFooterResizeQueued(false);
    args.updateFooterReservedHeight();
  });
}

export function updateFooterReservedHeight(args: {
  footerDock: HTMLDivElement | null;
  activeTextarea: HTMLTextAreaElement | null;
  composerExpanded: boolean;
  lastReservedFooterHeightPx: number;
  setLastReservedFooterHeightPx: (value: number) => void;
}): void {
  const root = document.documentElement;
  if (!args.footerDock || args.footerDock.hidden || args.composerExpanded) {
    setAdaptiveFooterReservedHeight(
      root,
      0,
      args.lastReservedFooterHeightPx,
      args.setLastReservedFooterHeightPx,
    );
    return;
  }

  const textareaHeight = args.activeTextarea?.offsetHeight ?? null;
  const collapsedTextareaHeight = args.activeTextarea
    ? getCollapsedSmartInputTextareaHeight(args.activeTextarea)
    : null;
  const reserveHeight = calculateAdaptiveFooterReservedHeight({
    dockHeight: measureFooterDockHeight(args.footerDock),
    textareaHeight,
    collapsedTextareaHeight,
  });

  setAdaptiveFooterReservedHeight(
    root,
    reserveHeight,
    args.lastReservedFooterHeightPx,
    args.setLastReservedFooterHeightPx,
  );
}

function setAdaptiveFooterReservedHeight(
  root: HTMLElement,
  reserveHeight: number,
  lastReservedFooterHeightPx: number,
  setLastReservedFooterHeightPx: (value: number) => void,
): void {
  const normalizedReserveHeight = normalizeCssPixelNumber(reserveHeight);
  root.style.setProperty(
    '--adaptive-footer-reserved-height',
    formatCssPixelValue(normalizedReserveHeight),
  );

  if (Math.abs(lastReservedFooterHeightPx - normalizedReserveHeight) < 0.001) {
    return;
  }

  setLastReservedFooterHeightPx(normalizedReserveHeight);
  window.dispatchEvent(
    new CustomEvent(ADAPTIVE_FOOTER_RESERVED_HEIGHT_CHANGED_EVENT, {
      detail: { reservedHeightPx: normalizedReserveHeight },
    }),
  );
}

function measureFooterDockHeight(footerDock: HTMLElement): number {
  if (typeof footerDock.getBoundingClientRect === 'function') {
    const rect = footerDock.getBoundingClientRect();
    if (Number.isFinite(rect.height) && rect.height > 0) {
      return rect.height;
    }
  }

  return footerDock.offsetHeight;
}

function normalizeCssPixelNumber(value: number): number {
  const normalized = Math.max(0, value);
  const rounded = Math.round(normalized);
  if (Math.abs(normalized - rounded) < 0.001) {
    return rounded;
  }

  return Math.round(normalized * 1000) / 1000;
}

function formatCssPixelValue(value: number): string {
  return `${String(normalizeCssPixelNumber(value))}px`;
}
