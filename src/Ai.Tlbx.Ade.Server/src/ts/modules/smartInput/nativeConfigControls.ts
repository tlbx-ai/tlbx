import type { AppServerControlConfigOption, AppServerControlConfigValue } from '../../api/types';
import {
  getAppServerControlQuickSettingsDraft,
  setAppServerControlQuickSettingsDraft,
} from '../appServerControl/quickSettings';
import { t } from '../i18n';

const COVERED_NATIVE_CONFIG_IDS = new Set([
  'model',
  'effort',
  'thought_level',
  'reasoning_effort',
  'mode',
  'plan',
  'plan_mode',
  'permission',
  'permissions',
  'permission_mode',
  'approval',
  'approval_policy',
  'fast',
  'fast_mode',
  'speed',
]);

export function getAdditionalNativeConfigOptions(
  options: readonly AppServerControlConfigOption[],
): AppServerControlConfigOption[] {
  return options.filter((option) => {
    const id = (option.configId ?? option.id ?? '').toLowerCase();
    if (!id || !['select', 'boolean'].includes(option.type)) return false;
    const category = option.category?.toLowerCase() ?? '';
    if (COVERED_NATIVE_CONFIG_IDS.has(id) || COVERED_NATIVE_CONFIG_IDS.has(category)) {
      return false;
    }
    return true;
  });
}

export function syncNativeConfigControls(
  row: HTMLElement,
  sessionId: string,
  options: readonly AppServerControlConfigOption[] | undefined,
  locked: boolean,
): void {
  let container = row.querySelector<HTMLDivElement>('.smart-input-native-config');
  if (!container) {
    container = document.createElement('div');
    container.className = 'smart-input-native-config';
    row.appendChild(container);
  }
  const visible = getAdditionalNativeConfigOptions(options ?? []);
  if (row.dataset.provider === 'codex') {
    for (const [index, option] of visible.entries()) visible[index] = describeCodexSetting(option);
  }
  const signature = JSON.stringify([sessionId, visible, locked]);
  if (container.dataset.signature === signature) return;
  container.dataset.signature = signature;
  container.hidden = visible.length === 0;
  const open = container.querySelector('details')?.open ?? false;
  const details = document.createElement('details');
  details.open = open;
  const summary = document.createElement('summary');
  summary.title = t('appServerControl.config.settings');
  summary.setAttribute('aria-label', t('appServerControl.config.settings'));
  summary.innerHTML =
    '<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="8" cy="8" r="2.2"/><path d="M8 1.8v1.4M8 12.8v1.4M3.6 3.6l1 1M11.4 11.4l1 1M1.8 8h1.4M12.8 8h1.4M3.6 12.4l1-1M11.4 4.6l1-1"/></svg>';
  const panel = document.createElement('div');
  panel.className = 'smart-input-native-config-panel';
  panel.replaceChildren(...visible.map((option) => createControl(sessionId, option, locked)));
  details.append(summary, panel);
  container.replaceChildren(details);
}

function describeCodexSetting(option: AppServerControlConfigOption): AppServerControlConfigOption {
  const id = option.configId ?? option.id;
  if (id !== 'summary' && id !== 'approvalsReviewer') return option;
  const labels: Record<string, string> = {
    user: 'codexUser',
    auto_review: 'codexReview',
    auto: 'codexAuto',
    concise: 'codexBrief',
    detailed: 'codexDetailed',
    none: 'codexNone',
  };
  return {
    ...option,
    name: t(id === 'summary' ? 'smartInput.codexSummary' : 'smartInput.codexReviewer'),
    options: (option.options ?? []).map((choice) => {
      const key = typeof choice.value === 'string' ? labels[choice.value] : undefined;
      return key ? { ...choice, name: t(`smartInput.${key}`) } : choice;
    }),
  };
}

function createControl(
  sessionId: string,
  option: AppServerControlConfigOption,
  locked: boolean,
): HTMLLabelElement {
  const id = option.configId ?? option.id ?? '';
  const label = document.createElement('label');
  label.className = 'smart-input-native-config-field';
  const name = document.createElement('span');
  name.textContent = option.name;
  label.appendChild(name);
  const control =
    option.type === 'boolean' ? document.createElement('input') : document.createElement('select');
  control.dataset.nativeConfigId = id;
  control.disabled = locked;
  if (control instanceof HTMLInputElement) {
    control.type = 'checkbox';
    control.checked = option.currentValue === true;
  } else {
    appendOptions(control, option.options ?? []);
    control.value = typeof option.currentValue === 'string' ? option.currentValue : '';
  }
  control.addEventListener('change', () => {
    const value = control instanceof HTMLInputElement ? control.checked : control.value;
    const draft = getAppServerControlQuickSettingsDraft(sessionId);
    setAppServerControlQuickSettingsDraft(sessionId, {
      configOptions: (draft.configOptions ?? []).map((entry) =>
        (entry.configId ?? entry.id) === id ? { ...entry, currentValue: value } : entry,
      ),
    });
  });
  label.appendChild(control);
  if (option.description) {
    const description = document.createElement('small');
    description.textContent = option.description;
    label.appendChild(description);
  }
  return label;
}

function appendOptions(parent: HTMLElement, options: readonly AppServerControlConfigValue[]): void {
  for (const option of options) {
    if (option.options) {
      const group = document.createElement('optgroup');
      group.label = option.name;
      appendOptions(group, option.options);
      parent.appendChild(group);
    } else if (typeof option.value === 'string') {
      const choice = document.createElement('option');
      choice.value = option.value;
      choice.textContent = option.name;
      if (option.description) choice.title = option.description;
      parent.appendChild(choice);
    }
  }
}
