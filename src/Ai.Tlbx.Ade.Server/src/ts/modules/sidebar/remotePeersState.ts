export interface SidebarRemotePeer {
  nodeId: string;
  name: string;
  os: string | null;
  version: string | null;
  online: boolean;
  sessionCount: number;
  needsAttention: boolean;
  requiresLogin?: boolean | null;
}

interface ScopePeersApiResponse {
  enrolled: boolean;
  localName?: string | null;
  localOs?: string | null;
  peers: SidebarRemotePeer[];
}

const EXPANDED_STORAGE_KEY = 'tlbx.sidebar.expandedPeers';
const POLL_MS = 15_000;

let localServer = { name: '', os: '' };
let cachedPeers: SidebarRemotePeer[] = [];
const expandedPeers = new Set<string>(loadExpandedPeers());
const loadingPeers = new Set<string>();
let pollTimer: number | null = null;
let initialized = false;
let onChangeCallback: (() => void) | null = null;

function loadExpandedPeers(): string[] {
  try {
    const raw = localStorage.getItem(EXPANDED_STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw) as unknown;
    return Array.isArray(parsed)
      ? parsed.filter((id): id is string => typeof id === 'string' && id.length > 0)
      : [];
  } catch {
    return [];
  }
}

function saveExpandedPeers(): void {
  try {
    localStorage.setItem(EXPANDED_STORAGE_KEY, JSON.stringify([...expandedPeers]));
  } catch {
    // Ignore storage errors.
  }
}

async function notifyServerFederation(nodeId: string, enabled: boolean): Promise<void> {
  try {
    await fetch(
      `/api/connect/v3/peers/${encodeURIComponent(nodeId)}/federate?enabled=${enabled ? 'true' : 'false'}`,
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: '{}',
      },
    );
  } catch {
    // Best-effort toggle.
  }
}

export async function updateRemotePeerLogin(
  nodeId: string,
  password: string | null,
): Promise<boolean> {
  const action = password === null ? 'logout' : 'login';
  const response = await fetch(
    '/api/connect/v3/peer-proxy/' + encodeURIComponent(nodeId) + '/api/auth/' + action,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: password === null ? null : JSON.stringify({ password }),
      cache: 'no-store',
      redirect: 'error',
    },
  );
  if (!response.ok && !(password === null && response.status === 401)) return false;
  if (password === null) await notifyServerFederation(nodeId, false);
  await refreshScopePeers();
  return true;
}

async function refreshScopePeers(): Promise<void> {
  try {
    const response = await fetch('/api/connect/v3/peers', { cache: 'no-store' });
    if (!response.ok) return;
    const data = (await response.json()) as ScopePeersApiResponse;
    const nextPeers = data.enrolled && Array.isArray(data.peers) ? data.peers : [];
    localServer = { name: data.localName ?? '', os: data.localOs ?? '' };
    cachedPeers = nextPeers;

    for (const peer of nextPeers) {
      if (peer.online && !peer.requiresLogin && expandedPeers.has(peer.nodeId)) {
        void notifyServerFederation(peer.nodeId, true);
      }
    }
    onChangeCallback?.();
  } catch {
    // Ignore transient network errors.
  }
}

export function initSidebarRemotePeers(onChange: () => void): void {
  onChangeCallback = onChange;
  if (initialized) return;
  initialized = true;
  void refreshScopePeers();
  if (pollTimer === null) {
    pollTimer = window.setInterval(() => {
      if (document.visibilityState === 'visible') {
        void refreshScopePeers();
      }
    }, POLL_MS);
  }
}

export function getSidebarLocalServer(): Readonly<typeof localServer> {
  return localServer;
}

export function getSidebarRemotePeers(): ReadonlyArray<SidebarRemotePeer> {
  return cachedPeers;
}

export function isSidebarRemotePeerExpanded(nodeId: string): boolean {
  return expandedPeers.has(nodeId);
}

export function isSidebarRemotePeerLoading(nodeId: string): boolean {
  return loadingPeers.has(nodeId);
}

export function clearSidebarRemotePeerLoading(nodeId: string): void {
  loadingPeers.delete(nodeId);
}

export function expandSidebarRemotePeer(nodeId: string): void {
  if (expandedPeers.has(nodeId)) return;
  expandedPeers.add(nodeId);
  saveExpandedPeers();
  void notifyServerFederation(nodeId, true);
  onChangeCallback?.();
}

export function toggleSidebarRemotePeer(nodeId: string): void {
  const nextExpanded = !expandedPeers.has(nodeId);
  if (nextExpanded) {
    expandedPeers.add(nodeId);
    loadingPeers.add(nodeId);
  } else {
    expandedPeers.delete(nodeId);
    loadingPeers.delete(nodeId);
  }
  saveExpandedPeers();
  void notifyServerFederation(nodeId, nextExpanded).finally(() => {
    window.setTimeout(() => {
      if (loadingPeers.delete(nodeId)) {
        onChangeCallback?.();
        if (nextExpanded && expandedPeers.has(nodeId)) void refreshScopePeers();
      }
    }, 3000);
  });
  onChangeCallback?.();
}
