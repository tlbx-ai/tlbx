import type { AgentControllerInstallation } from '../../api/types';
import { getGlobalConversations } from '../../api/client';
import { fetchHistory } from '../history/historyApi';
import type { LaunchEntry } from '../history/historyDropdown';
import { t } from '../i18n';

export interface LauncherDirectoryEntry {
  name: string;
  fullPath: string;
  isRoot: boolean;
}

export interface LauncherDirectoryListResponse {
  path: string;
  parentPath: string | null;
  entries: LauncherDirectoryEntry[];
}

export interface LauncherPathResponse {
  path: string;
  homePath: string;
  startPath: string;
}

export interface LauncherDirectoryAccessResponse {
  path: string;
  canWrite: boolean;
}

export interface LauncherDirectoryMutationResponse {
  path: string;
}

export interface LauncherTargetRef {
  id: string;
  kind: 'local' | 'hub' | 'cloud';
  machineId?: string;
}

export interface ScopeBoxPeerInfo {
  nodeId: string;
  name: string;
  os: string | null;
  version: string | null;
  online: boolean;
  sessionCount: number;
  needsAttention: boolean;
  requiresLogin?: boolean | null;
  connected: boolean;
  linkUrl: string;
}

interface ScopeBoxPeersResponse {
  enrolled: boolean;
  scopeName: string | null;
  serverUrl: string | null;
  peers: ScopeBoxPeerInfo[];
}

export async function fetchScopeBoxPeers(): Promise<ScopeBoxPeerInfo[]> {
  try {
    const response = await fetch('/api/connect/v3/peers', { cache: 'no-store' });
    if (!response.ok) return [];
    const data = (await response.json()) as ScopeBoxPeersResponse;
    if (!data.enrolled || !Array.isArray(data.peers)) return [];
    return data.peers.filter((peer) => peer.online && !peer.requiresLogin);
  } catch {
    return [];
  }
}

export function getLauncherApiBasePath(target: LauncherTargetRef): string {
  return target.kind === 'hub'
    ? `/api/connect/v3/peer-proxy/${encodeURIComponent(target.machineId ?? '')}/api/files/picker`
    : '/api/files/picker';
}

export async function fetchAgentControllerInstallations(
  target?: LauncherTargetRef,
): Promise<AgentControllerInstallation[]> {
  if (target?.kind === 'cloud') {
    return [];
  }
  const url =
    !target || target.kind === 'local'
      ? '/api/agent-controller/installations'
      : `/api/connect/v3/peer-proxy/${encodeURIComponent(target.machineId ?? '')}/api/agent-controller/installations`;
  const response = await fetch(url, { cache: 'no-store' });
  if (!response.ok) {
    throw new Error(`Agent Controller installation discovery failed (${response.status})`);
  }
  return (await response.json()) as AgentControllerInstallation[];
}

export async function fetchHomePath(target: LauncherTargetRef): Promise<LauncherPathResponse> {
  const response = await fetch(`${getLauncherApiBasePath(target)}/home`);
  if (!response.ok) {
    throw new Error(t('sessionLauncher.loadFailed'));
  }
  return (await response.json()) as LauncherPathResponse;
}

export async function fetchDirectories(
  target: LauncherTargetRef,
  path: string,
): Promise<LauncherDirectoryListResponse> {
  const response = await fetch(
    `${getLauncherApiBasePath(target)}/directories?path=${encodeURIComponent(path)}`,
  );
  if (!response.ok) {
    throw new Error(await response.text());
  }
  return (await response.json()) as LauncherDirectoryListResponse;
}

export async function fetchTargetRoots(
  target: LauncherTargetRef,
  signal?: AbortSignal,
): Promise<LauncherDirectoryEntry[]> {
  const response = await fetch(
    `${getLauncherApiBasePath(target)}/roots`,
    signal ? { signal } : undefined,
  );
  if (!response.ok) {
    return [];
  }
  const roots = (await response.json()) as LauncherDirectoryListResponse;
  return roots.entries;
}

export async function fetchWritableDirectory(
  target: LauncherTargetRef,
  path: string,
): Promise<LauncherDirectoryAccessResponse> {
  const response = await fetch(
    `${getLauncherApiBasePath(target)}/writable?path=${encodeURIComponent(path)}`,
  );
  if (!response.ok) {
    throw new Error(await response.text());
  }
  return (await response.json()) as LauncherDirectoryAccessResponse;
}

export async function createLauncherFolder(
  target: LauncherTargetRef,
  parentPath: string,
  name: string,
): Promise<LauncherDirectoryMutationResponse> {
  const response = await fetch(`${getLauncherApiBasePath(target)}/folders`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ parentPath, name }),
  });
  if (!response.ok) {
    throw new Error(await response.text());
  }
  return (await response.json()) as LauncherDirectoryMutationResponse;
}

export async function cloneLauncherRepository(
  target: LauncherTargetRef,
  parentPath: string,
  repositoryUrl: string,
): Promise<LauncherDirectoryMutationResponse> {
  const response = await fetch(`${getLauncherApiBasePath(target)}/clone`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ parentPath, repositoryUrl }),
  });
  if (!response.ok) {
    throw new Error(await response.text());
  }
  return (await response.json()) as LauncherDirectoryMutationResponse;
}

export async function fetchLauncherHistoryEntries(): Promise<LaunchEntry[]> {
  try {
    return await fetchHistory();
  } catch {
    return [];
  }
}

export async function fetchPeerHistoryEntries(peerNodeId: string): Promise<LaunchEntry[]> {
  try {
    const response = await fetch(
      `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/history`,
      { cache: 'no-store' },
    );
    if (!response.ok) return [];
    const data = (await response.json()) as { entries?: LaunchEntry[] } | LaunchEntry[];
    if (Array.isArray(data)) return data;
    return Array.isArray(data.entries) ? data.entries : [];
  } catch {
    return [];
  }
}

export async function deletePeerHistoryEntry(peerNodeId: string, entryId: string): Promise<void> {
  const response = await fetch(
    `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/history/${encodeURIComponent(entryId)}`,
    { method: 'DELETE' },
  );
  if (!response.ok) {
    throw new Error(`Failed to delete remote bookmark (${response.status})`);
  }
}

export async function reorderPeerHistoryEntries(
  peerNodeId: string,
  orderedIds: string[],
): Promise<boolean> {
  try {
    const response = await fetch(
      `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/history/reorder`,
      {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ orderedIds }),
      },
    );
    return response.ok;
  } catch {
    return false;
  }
}

export async function fetchLauncherConversationDirs(): Promise<
  Array<{ path: string; providerHint?: string | null }>
> {
  try {
    const response = await getGlobalConversations({ limit: 24, includeExternal: true });
    return response.entries
      .filter((item) => Boolean(item.workingDirectory.trim()))
      .map((item) => ({
        path: item.workingDirectory,
        providerHint: item.resumeProvider || null,
      }));
  } catch {
    return [];
  }
}
