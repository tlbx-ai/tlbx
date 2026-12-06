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
  kind: 'local' | 'hub';
  machineId?: string;
}

export function getLauncherApiBasePath(target: LauncherTargetRef): string {
  return target.kind === 'local'
    ? '/api/files/picker'
    : `/api/hub/machines/${encodeURIComponent(target.machineId ?? '')}/files/picker`;
}

export async function fetchAgentControllerInstallations(): Promise<AgentControllerInstallation[]> {
  const response = await fetch('/api/agent-controller/installations', { cache: 'no-store' });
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
