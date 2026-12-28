export type DesktopUsernameProtocol = 'rdp' | 'vnc';

const STORAGE_KEY = 'tlbx:desktop-usernames:v1';
const MAX_PER_PEER = 10;
const MAX_PER_PROTOCOL = 12;

interface DesktopUsernameStore {
  byPeer: Record<string, string[]>;
  byProtocol: Record<string, string[]>;
}

function emptyStore(): DesktopUsernameStore {
  return { byPeer: {}, byProtocol: {} };
}

function readStore(): DesktopUsernameStore {
  try {
    if (typeof localStorage === 'undefined') return emptyStore();
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return emptyStore();
    const parsed = JSON.parse(raw) as Partial<DesktopUsernameStore> | null;
    if (!parsed || typeof parsed !== 'object') return emptyStore();
    return {
      byPeer: sanitizeMap(parsed.byPeer, MAX_PER_PEER),
      byProtocol: sanitizeMap(parsed.byProtocol, MAX_PER_PROTOCOL),
    };
  } catch {
    return emptyStore();
  }
}

function writeStore(store: DesktopUsernameStore): void {
  try {
    if (typeof localStorage !== 'undefined') {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(store));
    }
  } catch {
    // Ignore quota or storage unavailability errors.
  }
}

function sanitizeMap(value: unknown, limit: number): Record<string, string[]> {
  if (!value || typeof value !== 'object') return {};
  const result: Record<string, string[]> = {};
  for (const [key, list] of Object.entries(value as Record<string, unknown>)) {
    if (!Array.isArray(list)) continue;
    const clean: string[] = [];
    const seen = new Set<string>();
    for (const item of list) {
      if (typeof item !== 'string') continue;
      const trimmed = item.trim();
      if (!trimmed || trimmed.length > 256) continue;
      const folded = trimmed.toLowerCase();
      if (seen.has(folded)) continue;
      seen.add(folded);
      clean.push(trimmed);
      if (clean.length >= limit) break;
    }
    if (clean.length > 0) result[key] = clean;
  }
  return result;
}

function peerKey(protocol: DesktopUsernameProtocol, nodeId: string): string {
  return `${protocol}:${nodeId || 'local'}`;
}

function prependUnique(list: string[] | undefined, value: string, limit: number): string[] {
  const folded = value.toLowerCase();
  const next = [value];
  for (const item of list ?? []) {
    if (item.toLowerCase() === folded) continue;
    next.push(item);
    if (next.length >= limit) break;
  }
  return next;
}

export function rememberDesktopUsername(
  protocol: DesktopUsernameProtocol,
  nodeId: string,
  username: string,
): void {
  const trimmed = username.trim();
  if (!trimmed || trimmed.length > 256) return;
  const store = readStore();
  const key = peerKey(protocol, nodeId);
  store.byPeer[key] = prependUnique(store.byPeer[key], trimmed, MAX_PER_PEER);
  store.byProtocol[protocol] = prependUnique(store.byProtocol[protocol], trimmed, MAX_PER_PROTOCOL);
  writeStore(store);
}

export function getRememberedDesktopUsernames(
  protocol: DesktopUsernameProtocol,
  nodeId: string,
): string[] {
  const store = readStore();
  const key = peerKey(protocol, nodeId);
  const merged: string[] = [];
  const seen = new Set<string>();
  for (const list of [store.byPeer[key], store.byProtocol[protocol]]) {
    for (const item of list ?? []) {
      const folded = item.toLowerCase();
      if (seen.has(folded)) continue;
      seen.add(folded);
      merged.push(item);
    }
  }
  return merged;
}

export function getPreferredDesktopUsername(
  protocol: DesktopUsernameProtocol,
  nodeId: string,
): string {
  return getRememberedDesktopUsernames(protocol, nodeId)[0] ?? '';
}

export function removeRememberedDesktopUsername(
  protocol: DesktopUsernameProtocol,
  nodeId: string,
  username: string,
): void {
  const folded = username.trim().toLowerCase();
  if (!folded) return;
  const store = readStore();
  const key = peerKey(protocol, nodeId);
  if (store.byPeer[key]) {
    store.byPeer[key] = store.byPeer[key].filter((u) => u.toLowerCase() !== folded);
    if (store.byPeer[key].length === 0) Reflect.deleteProperty(store.byPeer, key);
  }
  if (store.byProtocol[protocol]) {
    store.byProtocol[protocol] = store.byProtocol[protocol].filter(
      (u) => u.toLowerCase() !== folded,
    );
    if (store.byProtocol[protocol].length === 0) Reflect.deleteProperty(store.byProtocol, protocol);
  }
  writeStore(store);
}
