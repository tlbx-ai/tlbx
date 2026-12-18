import { $activeSessionId, $sessionList, getSession } from '../../stores';
import { t } from '../i18n';
import { closeGlobalHistoryView } from '../globalHistory';
import { getAgentSurfaceLabel, resolveSessionSurfaceMode } from '../sessionSurface';
import { getActiveTab, getTabLabelForSession, isTabAvailable, switchTab } from './tabManager';
import { getStandaloneDesktop, onDesktopStateChange } from '../sidebar/desktop';
import { bindPeerMenu } from '../sidebar/remotePeerLogin';
import { getDesktopTarget } from '../sidebar/remotePeersState';
import type { SessionTabId } from './tabBar';

const mobileTabPrefixes = ['btn-mobile-tab-', 'btn-mobile-strip-'];

function setMobileTabsVisible(hasTabs: boolean): void {
  const strip = document.getElementById('mobile-tab-strip');
  const topbar = document.getElementById('mobile-topbar');
  const title = document.getElementById('mobile-title');
  strip?.toggleAttribute('hidden', !hasTabs);
  title?.toggleAttribute('hidden', hasTabs);
  topbar?.classList.toggle('has-mobile-tabs', hasTabs);
}

export function syncMobileTabActionState(): void {
  const standalone = getStandaloneDesktop();
  const activeSessionId = standalone ? null : $activeSessionId.get();
  const activeTab = standalone ? 'desktop' : activeSessionId ? getActiveTab(activeSessionId) : null;
  const activeSession = activeSessionId ? getSession(activeSessionId) : null;
  const terminalLabel = activeSessionId
    ? getTabLabelForSession(activeSessionId, 'terminal')
    : t('session.terminal');
  const agentLabel = activeSession ? getAgentSurfaceLabel(activeSession) : t('sessionTabs.agent');

  setMobileTabsVisible(!!activeSessionId || !!standalone);
  const desktop = standalone ?? getDesktopTarget(activeSession);
  for (const prefix of mobileTabPrefixes) {
    syncMobileActionButton(prefix + 'terminal', {
      active: activeTab === 'terminal',
      hidden: !activeSessionId || !isTabAvailable(activeSessionId, 'terminal'),
      label: terminalLabel,
    });
    syncMobileActionButton(prefix + 'agent', {
      active: activeTab === 'agent',
      hidden:
        !activeSessionId ||
        resolveSessionSurfaceMode(activeSession) !== 'agent' ||
        !isTabAvailable(activeSessionId, 'agent'),
      label: agentLabel,
    });
    syncMobileActionButton(prefix + 'files', {
      active: activeTab === 'files',
      hidden: !activeSessionId,
      label: t('sessionTabs.files'),
    });
    syncMobileActionButton(prefix + 'desktop', {
      active: activeTab === 'desktop',
      hidden: !desktop,
      label: desktop?.protocol.toUpperCase() ?? '',
    });
  }
}

export function activateMobileTab(tab: SessionTabId): void {
  const activeId = $activeSessionId.get();
  if (!activeId || getStandaloneDesktop()) {
    return;
  }

  if (!isTabAvailable(activeId, tab)) {
    return;
  }

  closeGlobalHistoryView();
  switchTab(activeId, tab);
  syncMobileTabActionState();
}

export function closeMobileActionsMenu(): void {
  const toggleBtn = document.getElementById('btn-mobile-actions-menu');
  const dropdown = document.getElementById('mobile-actions-dropdown');
  if (!toggleBtn || !dropdown) {
    return;
  }

  dropdown.setAttribute('hidden', '');
  toggleBtn.setAttribute('aria-expanded', 'false');
}

export function bindMobileActionsMenu(): void {
  onDesktopStateChange(syncMobileTabActionState);
  for (const prefix of mobileTabPrefixes) {
    const button = document.getElementById(prefix + 'desktop');
    if (button instanceof HTMLButtonElement) {
      bindPeerMenu(button, () => {
        const standalone = getStandaloneDesktop();
        if (standalone) return standalone.nodeId;
        const activeId = $activeSessionId.get();
        return activeId ? getDesktopTarget(getSession(activeId))?.peer.nodeId : undefined;
      });
    }
  }
  let previousSurface = '';
  $sessionList.subscribe((sessions) => {
    const activeId = $activeSessionId.get();
    const session = sessions.find((candidate) => candidate.id === activeId);
    const surface = [
      activeId,
      session?.appServerControlOnly,
      session?.profileHint ?? session?.supervisor?.profile,
    ].join(':');
    if (surface === previousSurface) return;
    previousSurface = surface;
    syncMobileTabActionState();
  });
  const toggleBtn = document.getElementById('btn-mobile-actions-menu');
  const dropdown = document.getElementById('mobile-actions-dropdown');
  const actions = document.getElementById('topbar-actions');
  if (!toggleBtn || !dropdown || !actions) {
    return;
  }

  closeMobileActionsMenu();

  toggleBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    toggleMobileActionsMenu();
  });

  dropdown.addEventListener('click', (event) => {
    const target = event.target as HTMLElement | null;
    if (target?.closest('button')) {
      closeMobileActionsMenu();
    }
  });

  document.addEventListener('click', (event) => {
    const target = event.target as Node | null;
    if (target && !actions.contains(target)) {
      closeMobileActionsMenu();
    }
  });

  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') {
      closeMobileActionsMenu();
    }
  });

  window.addEventListener('orientationchange', closeMobileActionsMenu);
}

function syncMobileActionButton(
  elementId: string,
  options: {
    active: boolean;
    hidden?: boolean;
    label?: string;
  },
): void {
  const button = document.getElementById(elementId) as HTMLButtonElement | null;
  if (!button) {
    return;
  }

  button.classList.toggle('active', options.active);
  if (typeof options.hidden === 'boolean') {
    button.toggleAttribute('hidden', options.hidden);
  }

  if (typeof options.label !== 'string') {
    return;
  }

  button.title = options.label;
  button.setAttribute('aria-label', options.label);
  const labelNode = button.querySelector<HTMLElement>('.mobile-actions-label, span');
  if (labelNode) {
    labelNode.textContent = options.label;
  }
}

function toggleMobileActionsMenu(): void {
  const toggleBtn = document.getElementById('btn-mobile-actions-menu');
  const dropdown = document.getElementById('mobile-actions-dropdown');
  if (!toggleBtn || !dropdown) {
    return;
  }

  if (!dropdown.hasAttribute('hidden')) {
    closeMobileActionsMenu();
    return;
  }

  syncMobileTabActionState();
  dropdown.removeAttribute('hidden');
  toggleBtn.setAttribute('aria-expanded', 'true');
}
