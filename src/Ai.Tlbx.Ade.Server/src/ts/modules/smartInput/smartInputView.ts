import { t } from '../i18n';
import { getSafeViewportBounds } from '../../utils/safeViewport';
import { createHarnessModelPickerDropdown } from './harnessModelPicker';

export type ToolKind = 'mic' | 'attach' | 'photo';

export const TOOL_ORDER: ToolKind[] = ['mic', 'attach', 'photo'];

export const TLBX_INTEGRATION_PROMPT = [
  'This session runs inside TLBX (tlbx.ai), an ADE connected to you via the `tlbx` MCP server.',
  '',
  'Recommended TLBX workflow chores:',
  '1. Verify self with `context_get` at session start and after reconnects/resumes.',
  '2. Keep the sidebar task topic updated with `session_set_topic` when starting or switching tasks.',
  '3. Bind active repositories with `repo_bind` (`repos_list`) so Git status stays visible live.',
  '4. Use `tools_discover` for browser previews, sessions, and background workers (`background_list` / `background_report`).',
  '',
  'Before making any changes, ask me (in my usual language) whether to apply this only for this session or persist it in my project instructions (`AGENTS.md` / `CLAUDE.md`).',
].join('\n');

export interface AppServerControlQuickSettingsOption {
  value: string;
  label: string;
  description?: string | null;
}

export interface SmartInputDomRefs {
  attachInput: HTMLInputElement;
  composerExpandBtn: HTMLButtonElement;
  inlineToolHost: HTMLDivElement;
  inputRow: HTMLDivElement;
  appServerControlAttachmentHost: HTMLDivElement;
  appServerControlQuickSettingsActions: HTMLDivElement;
  appServerControlEffortSelect: HTMLSelectElement;
  appServerControlFastToggle: HTMLButtonElement;
  appServerControlModelSelect: HTMLSelectElement;
  appServerControlPermissionSelect: HTMLSelectElement;
  appServerControlPlanSelect: HTMLSelectElement;
  appServerControlQuickSettingsRow: HTMLDivElement;
  photoInput: HTMLInputElement;
  sendBtn: HTMLButtonElement;
  textarea: HTMLTextAreaElement;
  toolsPanel: HTMLDivElement;
  toolsStrip: HTMLDivElement;
  toolsToggleBtn: HTMLButtonElement;
}

interface CreateSmartInputDomArgs {
  createToolsStrip: () => HTMLDivElement;
  onAttachInputChange: (files: FileList) => void;
  onAppServerControlEffortChange: () => void;
  onAppServerControlFastToggle: () => void;
  onAppServerControlModelChange: () => void;
  onAppServerControlHarnessSwitch: (targetProvider: string, targetModel: string | null) => void;
  getAppServerControlActiveProvider: () => string | null;
  onAppServerControlPermissionChange: () => void;
  onAppServerControlPlanChange: () => void;
  onPhotoInputChange: (files: FileList) => void;
  onExpandToggleClick: (event: MouseEvent) => void;
  onEscapeClick: () => void;
  onSendClick: (event: MouseEvent) => void;
  onSendDoubleClick: (event: MouseEvent) => void;
  onSendPointerDown: () => void;
  onSendPointerEnd: () => void;
  onTextareaBeforeInput: (event: InputEvent, textarea: HTMLTextAreaElement) => void;
  onTextareaCut: (event: ClipboardEvent, textarea: HTMLTextAreaElement) => void;
  onTextareaFocus: () => void;
  onTextareaInput: (textarea: HTMLTextAreaElement) => void;
  onTextareaKeydown: (event: KeyboardEvent, textarea: HTMLTextAreaElement) => void;
  onTextareaPaste: (event: ClipboardEvent) => void;
  onTextareaSelect: (textarea: HTMLTextAreaElement) => void;
  onToolsTogglePointerDown: (event: PointerEvent) => void;
  onToolsToggleClick: (event: MouseEvent) => void;
  resizeTextarea: (textarea: HTMLTextAreaElement) => void;
}

interface CreateToolButtonsStripArgs {
  canUseVoice: boolean;
  onAttachClick: (pinOnUse: boolean, event: MouseEvent) => void;
  onImproveIntegrationClick: (event: MouseEvent) => void;
  onMicPointerCancel: () => void;
  onMicPointerDown: (pinOnUse: boolean, event: PointerEvent) => void;
  onMicPointerLeave: () => void;
  onMicPointerUp: () => void;
  onPhotoClick: (pinOnUse: boolean, event: MouseEvent) => void;
}

interface RenderTerminalStatusRowArgs {
  autoSendEnabled: boolean;
  footerStatusHost: HTMLDivElement;
}

interface CreateTerminalTouchToggleButtonArgs {
  expanded: boolean;
  onToggle: () => void;
}

export function createSmartInputDom(args: CreateSmartInputDomArgs): SmartInputDomRefs {
  const appServerControlQuickSettingsRow = document.createElement('div');
  appServerControlQuickSettingsRow.className = 'smart-input-appServerControl-settings';
  appServerControlQuickSettingsRow.hidden = true;

  const appServerControlModelSelect = document.createElement('select');
  appServerControlModelSelect.className = 'smart-input-appServerControl-control';
  setAppServerControlQuickSettingsDropdownOptions(appServerControlModelSelect, [
    { value: '', label: t('smartInput.defaultModel') },
  ]);
  appServerControlModelSelect.addEventListener('change', args.onAppServerControlModelChange);

  const appServerControlEffortSelect = document.createElement('select');
  appServerControlEffortSelect.className = 'smart-input-appServerControl-control';
  for (const [value, key] of [
    ['', 'smartInput.effortDefault'],
    ['none', 'smartInput.effortNone'],
    ['minimal', 'smartInput.effortMinimal'],
    ['low', 'smartInput.effortLow'],
    ['medium', 'smartInput.effortMedium'],
    ['high', 'smartInput.effortHigh'],
    ['xhigh', 'smartInput.effortXHigh'],
  ] as const) {
    const option = document.createElement('option');
    option.value = value;
    option.textContent = t(key);
    appServerControlEffortSelect.appendChild(option);
  }
  appServerControlEffortSelect.addEventListener('change', args.onAppServerControlEffortChange);

  const appServerControlPlanSelect = document.createElement('select');
  appServerControlPlanSelect.className = 'smart-input-appServerControl-control';
  for (const [value, key] of [
    ['off', 'smartInput.planOff'],
    ['on', 'smartInput.planOn'],
  ] as const) {
    const option = document.createElement('option');
    option.value = value;
    option.textContent = t(key);
    appServerControlPlanSelect.appendChild(option);
  }
  appServerControlPlanSelect.addEventListener('change', args.onAppServerControlPlanChange);

  const appServerControlPermissionSelect = document.createElement('select');
  appServerControlPermissionSelect.className = 'smart-input-appServerControl-control';
  for (const [value, key] of [
    ['manual', 'smartInput.permissionManual'],
    ['auto', 'smartInput.permissionAuto'],
  ] as const) {
    const option = document.createElement('option');
    option.value = value;
    option.textContent = t(key);
    appServerControlPermissionSelect.appendChild(option);
  }
  appServerControlPermissionSelect.addEventListener(
    'change',
    args.onAppServerControlPermissionChange,
  );

  const appServerControlFastToggle = document.createElement('button');
  appServerControlFastToggle.type = 'button';
  appServerControlFastToggle.className =
    'smart-input-appServerControl-control smart-input-appServerControl-fast-toggle';
  appServerControlFastToggle.textContent = t('smartInput.appServerControlFastModeOff');
  appServerControlFastToggle.setAttribute('aria-pressed', 'false');
  appServerControlFastToggle.setAttribute(
    'aria-label',
    t('smartInput.appServerControlFastModeCommand'),
  );
  appServerControlFastToggle.addEventListener('click', args.onAppServerControlFastToggle);

  const appServerControlModelDropdown = createHarnessModelPickerDropdown({
    select: appServerControlModelSelect,
    iconSvg: QUICK_SETTINGS_FIELD_ICONS.model,
    getActiveProvider: args.getAppServerControlActiveProvider,
    onSwitchHarness: args.onAppServerControlHarnessSwitch,
  });
  appServerControlQuickSettingsRow.appendChild(
    createAppServerControlQuickSettingsField(
      t('smartInput.fieldModel'),
      appServerControlModelDropdown,
    ),
  );
  appServerControlQuickSettingsRow.appendChild(
    createAppServerControlQuickSettingsField(
      t('smartInput.fieldEffort'),
      createAppServerControlQuickSettingsDropdown(appServerControlEffortSelect, 'effort'),
    ),
  );
  appServerControlQuickSettingsRow.appendChild(
    createAppServerControlQuickSettingsField(
      t('smartInput.fieldPermissions'),
      createAppServerControlQuickSettingsDropdown(appServerControlPermissionSelect, 'permissions'),
    ),
  );
  const appServerControlFastField = createAppServerControlQuickSettingsField(
    t('smartInput.appServerControlFastMode'),
    appServerControlFastToggle,
    'fast',
  );
  appServerControlFastField.dataset.appServerControlField = 'fast-mode';
  appServerControlQuickSettingsRow.appendChild(appServerControlFastField);

  const appServerControlQuickSettingsActions = document.createElement('div');
  appServerControlQuickSettingsActions.className = 'smart-input-appServerControl-actions';
  appServerControlQuickSettingsActions.hidden = true;
  appServerControlQuickSettingsRow.appendChild(appServerControlQuickSettingsActions);

  const inputRow = document.createElement('div');
  inputRow.className = 'smart-input-row';

  const editorHost = document.createElement('div');
  editorHost.className = 'smart-input-editor';

  const appServerControlAttachmentHost = document.createElement('div');
  appServerControlAttachmentHost.className = 'smart-input-attachments';
  appServerControlAttachmentHost.hidden = true;

  const textareaShell = document.createElement('div');
  textareaShell.className = 'smart-input-textarea-shell';

  const textarea = document.createElement('textarea');
  textarea.className = 'smart-input-textarea';
  textarea.rows = 1;
  textarea.placeholder = t('smartInput.placeholder');
  args.resizeTextarea(textarea);
  textarea.addEventListener('beforeinput', (event) => {
    args.onTextareaBeforeInput(event, textarea);
  });
  textarea.addEventListener('cut', (event) => {
    args.onTextareaCut(event, textarea);
  });
  textarea.addEventListener('input', () => {
    args.onTextareaInput(textarea);
  });
  textarea.addEventListener('focus', args.onTextareaFocus);
  textarea.addEventListener('paste', args.onTextareaPaste);
  textarea.addEventListener('select', () => {
    args.onTextareaSelect(textarea);
  });
  textarea.addEventListener('keydown', (event) => {
    args.onTextareaKeydown(event, textarea);
  });

  const composerExpandBtn = document.createElement('button');
  composerExpandBtn.type = 'button';
  composerExpandBtn.className = 'smart-input-expand-toggle';
  composerExpandBtn.addEventListener('pointerdown', (event) => {
    event.preventDefault();
    event.stopPropagation();
  });
  composerExpandBtn.addEventListener('click', args.onExpandToggleClick);
  syncSmartInputComposerExpandToggleState(composerExpandBtn, false);

  const escapeBtn = document.createElement('button');
  escapeBtn.type = 'button';
  escapeBtn.className = 'smart-input-escape-btn';
  escapeBtn.textContent = 'Esc';
  escapeBtn.setAttribute('aria-label', t('smartInput.escape'));
  escapeBtn.addEventListener('pointerdown', (event) => {
    event.preventDefault();
    event.stopPropagation();
  });
  escapeBtn.addEventListener('click', args.onEscapeClick);

  const sendBtn = document.createElement('button');
  sendBtn.type = 'button';
  sendBtn.className = 'smart-input-send-btn';
  sendBtn.innerHTML =
    '<svg viewBox="0 0 24 24" width="21" height="21" fill="currentColor" aria-hidden="true" focusable="false"><path d="M2.01 21L23 12 2.01 3 2 10l15 2-15 2z"/></svg>';
  sendBtn.title = t('smartInput.sendGestureHint');
  sendBtn.setAttribute('aria-label', t('smartInput.send'));
  sendBtn.addEventListener('dblclick', args.onSendDoubleClick);
  sendBtn.addEventListener('pointerdown', args.onSendPointerDown);
  for (const eventName of ['pointerup', 'pointercancel', 'pointerleave']) {
    sendBtn.addEventListener(eventName, args.onSendPointerEnd);
  }
  sendBtn.addEventListener('click', args.onSendClick);

  const toolsToggleBtn = document.createElement('button');
  toolsToggleBtn.type = 'button';
  toolsToggleBtn.className = 'smart-input-tools-toggle';
  toolsToggleBtn.innerHTML =
    '<svg viewBox="0 0 24 24" width="18" height="18" aria-hidden="true" focusable="false"><path d="M12 5v14M5 12h14" stroke="currentColor" stroke-width="2.35" stroke-linecap="round"/></svg>';
  toolsToggleBtn.title = t('smartInput.tools');
  toolsToggleBtn.setAttribute('aria-label', t('smartInput.tools'));
  toolsToggleBtn.setAttribute('aria-haspopup', 'menu');
  toolsToggleBtn.addEventListener('pointerdown', args.onToolsTogglePointerDown);
  toolsToggleBtn.addEventListener('click', args.onToolsToggleClick);

  const inlineToolHost = document.createElement('div');
  inlineToolHost.className = 'smart-input-inline-tools';
  inlineToolHost.hidden = true;

  const photoInput = document.createElement('input');
  photoInput.type = 'file';
  photoInput.accept = 'image/*';
  photoInput.capture = 'environment';
  photoInput.hidden = true;
  photoInput.addEventListener('change', () => {
    if (photoInput.files?.length) {
      args.onPhotoInputChange(photoInput.files);
    }
    photoInput.value = '';
  });

  const attachInput = document.createElement('input');
  attachInput.type = 'file';
  attachInput.multiple = true;
  attachInput.hidden = true;
  attachInput.addEventListener('change', () => {
    if (attachInput.files?.length) {
      args.onAttachInputChange(attachInput.files);
    }
    attachInput.value = '';
  });

  const toolsPanel = document.createElement('div');
  toolsPanel.className = 'manager-bar-action-popover smart-input-tools-surface';
  toolsPanel.hidden = true;

  editorHost.appendChild(appServerControlAttachmentHost);
  textareaShell.appendChild(textarea);
  textareaShell.appendChild(composerExpandBtn);
  editorHost.appendChild(textareaShell);
  inputRow.appendChild(editorHost);
  inputRow.appendChild(inlineToolHost);
  inputRow.appendChild(escapeBtn);
  inputRow.appendChild(sendBtn);
  inputRow.appendChild(toolsToggleBtn);
  inputRow.appendChild(toolsPanel);
  inputRow.appendChild(photoInput);
  inputRow.appendChild(attachInput);

  return {
    attachInput,
    composerExpandBtn,
    inlineToolHost,
    inputRow,
    appServerControlAttachmentHost,
    appServerControlQuickSettingsActions,
    appServerControlEffortSelect,
    appServerControlFastToggle,
    appServerControlModelSelect,
    appServerControlPermissionSelect,
    appServerControlPlanSelect,
    appServerControlQuickSettingsRow,
    photoInput,
    sendBtn,
    textarea,
    toolsPanel,
    toolsStrip: args.createToolsStrip(),
    toolsToggleBtn,
  };
}

export function syncSmartInputComposerExpandToggleState(
  button: HTMLButtonElement,
  expanded: boolean,
): void {
  button.setAttribute('aria-pressed', expanded ? 'true' : 'false');
  button.setAttribute(
    'aria-label',
    expanded ? t('smartInput.collapseComposer') : t('smartInput.expandComposer'),
  );
  button.title = expanded ? t('smartInput.collapseComposer') : t('smartInput.expandComposer');
  button.dataset.expanded = expanded ? 'true' : 'false';
  button.innerHTML = expanded
    ? '<svg viewBox="0 0 24 24" width="16" height="16" aria-hidden="true" focusable="false"><path d="M15 4h5v5M20 4l-6 6M9 20H4v-5M4 20l6-6M4 9V4h5M4 4l6 6M20 15v5h-5M20 20l-6-6" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>'
    : '<svg viewBox="0 0 24 24" width="16" height="16" aria-hidden="true" focusable="false"><path d="M9 4H4v5M4 4l6 6M15 20h5v-5M20 20l-6-6M20 9V4h-5M20 4l-6 6M4 15v5h5M4 20l6-6" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>';
}

export function createToolButtonsStrip(args: CreateToolButtonsStripArgs): HTMLDivElement {
  const strip = document.createElement('div');
  strip.className = 'smart-input-tools-strip';

  for (const tool of TOOL_ORDER) {
    strip.appendChild(createToolButton(tool, true, args));
  }

  const integrationButton = document.createElement('button');
  integrationButton.type = 'button';
  integrationButton.dataset.tool = 'tlbx-integration';
  integrationButton.classList.add('smart-input-tool-button', 'smart-input-integration-btn');
  integrationButton.innerHTML = `<span class="smart-input-tool-icon" aria-hidden="true"><svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3l1.9 4.6L18.5 9.5l-4.6 1.9L12 16l-1.9-4.6L5.5 9.5l4.6-1.9L12 3z"/><path d="M19 15l.9 2.1L22 18l-2.1.9L19 21l-.9-2.1L16 18l2.1-.9L19 15z"/></svg></span><span class="smart-input-tool-label">${t('smartInput.improveTlbxIntegration')}</span>`;
  integrationButton.title = t('smartInput.improveTlbxIntegration');
  integrationButton.addEventListener('click', (event) => {
    args.onImproveIntegrationClick(event);
  });
  strip.appendChild(integrationButton);

  return strip;
}

export function createToolButton(
  tool: ToolKind,
  pinOnUse: boolean,
  args: CreateToolButtonsStripArgs,
): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.dataset.tool = tool;
  button.classList.add('smart-input-tool-button');

  switch (tool) {
    case 'mic':
      button.classList.add('smart-input-mic-btn');
      button.innerHTML = `<span class="smart-input-tool-icon" aria-hidden="true"><svg viewBox="0 0 24 24" width="20" height="20" fill="currentColor"><path d="M12 14c1.66 0 3-1.34 3-3V5c0-1.66-1.34-3-3-3S9 3.34 9 5v6c0 1.66 1.34 3 3 3zm-1-9c0-.55.45-1 1-1s1 .45 1 1v6c0 .55-.45 1-1 1s-1-.45-1-1V5zm6 6c0 2.76-2.24 5-5 5s-5-2.24-5-5H5c0 3.53 2.61 6.43 6 6.92V21h2v-3.08c3.39-.49 6-3.39 6-6.92h-2z"/></svg></span><span class="smart-input-tool-label">${t('smartInput.mic')}</span>`;
      button.title = t('smartInput.mic');
      button.hidden = !args.canUseVoice;
      button.addEventListener('pointerdown', (event) => {
        args.onMicPointerDown(pinOnUse, event);
      });
      button.addEventListener('pointercancel', args.onMicPointerCancel);
      button.addEventListener('pointerup', args.onMicPointerUp);
      button.addEventListener('pointerleave', args.onMicPointerLeave);
      break;
    case 'attach':
      button.classList.add('smart-input-attach-btn');
      button.innerHTML = `<span class="smart-input-tool-icon" aria-hidden="true"><svg viewBox="0 0 24 24" width="20" height="20" fill="currentColor"><path d="M16.5 6v11.5c0 2.21-1.79 4-4 4s-4-1.79-4-4V5a2.5 2.5 0 0 1 5 0v10.5c0 .55-.45 1-1 1s-1-.45-1-1V6H10v9.5a2.5 2.5 0 0 0 5 0V5c0-2.21-1.79-4-4-4S7 2.79 7 5v12.5c0 3.04 2.46 5.5 5.5 5.5s5.5-2.46 5.5-5.5V6h-1.5z"/></svg></span><span class="smart-input-tool-label">${t('smartInput.attach')}</span>`;
      button.title = t('smartInput.attach');
      button.addEventListener('click', (event) => {
        args.onAttachClick(pinOnUse, event);
      });
      break;
    case 'photo':
      button.classList.add('smart-input-photo-btn');
      button.innerHTML = `<span class="smart-input-tool-icon" aria-hidden="true"><svg viewBox="0 0 24 24" width="20" height="20" fill="currentColor"><path d="M12 15.2a3.2 3.2 0 1 0 0-6.4 3.2 3.2 0 0 0 0 6.4z"/><path d="M9 2 7.17 4H4c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2h-3.17L15 2H9zm3 15c-2.76 0-5-2.24-5-5s2.24-5 5-5 5 2.24 5 5-2.24 5-5 5z"/></svg></span><span class="smart-input-tool-label">${t('smartInput.photo')}</span>`;
      button.title = t('smartInput.photo');
      button.addEventListener('click', (event) => {
        args.onPhotoClick(pinOnUse, event);
      });
      break;
  }

  return button;
}

export function openFileInputPicker(input: HTMLInputElement): void {
  try {
    if (typeof input.showPicker === 'function') {
      input.showPicker();
      return;
    }
  } catch {
    // Fall back to click() when the browser rejects showPicker on this surface.
  }

  input.click();
}

export function renderTerminalStatusRow(args: RenderTerminalStatusRowArgs): boolean {
  let renderedAny = false;
  if (args.autoSendEnabled) {
    const autoSendPill = document.createElement('div');
    autoSendPill.className = 'adaptive-footer-status-pill';
    autoSendPill.textContent = t('smartInput.autoSend');
    args.footerStatusHost.appendChild(autoSendPill);
    renderedAny = true;
  }

  return renderedAny;
}

export function createTerminalTouchToggleButton(
  args: CreateTerminalTouchToggleButtonArgs,
): HTMLButtonElement {
  const keysToggle = document.createElement('button');
  keysToggle.type = 'button';
  keysToggle.className = 'adaptive-footer-context-toggle adaptive-footer-status-toggle';
  keysToggle.innerHTML = `<span class="adaptive-footer-status-toggle-icon" aria-hidden="true"><svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="5" width="18" height="14" rx="2"/><path d="M7 9h.01M11 9h.01M15 9h.01M17 13H7"/></svg></span><span class="adaptive-footer-status-toggle-label">${args.expanded ? t('smartInput.keysHide') : t('smartInput.keysShow')}</span>`;
  keysToggle.setAttribute('aria-pressed', args.expanded ? 'true' : 'false');
  keysToggle.setAttribute(
    'aria-label',
    args.expanded ? t('smartInput.keysHide') : t('smartInput.keysShow'),
  );
  keysToggle.dataset.expanded = args.expanded ? 'true' : 'false';
  keysToggle.addEventListener('click', args.onToggle);
  return keysToggle;
}

export function localizeEffortLabel(value: string | null | undefined): string {
  const normalized = value?.trim().toLowerCase();
  if (!normalized) return t('smartInput.effortDefault');
  const map: Record<string, string> = {
    none: 'smartInput.effortNone',
    minimal: 'smartInput.effortMinimal',
    low: 'smartInput.effortLow',
    medium: 'smartInput.effortMedium',
    high: 'smartInput.effortHigh',
    xhigh: 'smartInput.effortXHigh',
  };
  const key = map[normalized];
  if (['max', 'ultra', 'persistent'].includes(normalized)) {
    return normalized.charAt(0).toUpperCase() + normalized.slice(1);
  }
  return key ? t(key) : (value ?? '').trim();
}

export function formatAppServerControlQuickSettingsSummary(
  draft: {
    effort?: string | null;
    fastMode?: string;
    model?: string | null;
    modelOptions?: readonly AppServerControlQuickSettingsOption[];
    permissionMode?: string;
    planMode: string;
  },
  provider?: string | null,
): string {
  const modelValue = draft.model?.trim() || '';
  const modelLabel =
    (modelValue &&
      draft.modelOptions?.find((option) => option.value === modelValue)?.label.trim()) ||
    modelValue ||
    t('smartInput.effortDefault');
  const parts = [modelLabel, localizeEffortLabel(draft.effort)];
  if (provider === 'codex') {
    parts.push(
      t(
        draft.permissionMode === 'auto'
          ? 'smartInput.permissionFullAccess'
          : 'smartInput.codexWorkspace',
      ),
    );
  } else if (provider === 'antigravity') {
    if (draft.permissionMode === 'full-access') {
      parts.push(t('smartInput.permissionFullAccess'));
    } else if (draft.permissionMode === 'auto') {
      parts.push(t('smartInput.permissionAuto'));
    }
  } else {
    parts.push(
      draft.planMode === 'on' ? t('smartInput.summaryPlanOn') : t('smartInput.summaryPlanOff'),
    );
  }
  if (draft.fastMode === 'on') {
    parts.push(t('smartInput.summaryFast'));
  }
  return parts.join(' · ');
}

export function setAppServerControlQuickSettingsDropdownOptions(
  select: HTMLSelectElement,
  options: readonly AppServerControlQuickSettingsOption[],
): void {
  const nextSignature = options
    .map((option) => `${option.value}\u0000${option.label}\u0000${option.description ?? ''}`)
    .join('\u0001');
  if (select.dataset.tlbxOptionsSignature === nextSignature) {
    return;
  }

  const previousValue = select.value;
  select.replaceChildren();

  for (const option of options) {
    const optionEl = document.createElement('option');
    optionEl.value = option.value;
    optionEl.textContent = option.label;
    if (option.description) {
      optionEl.title = option.description;
    }
    select.appendChild(optionEl);
  }

  if ([...select.options].some((option) => option.value === previousValue)) {
    select.value = previousValue;
  }

  select.dataset.tlbxOptionsSignature = nextSignature;
  select.dispatchEvent(new Event('midterm:options'));
}

export function setAppServerControlQuickSettingsDropdownDisabled(
  select: HTMLSelectElement,
  disabled: boolean,
): void {
  if (select.disabled === disabled) {
    return;
  }

  select.disabled = disabled;
  select.dispatchEvent(new Event('midterm:disabled'));
}

type QuickSettingsFieldIconKind = 'model' | 'effort' | 'permissions' | 'fast';

const QUICK_SETTINGS_FIELD_ICONS: Record<QuickSettingsFieldIconKind, string> = {
  model:
    '<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><path d="M8 1.5l1.6 3.7L13.5 6.8l-3.9 1.6L8 12.1 6.4 8.4 2.5 6.8l3.9-1.6z"/><path d="M12.5 11.5l.7 1.6 1.6.7-1.6.7-.7 1.6-.7-1.6-1.6-.7 1.6-.7z"/></svg>',
  effort:
    '<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><path d="M2.5 11.5a5.5 5.5 0 1 1 11 0"/><path d="M8 11.5l2.8-3.6"/><circle cx="8" cy="11.5" r="1"/></svg>',
  permissions:
    '<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><path d="M8 1.8l5 2v4.1c0 3.1-2.1 5.3-5 6.3-2.9-1-5-3.2-5-6.3V3.8z"/></svg>',
  fast: '<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><path d="M9 1.8L3.8 9h4.1L7 14.2 12.2 7H8.1z"/></svg>',
};

function createAppServerControlQuickSettingsField(
  labelText: string,
  control: HTMLElement,
  iconKind?: QuickSettingsFieldIconKind,
): HTMLDivElement {
  const field = document.createElement('div');
  field.className = 'smart-input-appServerControl-field';
  field.title = labelText;
  field.dataset.settingName = labelText;

  if (iconKind) {
    const label = document.createElement('span');
    label.className = 'smart-input-appServerControl-label smart-input-appServerControl-label-icon';
    label.innerHTML = QUICK_SETTINGS_FIELD_ICONS[iconKind];
    label.setAttribute('aria-hidden', 'true');
    field.appendChild(label);
  }

  field.appendChild(control);
  const icon = field.querySelector('.smart-input-appServerControl-label-icon');
  if (icon) {
    const name = document.createElement('span');
    name.className = 'smart-input-setting-name';
    name.textContent = labelText;
    icon.append(name);
  }
  return field;
}

function createAppServerControlQuickSettingsDropdown(
  select: HTMLSelectElement,
  iconKind?: QuickSettingsFieldIconKind,
): HTMLDivElement {
  const wrapper = document.createElement('div');
  wrapper.className = 'smart-input-appServerControl-dropdown';

  select.classList.add('smart-input-appServerControl-control-native');
  select.tabIndex = -1;
  select.setAttribute('aria-hidden', 'true');

  const trigger = document.createElement('button');
  trigger.type = 'button';
  trigger.className =
    'smart-input-appServerControl-control smart-input-appServerControl-dropdown-trigger';
  trigger.setAttribute('aria-haspopup', 'menu');
  trigger.setAttribute('aria-expanded', 'false');

  if (iconKind) {
    const triggerIcon = document.createElement('span');
    triggerIcon.className =
      'smart-input-appServerControl-label smart-input-appServerControl-label-icon';
    triggerIcon.innerHTML = QUICK_SETTINGS_FIELD_ICONS[iconKind];
    triggerIcon.setAttribute('aria-hidden', 'true');
    trigger.appendChild(triggerIcon);
  }

  const triggerLabel = document.createElement('span');
  triggerLabel.className = 'smart-input-appServerControl-dropdown-trigger-label';

  const triggerChevron = document.createElement('span');
  triggerChevron.className = 'smart-input-appServerControl-dropdown-trigger-chevron';
  triggerChevron.textContent = '▾';

  trigger.appendChild(triggerLabel);
  trigger.appendChild(triggerChevron);

  const menu = document.createElement('div');
  menu.className = 'manager-bar-action-popover smart-input-appServerControl-dropdown-menu hidden';

  if (iconKind === 'effort') menu.classList.add('smart-input-effort-menu');

  const closeMenu = (): void => {
    menu.classList.add('hidden');
    wrapper.classList.remove('smart-input-appServerControl-dropdown-open-up');
    trigger.setAttribute('aria-expanded', 'false');
  };

  const syncDisabledState = (): void => {
    const disabled = select.disabled;
    trigger.disabled = disabled;
    trigger.setAttribute('aria-disabled', disabled ? 'true' : 'false');
    wrapper.classList.toggle('smart-input-appServerControl-dropdown-disabled', disabled);
    if (disabled) {
      closeMenu();
    }
  };

  const updateMenuPlacement = (): void => {
    if (menu.classList.contains('hidden')) {
      wrapper.classList.remove('smart-input-appServerControl-dropdown-open-up');
      return;
    }

    const viewportPadding = 12;
    const gap = 8;
    const bounds = getSafeViewportBounds();
    const left = bounds.left + viewportPadding;
    const right = bounds.right - viewportPadding;
    const top = bounds.top + viewportPadding;
    const bottom = bounds.bottom - viewportPadding;
    const usableWidth = Math.max(1, right - left);
    const usableHeight = Math.max(1, bottom - top);
    const triggerRect = trigger.getBoundingClientRect();
    const anchorRect =
      wrapper
        .closest<HTMLElement>('.smart-input-appServerControl-field')
        ?.getBoundingClientRect() ?? triggerRect;
    const availableBelow = Math.max(0, bottom - anchorRect.bottom - gap);
    const availableAbove = Math.max(0, anchorRect.top - gap - top);
    // Fixed viewport coordinates escape the sheet; keyboard insets still bound the menu.
    menu.style.position = 'fixed';
    menu.style.right = 'auto';
    menu.style.bottom = 'auto';
    menu.style.width = 'max-content';
    menu.style.minWidth = `${Math.min(Math.max(iconKind === 'effort' ? 120 : 148, triggerRect.width), usableWidth)}px`;
    menu.style.maxWidth = `${usableWidth}px`;
    menu.style.maxHeight = `${Math.min(usableHeight, Math.max(88, availableBelow, availableAbove))}px`;
    const menuRect = menu.getBoundingClientRect();
    const openUp =
      availableBelow < Math.min(menuRect.height, 220) && availableAbove > availableBelow;
    menu.style.left = `${Math.max(left, Math.min(triggerRect.right - menuRect.width, right - menuRect.width))}px`;
    menu.style.top = `${Math.max(
      top,
      Math.min(
        openUp ? anchorRect.top - gap - menuRect.height : anchorRect.bottom + gap,
        bottom - menuRect.height,
      ),
    )}px`;
    wrapper.classList.toggle('smart-input-appServerControl-dropdown-open-up', openUp);
  };

  const rebuildMenu = (): void => {
    menu.replaceChildren();
    for (const option of [...select.options]) {
      const optionButton = document.createElement('button');
      optionButton.type = 'button';
      optionButton.className =
        'manager-bar-action-popover-btn smart-input-appServerControl-dropdown-option';
      optionButton.dataset.value = option.value;
      optionButton.textContent = option.textContent || option.value;
      optionButton.title = option.title || option.textContent || option.value;
      optionButton.addEventListener('click', (event) => {
        event.preventDefault();
        event.stopPropagation();
        const configureState = select.closest<HTMLElement>('.smart-input-appServerControl-field')
          ?.dataset.configureState;
        // Native Codex sends no updated notification for unchanged settings.
        // Retry the same value only after an explicit failed/unknown outcome.
        if (
          select.value !== option.value ||
          configureState === 'unconfirmed' ||
          configureState === 'targetUnavailable'
        ) {
          select.value = option.value;
          select.dispatchEvent(new Event('change', { bubbles: false }));
        }
        syncSelection();
        closeMenu();
      });
      menu.appendChild(optionButton);
    }
    syncSelection();
  };

  const syncSelection = (): void => {
    const selectedOption = [...select.options].find((option) => option.value === select.value);
    triggerLabel.textContent = selectedOption ? selectedOption.textContent.trim() : '';
    menu
      .querySelectorAll<HTMLButtonElement>('.smart-input-appServerControl-dropdown-option')
      .forEach((button) => {
        button.classList.toggle('is-selected', button.dataset.value === select.value);
      });
  };

  rebuildMenu();

  trigger.addEventListener('click', (event) => {
    if (select.disabled) {
      closeMenu();
      return;
    }

    event.preventDefault();
    event.stopPropagation();
    const nextOpen = menu.classList.contains('hidden');
    document
      .querySelectorAll<HTMLElement>('.smart-input-appServerControl-dropdown-menu:not(.hidden)')
      .forEach((openMenu) => {
        if (openMenu !== menu) {
          openMenu.classList.add('hidden');
        }
      });
    document
      .querySelectorAll<HTMLButtonElement>(
        '.smart-input-appServerControl-dropdown-trigger[aria-expanded="true"]',
      )
      .forEach((openTrigger) => {
        if (openTrigger !== trigger) {
          openTrigger.setAttribute('aria-expanded', 'false');
        }
      });
    if (!nextOpen) {
      closeMenu();
      return;
    }

    menu.classList.remove('hidden');
    updateMenuPlacement();
    trigger.setAttribute('aria-expanded', 'true');
  });

  document.addEventListener('click', (event) => {
    const target = event.target;
    if (!(target instanceof Node) || !wrapper.contains(target)) {
      closeMenu();
    }
  });
  window.addEventListener('resize', updateMenuPlacement);
  window.visualViewport?.addEventListener('resize', updateMenuPlacement);
  window.visualViewport?.addEventListener('scroll', updateMenuPlacement);
  document.addEventListener('scroll', updateMenuPlacement, true);

  select.addEventListener('midterm:options', rebuildMenu);
  select.addEventListener('midterm:disabled', syncDisabledState);
  select.addEventListener('change', syncSelection);
  select.addEventListener('midterm:sync', syncSelection);
  syncSelection();
  syncDisabledState();

  wrapper.appendChild(select);
  wrapper.appendChild(trigger);
  wrapper.appendChild(menu);
  return wrapper;
}
