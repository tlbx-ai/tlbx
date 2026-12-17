/**
 * History API Module
 *
 * API client for backend-persisted launch history.
 */

import {
  getHistory,
  createHistoryEntry as apiCreateHistoryEntry,
  toggleHistoryStar,
  deleteHistoryEntry,
  patchHistoryEntry as apiPatchHistoryEntry,
  type LaunchEntry,
  type CreateHistoryRequest,
} from '../../api/client';

// Re-export types for consumers
export type { LaunchEntry, CreateHistoryRequest };

export async function fetchHistory(): Promise<LaunchEntry[]> {
  const { data, response } = await getHistory();
  if (!response.ok || !data) {
    throw new Error(`Failed to fetch history: ${response.status}`);
  }
  return data;
}

export async function fetchPeerHistory(peerNodeId: string): Promise<LaunchEntry[]> {
  const response = await fetch(
    `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/history`,
    { cache: 'no-store' },
  );
  if (!response.ok) {
    throw new Error(`Failed to fetch remote history: ${response.status}`);
  }
  const data = (await response.json()) as { entries?: LaunchEntry[] } | LaunchEntry[];
  if (Array.isArray(data)) return data;
  return Array.isArray(data.entries) ? data.entries : [];
}

export async function toggleStar(id: string): Promise<boolean> {
  const { response } = await toggleHistoryStar(id);
  return response.ok;
}

export async function removeHistoryEntry(id: string): Promise<boolean> {
  const { response } = await deleteHistoryEntry(id);
  return response.ok;
}

export async function createHistoryEntry(request: CreateHistoryRequest): Promise<string | null> {
  const { data, response } = await apiCreateHistoryEntry(request);
  if (!response.ok || !data) return null;
  return data.id;
}

export async function createPeerHistoryEntry(
  peerNodeId: string,
  request: CreateHistoryRequest,
): Promise<string | null> {
  const response = await fetch(
    `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/history`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    },
  );
  if (!response.ok) {
    throw new Error(`Failed to save remote bookmark: ${response.status}`);
  }
  const data = (await response.json()) as { id?: string } | null;
  return typeof data?.id === 'string' && data.id.length > 0 ? data.id : null;
}

export async function patchPeerHistoryEntry(
  peerNodeId: string,
  id: string,
  patch: { label?: string; notes?: string },
): Promise<boolean> {
  const response = await fetch(
    `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/history/${encodeURIComponent(id)}`,
    {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(patch),
    },
  );
  return response.ok;
}

export async function renameHistoryEntry(id: string, label: string): Promise<boolean> {
  const { response } = await apiPatchHistoryEntry(id, { label });
  return response.ok;
}

export async function reorderHistory(orderedIds: string[]): Promise<boolean> {
  const response = await fetch('/api/history/reorder', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ orderedIds }),
  });
  return response.ok;
}
