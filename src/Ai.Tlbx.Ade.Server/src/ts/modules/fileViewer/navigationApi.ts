import type { FilePathInfo } from '../../types';
import type { FileViewLoad } from './loadState';
import type { Schemas } from '../../api/types';
import { t } from '../i18n';

export type FileNavigation = Schemas['FileNavigationResponse'];

export async function readFileNavigation(
  path: string,
  sessionId: string | null,
  signal: AbortSignal,
  includeDetectedRoots = true,
): Promise<FileNavigation> {
  const params = new URLSearchParams({
    path,
    ...(sessionId ? { sessionId } : {}),
    includeDetectedRoots: String(includeDetectedRoots),
  });
  const response = await fetch(`/api/files/navigation?${params}`, { signal });
  if (!response.ok) {
    let serverMessage: string | null = null;
    try {
      const payload = (await response.json()) as { message?: unknown };
      if (typeof payload.message === 'string' && payload.message.trim()) {
        serverMessage = payload.message.trim();
      }
    } catch {
      /* Fall back to localized status error. */
    }
    if (serverMessage) throw new Error(serverMessage);
    const key =
      response.status === 403
        ? 'fileBrowser.accessDenied'
        : response.status === 404
          ? 'fileViewer.fileNotFound'
          : 'fileBrowser.unableToLoad';
    throw new Error(t(key));
  }
  return (await response.json()) as FileNavigation;
}

export async function checkFilePath(load: FileViewLoad): Promise<FilePathInfo | null> {
  try {
    const sessionId = load.sessionId;
    const url = sessionId
      ? `/api/files/check?sessionId=${encodeURIComponent(sessionId)}`
      : '/api/files/check';
    const resp = await fetch(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ paths: [load.path] }),
      signal: load.signal,
    });
    if (!resp.ok) return null;
    const data = (await resp.json()) as { results: Record<string, FilePathInfo> };
    return load.isActive() ? data.results[load.path] || null : null;
  } catch {
    return null;
  }
}

export function navigationInfo(result: FileNavigation): FilePathInfo {
  return {
    exists: result.exists,
    isDirectory: result.isDirectory,
    size: result.file?.size ?? null,
    isText: result.file?.isText ?? null,
    mimeType: result.file?.mimeType ?? null,
    modified: result.file?.modified ?? null,
  };
}
