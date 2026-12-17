/**
 * Settings Tab Navigation
 *
 * Manages the tabbed interface for the settings panel.
 */

import { startLatencyMeasurement, stopLatencyMeasurement } from '../diagnostics';
import { setVaultVisible } from './vault';
import { initModsSettingsPanel, refreshModsSettingsPanel } from '../mods';

export type SettingsTab =
  | 'appearance'
  | 'mods'
  | 'ai-voice'
  | 'link'
  | 'terminal'
  | 'sessions'
  | 'security'
  | 'secrets'
  | 'updates'
  | 'advanced';

const STORAGE_KEY = 'settings-tab';
const DEFAULT_TAB: SettingsTab = 'appearance';
const VALID_TABS: SettingsTab[] = [
  'appearance',
  'mods',
  'ai-voice',
  'link',
  'terminal',
  'sessions',
  'security',
  'secrets',
  'updates',
  'advanced',
];

let activeTab: SettingsTab = DEFAULT_TAB;
let initialized = false;

export function initSettingsTabs(): void {
  if (initialized) {
    restoreLastTab();
    return;
  }

  bindTabEvents();
  restoreLastTab();
  initialized = true;
}

export function switchSettingsTab(tab: SettingsTab): void {
  if (!isValidTab(tab)) return;

  activeTab = tab;
  if (tab !== 'security' && tab !== 'link') {
    window.dispatchEvent(new Event('tlbx-connect-setup-close'));
  }
  localStorage.setItem(STORAGE_KEY, tab);

  document.querySelectorAll('.settings-tab').forEach((btn) => {
    const isActive = btn.getAttribute('data-tab') === tab;
    btn.classList.toggle('active', isActive);
    btn.setAttribute('aria-selected', String(isActive));
  });

  document.querySelectorAll('.settings-panel').forEach((panel) => {
    const isActive = panel.getAttribute('data-panel') === tab;
    panel.classList.toggle('hidden', !isActive);
  });

  setVaultVisible(tab === 'secrets');

  if (tab === 'advanced') {
    startLatencyMeasurement();
  } else {
    stopLatencyMeasurement();
  }

  if (tab === 'mods') {
    initModsSettingsPanel();
    void refreshModsSettingsPanel();
  }
}

export function getActiveSettingsTab(): SettingsTab {
  return activeTab;
}

function bindTabEvents(): void {
  document.querySelectorAll('.settings-tab').forEach((btn) => {
    btn.addEventListener('click', () => {
      const tab = btn.getAttribute('data-tab');
      if (tab) switchSettingsTab(tab as SettingsTab);
    });
  });
}

function restoreLastTab(): void {
  const saved = normalizeStoredSettingsTab(localStorage.getItem(STORAGE_KEY));
  if (saved) {
    switchSettingsTab(saved);
  } else {
    switchSettingsTab(DEFAULT_TAB);
  }
}

function isValidTab(tab: string): tab is SettingsTab {
  return VALID_TABS.includes(tab as SettingsTab);
}

const LEGACY_TAB_MAP: Record<string, SettingsTab> = {
  general: 'updates',
  updates: 'updates',
  hub: 'link',
  link: 'link',
  'connected-hosts': 'link',
  security: 'security',
  appearance: 'appearance',
  hotkeys: 'appearance',
  'command-bay': 'sessions',
  workflow: 'sessions',
  behavior: 'sessions',
  sessions: 'sessions',
  terminal: 'terminal',
  agent: 'ai-voice',
  'agent-ui': 'ai-voice',
  'ai-agents': 'ai-voice',
  'ai-voice': 'ai-voice',
  diagnostics: 'advanced',
  advanced: 'advanced',
};

export function normalizeStoredSettingsTab(tab: string | null): SettingsTab | null {
  if (!tab) return null;
  return LEGACY_TAB_MAP[tab] ?? (isValidTab(tab) ? tab : null);
}
