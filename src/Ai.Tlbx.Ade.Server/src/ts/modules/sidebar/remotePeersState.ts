import {
  isAgentSubscriptionRetrying,
  retryPendingAgentSubscription,
} from '../../api/appServerControlWebSocket';
import type { Session } from '../../types';
import { t } from '../i18n';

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
let lastPeersSignature = '';
const expandedPeers = new Set<string>(loadExpandedPeers());
const loadingPeers = new Set<string>();
const federatedPeers = new Set<string>();
const federationBackoffUntil = new Map<string, number>();
const FEDERATION_RETRY_BACKOFF_MS = 60_000;
const PEER_POLL_FAILURE_BACKOFF_MS = 30_000;
let peerPollBackoffUntil = 0;
let pollTimer: number | null = null;
let initialized = false;
let refreshRevision = 0;
let lastPeerRevision: number | null = null;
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
  if (enabled) {
    const backoffUntil = federationBackoffUntil.get(nodeId) ?? 0;
    if (Date.now() < backoffUntil) return;
  } else {
    federatedPeers.delete(nodeId);
    federationBackoffUntil.delete(nodeId);
  }
  try {
    const response = await fetch(
      `/api/connect/v3/peers/${encodeURIComponent(nodeId)}/federate?enabled=${enabled ? 'true' : 'false'}`,
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: '{}',
      },
    );
    if (enabled) {
      if (response.ok) {
        federatedPeers.add(nodeId);
        federationBackoffUntil.delete(nodeId);
      } else {
        federatedPeers.delete(nodeId);
        federationBackoffUntil.set(nodeId, Date.now() + FEDERATION_RETRY_BACKOFF_MS);
      }
    }
  } catch {
    if (enabled) {
      federatedPeers.delete(nodeId);
      federationBackoffUntil.set(nodeId, Date.now() + FEDERATION_RETRY_BACKOFF_MS);
    }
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

export function updateRemotePeerRevision(
  revision: number | null | undefined,
  sessions: readonly Session[],
): void {
  if (revision == null || revision === lastPeerRevision) return;
  const initial = lastPeerRevision === null;
  lastPeerRevision = revision;
  if (initial) return;
  void refreshScopePeers();
  for (const session of sessions) {
    if (session.originPeerNodeId && session.id) retryPendingAgentSubscription(session.id);
  }
}

function syncExpandedPeerFederations(peers: readonly SidebarRemotePeer[]): void {
  for (const peer of peers) {
    if (peer.online && !peer.requiresLogin && expandedPeers.has(peer.nodeId)) {
      if (!federatedPeers.has(peer.nodeId)) {
        void notifyServerFederation(peer.nodeId, true);
      }
    } else {
      federatedPeers.delete(peer.nodeId);
    }
  }
}

async function refreshScopePeers(force = false): Promise<void> {
  if (typeof navigator !== 'undefined' && !navigator.onLine) return;
  if (!force && Date.now() < peerPollBackoffUntil) return;
  const revision = ++refreshRevision;
  try {
    const response = await fetch('/api/connect/v3/peers', {
      cache: 'no-store',
      signal: AbortSignal.timeout(8000),
    });
    if (!response.ok) {
      peerPollBackoffUntil = Date.now() + PEER_POLL_FAILURE_BACKOFF_MS;
      return;
    }
    peerPollBackoffUntil = 0;
    const data = (await response.json()) as ScopePeersApiResponse;
    // A poll started before a login or logout can arrive after it.
    if (revision !== refreshRevision) return;
    const nextPeers = data.enrolled && Array.isArray(data.peers) ? data.peers : [];
    const nextLocal = { name: data.localName ?? '', os: data.localOs ?? '' };
    const nextSignature = JSON.stringify({ local: nextLocal, peers: nextPeers });
    localServer = nextLocal;
    cachedPeers = nextPeers;
    syncExpandedPeerFederations(nextPeers);
    if (nextSignature !== lastPeersSignature) {
      lastPeersSignature = nextSignature;
      onChangeCallback?.();
    }
  } catch {
    peerPollBackoffUntil = Date.now() + PEER_POLL_FAILURE_BACKOFF_MS;
  }
}

export function initSidebarRemotePeers(onChange: () => void): void {
  onChangeCallback = onChange;
  if (initialized) return;
  initialized = true;
  const syncPollTimer = (): void => {
    if (document.visibilityState === 'hidden') {
      if (pollTimer !== null) {
        window.clearInterval(pollTimer);
        pollTimer = null;
      }
      return;
    }
    if (pollTimer === null) {
      pollTimer = window.setInterval(() => {
        if (document.visibilityState === 'visible') {
          void refreshScopePeers();
        }
      }, POLL_MS);
    }
  };
  const refreshOnResume = (): void => {
    peerPollBackoffUntil = 0;
    syncPollTimer();
    if (document.visibilityState === 'visible') void refreshScopePeers(true);
  };
  window.addEventListener('online', refreshOnResume);
  window.addEventListener('tlbx-link-restored', refreshOnResume);
  window.addEventListener('pageshow', (event) => {
    if (event.persisted) refreshOnResume();
  });
  document.addEventListener('visibilitychange', refreshOnResume);
  void refreshScopePeers();
  syncPollTimer();
}

export function getSidebarLocalServer(): Readonly<typeof localServer> {
  return localServer;
}

export function getSidebarRemotePeers(): ReadonlyArray<SidebarRemotePeer> {
  return cachedPeers;
}

export function getSidebarServer(nodeId: string): SidebarRemotePeer | undefined {
  if (nodeId)
    return cachedPeers.find((p) => p.nodeId === nodeId && p.online && p.requiresLogin === false);
  return {
    ...localServer,
    nodeId,
    online: true,
    version: null,
    sessionCount: 0,
    needsAttention: false,
  };
}

export type DesktopProtocol = 'vnc' | 'rdp';

export function desktopTabTitle(peer: SidebarRemotePeer, protocol: DesktopProtocol): string {
  return [protocol.toUpperCase(), peer.name, t('desktop.tabMenu')].filter(Boolean).join(' · ');
}

export function desktopProtocol(peer: SidebarRemotePeer): DesktopProtocol | null {
  const os = peer.os ?? '';
  if (/^win(?:dows|\d|\s)/i.test(os)) return 'rdp';
  if (/^(?:linux|macOS)\b/i.test(os)) return 'vnc';
  return null;
}

export function getDesktopTarget(session: Session | null | undefined) {
  if (!session) return null;
  const peer = getSidebarServer(session.originPeerNodeId ?? '');
  const protocol = peer && desktopProtocol(peer);
  return peer && protocol ? { peer, protocol } : null;
}

export function isRemoteSessionUnavailable(session: Session | null | undefined): boolean {
  if (!session?.originPeerNodeId) return false;
  const peer = cachedPeers.find((p) => p.nodeId === session.originPeerNodeId);
  return (
    peer?.online === false ||
    peer?.requiresLogin === true ||
    (!!session.id && isAgentSubscriptionRetrying(session.id))
  );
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
  // Folding a group is local presentation. Disabling federation here also
  // removes the active session from every other browser on this host.
  if (expandedPeers.delete(nodeId)) {
    loadingPeers.delete(nodeId);
    saveExpandedPeers();
    onChangeCallback?.();
    return;
  }
  loadingPeers.add(nodeId);
  expandSidebarRemotePeer(nodeId);
  window.setTimeout(() => {
    if (loadingPeers.delete(nodeId)) {
      onChangeCallback?.();
      if (expandedPeers.has(nodeId)) void refreshScopePeers();
    }
  }, 3000);
}
