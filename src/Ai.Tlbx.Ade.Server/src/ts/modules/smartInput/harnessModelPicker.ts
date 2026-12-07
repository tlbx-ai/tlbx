import { getAgentHarnessCatalog } from '../../api/client';
import type { AgentHarnessCatalogEntryDto } from '../../api/types';
import { getSafeViewportBounds } from '../../utils/safeViewport';
import { t } from '../i18n';

export interface HarnessModelPickerOptions {
  select: HTMLSelectElement;
  iconSvg: string;
  getActiveProvider: () => string | null;
  onSwitchHarness: (targetProvider: string, targetModel: string | null) => void;
}

let cachedHarnesses: AgentHarnessCatalogEntryDto[] | null = null;
let cachedAtMs = 0;
const CACHE_TTL_MS = 30_000;

async function loadHarnesses(force = false): Promise<AgentHarnessCatalogEntryDto[]> {
  const now = Date.now();
  if (!force && cachedHarnesses && now - cachedAtMs < CACHE_TTL_MS) {
    return cachedHarnesses;
  }
  try {
    const res = await getAgentHarnessCatalog();
    cachedHarnesses = res.harnesses;
    cachedAtMs = Date.now();
    return cachedHarnesses;
  } catch {
    return cachedHarnesses ?? [];
  }
}

export function invalidateHarnessCatalogCache(): void {
  cachedAtMs = 0;
}

function normalizeProvider(value: string | null | undefined): string {
  return (value ?? '').trim().toLowerCase();
}

function formatProviderDisplay(
  profile: string,
  harnesses: readonly AgentHarnessCatalogEntryDto[],
): string {
  const norm = normalizeProvider(profile);
  const found = harnesses.find((h) => normalizeProvider(h.profile) === norm);
  if (found) return found.name;
  switch (norm) {
    case 'codex':
      return 'Codex';
    case 'claude':
      return 'Claude Code';
    case 'antigravity':
      return 'Antigravity';
    case 'grok':
      return 'Grok Build';
    case 'opencode':
      return 'OpenCode';
    case 'gemini':
      return 'Gemini CLI';
    case 'copilot':
      return 'Copilot CLI';
    default:
      return profile;
  }
}

export function createHarnessModelPickerDropdown(
  options: HarnessModelPickerOptions,
): HTMLDivElement {
  const { select, iconSvg, getActiveProvider, onSwitchHarness } = options;

  const wrapper = document.createElement('div');
  wrapper.className = 'smart-input-appServerControl-dropdown smart-input-appServerControl-model';

  select.classList.add('smart-input-appServerControl-control-native');
  select.tabIndex = -1;
  select.setAttribute('aria-hidden', 'true');

  const trigger = document.createElement('button');
  trigger.type = 'button';
  trigger.className =
    'smart-input-appServerControl-control smart-input-appServerControl-dropdown-trigger';
  trigger.setAttribute('aria-haspopup', 'menu');
  trigger.setAttribute('aria-expanded', 'false');

  const triggerIcon = document.createElement('span');
  triggerIcon.className =
    'smart-input-appServerControl-label smart-input-appServerControl-label-icon';
  triggerIcon.innerHTML = iconSvg;
  triggerIcon.setAttribute('aria-hidden', 'true');
  trigger.appendChild(triggerIcon);

  const triggerHarnessBadge = document.createElement('span');
  triggerHarnessBadge.className = 'smart-input-harness-trigger-badge';
  trigger.appendChild(triggerHarnessBadge);

  const triggerLabel = document.createElement('span');
  triggerLabel.className = 'smart-input-appServerControl-dropdown-trigger-label';
  trigger.appendChild(triggerLabel);

  const triggerChevron = document.createElement('span');
  triggerChevron.className = 'smart-input-appServerControl-dropdown-trigger-chevron';
  triggerChevron.textContent = '▾';
  trigger.appendChild(triggerChevron);

  const menu = document.createElement('div');
  menu.className =
    'manager-bar-action-popover smart-input-appServerControl-dropdown-menu smart-input-harness-model-menu hidden';

  const harnessPane = document.createElement('div');
  harnessPane.className = 'smart-input-harness-pane';
  const harnessPaneHeader = document.createElement('div');
  harnessPaneHeader.className = 'smart-input-harness-pane-header';
  harnessPaneHeader.textContent = t('smartInput.harnessLevelTitle');
  const harnessList = document.createElement('div');
  harnessList.className = 'smart-input-harness-list';
  harnessPane.append(harnessPaneHeader, harnessList);

  const modelPane = document.createElement('div');
  modelPane.className = 'smart-input-model-pane';
  const modelPaneHeader = document.createElement('div');
  modelPaneHeader.className = 'smart-input-harness-pane-header smart-input-model-pane-header';
  const modelList = document.createElement('div');
  modelList.className = 'smart-input-model-list';
  modelPane.append(modelPaneHeader, modelList);

  menu.append(harnessPane, modelPane);

  let harnesses: AgentHarnessCatalogEntryDto[] = cachedHarnesses ?? [];
  let selectedHarness = '';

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

  const syncTriggerLabel = (): void => {
    const activeProvider = normalizeProvider(getActiveProvider());
    const selectedOption =
      select.selectedOptions[0] ??
      [...select.options].find((opt) => opt.value === select.value) ??
      select.options[0];
    const modelText = selectedOption?.textContent || select.value || t('smartInput.defaultModel');
    const providerDisplay = activeProvider ? formatProviderDisplay(activeProvider, harnesses) : '';
    triggerHarnessBadge.textContent = providerDisplay;
    triggerHarnessBadge.hidden = !providerDisplay;
    triggerLabel.textContent = modelText;
    trigger.title = providerDisplay ? `${providerDisplay} · ${modelText}` : modelText;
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

    const fixedWidth = Math.min(480, usableWidth);
    const maxAllowedHeight = Math.min(340, usableHeight);
    const bestAvailableHeight = Math.max(availableBelow, availableAbove);
    const fixedHeight = Math.min(maxAllowedHeight, Math.max(200, bestAvailableHeight));
    const openUp = availableBelow < fixedHeight && availableAbove >= availableBelow;

    menu.style.position = 'fixed';
    menu.style.right = 'auto';
    menu.style.bottom = 'auto';
    menu.style.width = `${fixedWidth}px`;
    menu.style.minWidth = `${fixedWidth}px`;
    menu.style.maxWidth = `${fixedWidth}px`;
    menu.style.height = `${fixedHeight}px`;
    menu.style.maxHeight = `${fixedHeight}px`;

    menu.style.left = `${Math.max(left, Math.min(triggerRect.left, right - fixedWidth))}px`;
    menu.style.top = `${Math.max(
      top,
      Math.min(
        openUp ? anchorRect.top - gap - fixedHeight : anchorRect.bottom + gap,
        bottom - fixedHeight,
      ),
    )}px`;
    wrapper.classList.toggle('smart-input-appServerControl-dropdown-open-up', openUp);
  };

  const renderSameHarnessModels = (): void => {
    for (const option of [...select.options]) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'manager-bar-action-popover-btn smart-input-appServerControl-dropdown-option';
      btn.dataset.value = option.value;
      btn.textContent = option.textContent || option.value;
      btn.title = option.title || option.textContent || option.value;
      const isActive = option.value === select.value;
      btn.classList.toggle('active', isActive);
      btn.setAttribute('aria-selected', String(isActive));
      btn.addEventListener('click', (event) => {
        event.stopPropagation();
        closeMenu();
        if (select.value !== option.value) {
          select.value = option.value;
          syncTriggerLabel();
          select.dispatchEvent(new Event('change', { bubbles: true }));
        }
        trigger.focus();
      });
      modelList.appendChild(btn);
    }
  };

  const appendSwitchModelButton = (
    normTarget: string,
    modelId: string | null,
    label: string,
    description?: string | null,
  ): void => {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className =
      'manager-bar-action-popover-btn smart-input-appServerControl-dropdown-option smart-input-model-handoff-option';
    const labelEl = document.createElement('span');
    labelEl.className = 'smart-input-model-option-label';
    labelEl.textContent = label;
    btn.appendChild(labelEl);
    if (description) {
      const descEl = document.createElement('span');
      descEl.className = 'smart-input-model-option-desc';
      descEl.textContent = description;
      btn.appendChild(descEl);
    }
    btn.title = description ? `${label} — ${description}` : label;
    btn.addEventListener('click', (event) => {
      event.stopPropagation();
      closeMenu();
      onSwitchHarness(normTarget, modelId);
      trigger.focus();
    });
    modelList.appendChild(btn);
  };

  const renderModelsForHarness = (targetProvider: string): void => {
    const activeProvider = normalizeProvider(getActiveProvider());
    const normTarget = normalizeProvider(targetProvider);
    const isSameHarness = normTarget === activeProvider;
    const catalogEntry = harnesses.find((h) => normalizeProvider(h.profile) === normTarget);
    const displayName = formatProviderDisplay(normTarget, harnesses);

    modelPaneHeader.replaceChildren();
    const nameSpan = document.createElement('span');
    nameSpan.textContent = displayName || t('smartInput.modelLevelTitle');
    modelPaneHeader.appendChild(nameSpan);

    if (!isSameHarness && normTarget) {
      const handoffTag = document.createElement('span');
      handoffTag.className = 'smart-input-handoff-pill';
      handoffTag.textContent = t('smartInput.harnessHandoffBadge');
      modelPaneHeader.appendChild(handoffTag);
    }

    modelList.replaceChildren();

    if (isSameHarness) {
      renderSameHarnessModels();
      return;
    }

    const models = catalogEntry?.models ?? [];
    if (models.length === 0) {
      appendSwitchModelButton(
        normTarget,
        catalogEntry?.preferredModel ?? null,
        catalogEntry?.preferredModel || t('smartInput.defaultModel'),
        t('smartInput.harnessDefaultModelHint'),
      );
      return;
    }

    appendSwitchModelButton(normTarget, null, t('smartInput.defaultModel'));
    for (const m of models) {
      appendSwitchModelButton(normTarget, m.id, m.label || m.id, m.description);
    }
  };

  const renderHarnesses = (): void => {
    const activeProvider = normalizeProvider(getActiveProvider());
    const entries: AgentHarnessCatalogEntryDto[] = [...harnesses];
    if (activeProvider && !entries.some((h) => normalizeProvider(h.profile) === activeProvider)) {
      entries.unshift({
        profile: activeProvider,
        name: formatProviderDisplay(activeProvider, harnesses),
        protocol: 'ACP',
        supportsResume: true,
        modelsCached: true,
        models: [],
      });
    }

    if (
      !selectedHarness ||
      !entries.some((h) => normalizeProvider(h.profile) === selectedHarness)
    ) {
      selectedHarness = activeProvider || normalizeProvider(entries[0]?.profile);
    }

    harnessList.replaceChildren();
    for (const entry of entries) {
      const profile = normalizeProvider(entry.profile);
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'smart-input-harness-option';
      btn.classList.toggle('is-focused', profile === selectedHarness);
      btn.classList.toggle('is-current', profile === activeProvider);
      btn.dataset.provider = profile;

      const labelWrap = document.createElement('span');
      labelWrap.className = 'smart-input-harness-option-name';
      labelWrap.textContent = entry.name;

      const rightWrap = document.createElement('span');
      rightWrap.className = 'smart-input-harness-option-meta';
      if (profile === activeProvider) {
        const dot = document.createElement('span');
        dot.className = 'smart-input-harness-current-dot';
        dot.setAttribute('aria-hidden', 'true');
        rightWrap.appendChild(dot);
      }
      const arrow = document.createElement('span');
      arrow.className = 'smart-input-harness-chevron';
      arrow.textContent = '›';
      rightWrap.appendChild(arrow);

      btn.append(labelWrap, rightWrap);

      const activateHarnessPane = () => {
        if (selectedHarness === profile) return;
        selectedHarness = profile;
        for (const child of harnessList.children) {
          child.classList.toggle(
            'is-focused',
            (child as HTMLElement).dataset.provider === selectedHarness,
          );
        }
        renderModelsForHarness(selectedHarness);
      };

      btn.addEventListener('mouseenter', activateHarnessPane);
      btn.addEventListener('focus', activateHarnessPane);
      btn.addEventListener('click', (event) => {
        event.stopPropagation();
        activateHarnessPane();
      });

      harnessList.appendChild(btn);
    }

    renderModelsForHarness(selectedHarness);
  };

  const syncDropdown = (): void => {
    syncTriggerLabel();
    syncDisabledState();
    if (!menu.classList.contains('hidden')) {
      renderHarnesses();
      updateMenuPlacement();
    }
  };

  const openMenu = (): void => {
    if (select.disabled) return;
    harnessPaneHeader.textContent = t('smartInput.harnessLevelTitle');
    selectedHarness = normalizeProvider(getActiveProvider());
    renderHarnesses();
    menu.classList.remove('hidden');
    trigger.setAttribute('aria-expanded', 'true');
    updateMenuPlacement();
    void loadHarnesses().then((loaded) => {
      harnesses = loaded;
      syncTriggerLabel();
      if (!menu.classList.contains('hidden')) {
        renderHarnesses();
        updateMenuPlacement();
      }
    });
  };

  trigger.addEventListener('click', (event) => {
    event.stopPropagation();
    if (menu.classList.contains('hidden')) {
      openMenu();
    } else {
      closeMenu();
    }
  });

  document.addEventListener('click', (event) => {
    if (menu.classList.contains('hidden')) return;
    if (!wrapper.contains(event.target as Node)) {
      closeMenu();
    }
  });

  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && !menu.classList.contains('hidden')) {
      event.stopPropagation();
      closeMenu();
      trigger.focus();
    }
  });

  window.addEventListener('resize', () => {
    if (!menu.classList.contains('hidden')) {
      updateMenuPlacement();
    }
  });

  select.addEventListener('midterm:options', syncDropdown);
  select.addEventListener('midterm:disabled', syncDisabledState);
  select.addEventListener('change', syncDropdown);
  select.addEventListener('midterm:sync', syncDropdown);

  wrapper.append(select, trigger, menu);
  syncDropdown();
  // Warm catalog cache passively so trigger badge has exact harness names.
  void loadHarnesses().then((loaded) => {
    harnesses = loaded;
    syncTriggerLabel();
  });
  return wrapper;
}
