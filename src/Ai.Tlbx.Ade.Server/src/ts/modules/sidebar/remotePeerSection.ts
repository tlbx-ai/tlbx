import { createServerHeader, type SidebarSessionRef } from './automationSection';
import {
  getActiveDesktopForPeer,
  patchPeerHeaderDesktopBadge,
  tryActivatePeerDesktop,
} from './desktop';
import { bindPeerMenu, createPeerLogin, patchPeerMenu } from './remotePeerLogin';
import {
  isSidebarRemotePeerExpanded,
  isSidebarRemotePeerLoading,
  toggleSidebarRemotePeer,
  type SidebarRemotePeer,
} from './remotePeersState';

export interface RemotePeerSectionDeps {
  onCloseSidebar: () => void;
  patchAutomations: (
    section: HTMLElement,
    peerId: string,
    sessions: SidebarSessionRef[],
    peerExpanded: boolean,
  ) => SidebarSessionRef[];
  reconcileSessions: (list: HTMLElement, sessions: SidebarSessionRef[]) => void;
}

function setElementTextIfChanged(el: HTMLElement | null, text: string): void {
  if (el && el.textContent !== text) el.textContent = text;
}

export function createRemotePeerCategorySection(
  nodeId: string,
  onCloseSidebar: () => void,
): HTMLElement {
  const wrapper = document.createElement('section');
  wrapper.className = 'sidebar-peer-category session-group session-group-flat';
  wrapper.dataset.peerNodeId = nodeId;

  const header = createServerHeader(wrapper);
  bindPeerMenu(header, nodeId);
  header.addEventListener('click', () => {
    const id = wrapper.dataset.peerNodeId ?? '';
    if (tryActivatePeerDesktop(id)) {
      onCloseSidebar();
      return;
    }
    if (id) toggleSidebarRemotePeer(id);
  });

  const list = document.createElement('div');
  list.className = 'sidebar-peer-sessions session-group-items';
  wrapper.appendChild(list);

  const status = document.createElement('div');
  status.className = 'sidebar-peer-status';
  status.hidden = true;
  wrapper.appendChild(status);

  return wrapper;
}

export function patchRemotePeerCategorySection(
  wrapper: HTMLElement,
  peer: SidebarRemotePeer,
  sessions: SidebarSessionRef[],
  deps: RemotePeerSectionDeps,
): void {
  wrapper.dataset.peerNodeId = peer.nodeId;
  const expanded = isSidebarRemotePeerExpanded(peer.nodeId);
  const regular = deps.patchAutomations(
    wrapper,
    peer.nodeId,
    sessions,
    expanded && !peer.requiresLogin,
  );
  const hasVisibleSessions = expanded && !peer.requiresLogin && regular.length > 0;
  wrapper.classList.toggle('expanded', expanded);
  wrapper.classList.toggle('offline', !peer.online);
  wrapper.classList.toggle('is-empty', !hasVisibleSessions);

  patchRemotePeerHeader(wrapper, peer, expanded);

  const list = wrapper.querySelector<HTMLElement>('.sidebar-peer-sessions');
  if (list) {
    list.hidden = !hasVisibleSessions;
    deps.reconcileSessions(list, hasVisibleSessions ? regular : []);
  }

  patchRemotePeerStatus(wrapper, peer, expanded, sessions.length);
}

function patchRemotePeerHeader(
  wrapper: HTMLElement,
  peer: SidebarRemotePeer,
  expanded: boolean,
): void {
  const header = wrapper.querySelector<HTMLButtonElement>('.sidebar-peer-header');
  if (header) {
    header.setAttribute('aria-expanded', expanded ? 'true' : 'false');
    patchPeerMenu(header, peer);
    patchPeerHeaderDesktopBadge(header, peer.nodeId);
    const activeDesktop = getActiveDesktopForPeer(peer.nodeId);
    const osSuffix = peer.os ? ` (${peer.os})` : '';
    const actionHint =
      activeDesktop && !activeDesktop.visible
        ? `Click to focus ${activeDesktop.protocol.toUpperCase()} session`
        : expanded
          ? 'Click to collapse'
          : 'Click to show remote sessions';
    header.title = peer.online
      ? `${peer.name}${osSuffix} · ${actionHint}`
      : `${peer.name} (offline)`;
  }

  wrapper.querySelector<HTMLElement>('.sidebar-peer-dot')?.classList.toggle('online', peer.online);
  setElementTextIfChanged(wrapper.querySelector<HTMLElement>('.sidebar-peer-name'), peer.name);

  setElementTextIfChanged(
    wrapper.querySelector<HTMLElement>('.sidebar-peer-meta'),
    [peer.os, peer.online ? '' : 'offline'].filter(Boolean).join(' · '),
  );
}

function patchRemotePeerStatus(
  wrapper: HTMLElement,
  peer: SidebarRemotePeer,
  expanded: boolean,
  sessionCount: number,
): void {
  const statusEl = wrapper.querySelector<HTMLElement>('.sidebar-peer-status');
  if (!statusEl) return;

  if (expanded && peer.online && peer.requiresLogin) {
    statusEl.hidden = false;
    // Keep an in-progress password across background sidebar refreshes.
    if (!statusEl.querySelector('form')) statusEl.replaceChildren(createPeerLogin(peer));
    return;
  }
  if (statusEl.querySelector('form')) statusEl.replaceChildren();

  if (!expanded || sessionCount > 0) {
    statusEl.hidden = true;
    return;
  }

  statusEl.hidden = false;
  if (!peer.online) {
    statusEl.textContent = 'Offline';
  } else if (isSidebarRemotePeerLoading(peer.nodeId) || peer.sessionCount > 0) {
    statusEl.textContent = 'Connecting…';
  } else {
    statusEl.textContent = 'No open sessions';
  }
}
