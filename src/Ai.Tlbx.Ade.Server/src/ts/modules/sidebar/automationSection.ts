import type { Session } from '../../api/types';
import { icon } from '../../constants';
import { openSessionAutomation, pauseSessionAutomation } from '../agentView/sessionAutomation';
import { t } from '../i18n';
import { expandSidebarRemotePeer } from './remotePeersState';

export interface SidebarSessionRef {
  id: string;
  machineId: string | null;
  session: Session;
}

export function createServerHeader(section: HTMLElement): HTMLButtonElement {
  const header = document.createElement('button');
  header.type = 'button';
  header.className = 'sidebar-peer-header';
  header.innerHTML =
    '<span class="sidebar-peer-dot" aria-hidden="true"></span>' +
    '<span class="sidebar-peer-name"></span>' +
    '<span class="sidebar-peer-desktop-badge" hidden></span>' +
    '<span class="sidebar-peer-meta"></span>';
  const heading = document.createElement('div');
  heading.className = 'sidebar-server-heading';
  heading.append(header);
  section.append(heading);
  return header;
}

export function automationSection(
  reconcileSidebarSessions: (node: HTMLElement, sessions: SidebarSessionRef[]) => void,
  renderSessionList: () => void,
  expandLocal: () => void,
  getSearchValue: () => string,
): (
  section: HTMLElement,
  peerId: string,
  sessions: SidebarSessionRef[],
  peerExpanded: boolean,
) => SidebarSessionRef[] {
  const expandedAutomationPeers = new Set<string>();
  return function patchAutomations(
    section: HTMLElement,
    peerId: string,
    sessions: SidebarSessionRef[],
    peerExpanded: boolean,
  ): SidebarSessionRef[] {
    const automated = sessions.filter((entry) => entry.session.automation);
    const heading = section.querySelector<HTMLElement>('.sidebar-server-heading');
    if (!heading) return sessions;
    let toggle = heading.querySelector<HTMLButtonElement>('.sidebar-automation-toggle');
    let list = section.querySelector<HTMLElement>('.sidebar-automation-list');
    if (!automated.length) {
      toggle?.remove();
      if (list) {
        reconcileSidebarSessions(list, []);
        list.remove();
      }
      if (!getSearchValue()) expandedAutomationPeers.delete(peerId);
      return sessions;
    }
    if (!toggle) {
      toggle = document.createElement('button');
      toggle.type = 'button';
      toggle.className = 'sidebar-automation-toggle';
      toggle.textContent = 'A';
      toggle.addEventListener('click', () => {
        const open = toggle?.getAttribute('aria-expanded') === 'true';
        if (open) expandedAutomationPeers.delete(peerId);
        else {
          expandedAutomationPeers.add(peerId);
          if (peerId) expandSidebarRemotePeer(peerId);
          else expandLocal();
        }
        renderSessionList();
      });
      heading.append(toggle);
    }
    if (!list) {
      list = document.createElement('div');
      list.className = 'sidebar-automation-list session-group-items';
      list.id = `sidebar-automations-${peerId || 'local'}`;
      heading.after(list);
    }
    const visible = peerExpanded && expandedAutomationPeers.has(peerId);
    toggle.title = `${t('automation.group')} (${String(automated.length)})`;
    toggle.ariaLabel = toggle.title;
    toggle.setAttribute('aria-controls', list.id);
    toggle.setAttribute('aria-expanded', String(visible));
    list.hidden = !visible;
    reconcileSidebarSessions(list, visible ? automated : []);
    return sessions.filter((entry) => !entry.session.automation);
  };
}

export function syncAutomationButtons(item: HTMLElement, entry: SidebarSessionRef): void {
  const status = entry.session.automation;
  let controls = item.querySelector<HTMLElement>('.automation-buttons');
  if (!status) {
    controls?.remove();
    return;
  }
  if (!controls) {
    controls = document.createElement('span');
    controls.className = 'automation-buttons';
    controls.addEventListener('click', (event) => {
      event.stopPropagation();
    });
    controls.addEventListener('pointerdown', (event) => {
      event.stopPropagation();
    });
    const pause = document.createElement('button');
    pause.type = 'button';
    pause.addEventListener('click', () => {
      pause.disabled = true;
      void pauseSessionAutomation(entry.id, pause.dataset.paused !== 'true').finally(() => {
        pause.disabled = false;
      });
    });
    const edit = document.createElement('button');
    edit.type = 'button';
    edit.innerHTML = icon('rename');
    edit.title = t('automation.edit');
    edit.ariaLabel = edit.title;
    edit.addEventListener('click', () => {
      void openSessionAutomation(entry.id);
    });
    controls.append(pause, edit);
    item.querySelector('.session-menu-btn')?.before(controls);
  }
  const pause = controls.querySelector('button');
  if (pause && pause.dataset.paused !== String(status.paused)) {
    pause.dataset.paused = String(status.paused);
    pause.title = t(status.paused ? 'automation.resume' : 'automation.pause');
    pause.ariaLabel = pause.title;
    pause.innerHTML = status.paused
      ? '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M4 2l10 6-10 6z"/></svg>'
      : '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M3 2h3v12H3zm7 0h3v12h-3z"/></svg>';
  }
}
