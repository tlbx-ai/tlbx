/**
 * Link v3 Scope Boxes Sidebar List & Embedded Remote Box Workspace
 *
 * Displays online boxes in the same Link v3 scope (e.g. jomacneo) in the sidebar
 * and lets the user embed a peer box's live tlbx UI right inside this tlbx window.
 */

interface ScopePeerInfo {
  nodeId: string;
  name: string;
  os?: string | null;
  version?: string | null;
  online: boolean;
  sessionCount: number;
  needsAttention: boolean;
  tunnelConnected: boolean;
  embedUrl: string;
}

interface ScopePeersResponse {
  enrolled: boolean;
  scopeName?: string | null;
  serverUrl?: string | null;
  peers: ScopePeerInfo[];
}

const POLL_INTERVAL_MS = 15_000;

let activePeerNodeId: string | null = null;
let overlayEl: HTMLElement | null = null;
let iframeEl: HTMLIFrameElement | null = null;
let titleEl: HTMLElement | null = null;
let openTabLink: HTMLAnchorElement | null = null;
let listEl: HTMLElement | null = null;
let sectionEl: HTMLElement | null = null;
let pollTimer: number | null = null;
let lastPeers: ScopePeerInfo[] = [];

function ensureOverlay(): HTMLElement | null {
  if (overlayEl) return overlayEl;
  const mainContent = document.querySelector<HTMLElement>('.main-content');
  if (!mainContent) return null;

  const overlay = document.createElement('div');
  overlay.className = 'remote-peer-embed-overlay';
  overlay.hidden = true;

  const header = document.createElement('div');
  header.className = 'remote-peer-embed-header';

  const dot = document.createElement('span');
  dot.className = 'remote-peer-embed-dot';

  const title = document.createElement('span');
  title.className = 'remote-peer-embed-title';

  const actions = document.createElement('div');
  actions.className = 'remote-peer-embed-actions';

  const reloadBtn = document.createElement('button');
  reloadBtn.type = 'button';
  reloadBtn.className = 'agent-view-btn';
  reloadBtn.textContent = 'Reload';
  reloadBtn.addEventListener('click', () => {
    if (iframeEl?.src) {
      const current = iframeEl.src;
      iframeEl.src = 'about:blank';
      window.setTimeout(() => {
        if (iframeEl) iframeEl.src = current;
      }, 40);
    }
  });

  const openLink = document.createElement('a');
  openLink.className = 'agent-view-btn';
  openLink.target = '_blank';
  openLink.rel = 'noopener noreferrer';
  openLink.textContent = 'Open tab';

  const closeBtn = document.createElement('button');
  closeBtn.type = 'button';
  closeBtn.className = 'agent-view-btn';
  closeBtn.textContent = 'Close';
  closeBtn.addEventListener('click', closeRemotePeerEmbed);

  actions.append(reloadBtn, openLink, closeBtn);
  header.append(dot, title, actions);

  const iframe = document.createElement('iframe');
  iframe.className = 'remote-peer-embed-frame';
  iframe.setAttribute('allow', 'clipboard-read; clipboard-write');
  iframe.setAttribute('referrerpolicy', 'no-referrer');

  overlay.append(header, iframe);
  mainContent.append(overlay);

  overlayEl = overlay;
  iframeEl = iframe;
  titleEl = title;
  openTabLink = openLink;
  return overlay;
}

export function closeRemotePeerEmbed(): void {
  activePeerNodeId = null;
  if (overlayEl) {
    overlayEl.hidden = true;
  }
  renderPeerList(lastPeers);
}

export function openRemotePeerEmbed(peer: ScopePeerInfo): void {
  const overlay = ensureOverlay();
  if (!overlay || !iframeEl || !titleEl || !openTabLink) return;

  activePeerNodeId = peer.nodeId;
  const metaParts = [peer.os, peer.version ? `v${peer.version}` : null].filter(Boolean);
  const meta = metaParts.length > 0 ? ` (${metaParts.join(' · ')})` : '';
  titleEl.textContent = `Remote Box: ${peer.name}${meta} · Link v3 E2EE`;
  openTabLink.href = peer.embedUrl;

  if (iframeEl.src !== peer.embedUrl) {
    iframeEl.src = peer.embedUrl;
  }
  overlay.hidden = false;
  renderPeerList(lastPeers);
}

function renderPeerList(peers: ScopePeerInfo[]): void {
  if (!sectionEl || !listEl) return;
  if (peers.length === 0) {
    sectionEl.hidden = true;
    return;
  }

  sectionEl.hidden = false;
  listEl.replaceChildren();
  for (const peer of peers) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'scope-peer-item';
    if (peer.nodeId === activePeerNodeId) {
      btn.classList.add('active');
    }
    if (!peer.online) {
      btn.classList.add('offline');
    }
    btn.title = `${peer.name} (${peer.os ?? 'Box'}) — click to embed in workspace`;

    const dot = document.createElement('span');
    dot.className = `scope-peer-dot ${peer.online ? 'online' : 'offline'}`;

    const name = document.createElement('span');
    name.className = 'scope-peer-name';
    name.textContent = peer.name;

    const badge = document.createElement('span');
    badge.className = 'scope-peer-meta';
    badge.textContent = peer.online
      ? peer.sessionCount > 0
        ? `${peer.os ?? ''} · ${peer.sessionCount}`.replace(/^ · /, '')
        : (peer.os ?? 'online')
      : 'offline';

    btn.append(dot, name, badge);
    btn.addEventListener('click', () => {
      if (activePeerNodeId === peer.nodeId) {
        closeRemotePeerEmbed();
      } else {
        openRemotePeerEmbed(peer);
      }
    });
    listEl.append(btn);
  }
}

async function pollScopePeers(): Promise<void> {
  try {
    const res = await fetch('/api/connect/v3/peers', { credentials: 'same-origin' });
    if (!res.ok) return;
    const data = (await res.json()) as ScopePeersResponse;
    if (!data.enrolled) {
      lastPeers = [];
      renderPeerList([]);
      return;
    }
    lastPeers = Array.isArray(data.peers) ? data.peers : [];
    renderPeerList(lastPeers);
  } catch {
    // Non-fatal background poll
  }
}

export function initRemotePeerEmbed(): void {
  if (sectionEl) return;
  const sessionList = document.getElementById('session-list');
  const footer = document.querySelector<HTMLElement>('.sidebar-footer');
  if (!sessionList || !footer || !footer.parentElement) return;

  const section = document.createElement('div');
  section.className = 'scope-peers-section';
  section.hidden = true;

  const title = document.createElement('div');
  title.className = 'scope-peers-title';
  title.textContent = 'SCOPE BOXES';

  const list = document.createElement('div');
  list.className = 'scope-peers-list';

  section.append(title, list);
  footer.parentElement.insertBefore(section, footer);

  sectionEl = section;
  listEl = list;

  // Clicking a local session automatically returns from the remote box embed
  sessionList.addEventListener('click', () => {
    if (activePeerNodeId) {
      closeRemotePeerEmbed();
    }
  });

  void pollScopePeers();
  pollTimer = window.setInterval(() => {
    if (document.visibilityState === 'visible') {
      void pollScopePeers();
    }
  }, POLL_INTERVAL_MS);
  window.addEventListener('beforeunload', () => {
    if (pollTimer !== null) {
      window.clearInterval(pollTimer);
    }
  });
}
