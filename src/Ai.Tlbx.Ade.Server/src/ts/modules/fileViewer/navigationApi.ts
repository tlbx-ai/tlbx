import { getListingView, sortListing, type ListingEntry } from './listingView';
import { parsePathBreadcrumbs } from '../filePaths';
import { getFileVisibility } from './visibility';
import { joinPath } from './rendering';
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

export function listDirectory(path: string, load: FileViewLoad): Promise<Response> {
  const preferences = getFileVisibility();
  const sessionId = load.sessionId;
  let url = `/api/files/list?path=${encodeURIComponent(path)}`;
  if (sessionId) {
    url += `&sessionId=${encodeURIComponent(sessionId)}`;
  }
  url += `&showHidden=${String(preferences.showHidden)}&showIgnored=${String(preferences.showIgnored)}`;
  return fetch(url, { signal: load.signal });
}

type ImageMetadata = [name: string, modified: number, size?: number];
type ScanStatus = { skipped: number; complete: boolean };

export async function scanImages(
  load: FileViewLoad,
  path: string,
  recursive: boolean,
  receive: (items: ImageMetadata[], status: ScanStatus) => void,
): Promise<void> {
  const { showHidden, showIgnored } = getFileVisibility();
  const params = new URLSearchParams({
    path,
    recursive: String(recursive),
    showHidden: String(showHidden),
    showIgnored: String(showIgnored),
    ...(load.sessionId ? { sessionId: load.sessionId } : {}),
  });
  const response = await fetch(`/api/files/gallery?${params}`, { signal: load.signal });
  if (!response.ok || !response.body) throw new Error(t('fileViewer.failedToList'));
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  let remainder = '';
  for (;;) {
    const { done, value } = await reader.read();
    if (done) throw new Error(t('fileViewer.failedToList'));
    const lines = (remainder + value).split('\n');
    remainder = lines.pop() ?? '';
    for (const line of lines) {
      if (!line) continue;
      const batch = JSON.parse(line) as [...ImageMetadata[], ScanStatus];
      const status = batch.pop() as ScanStatus;
      receive(batch as ImageMetadata[], status);
      if (status.complete) return;
    }
  }
}

export async function siblingImages(
  load: FileViewLoad,
  parentPath: string | null,
): Promise<string[]> {
  const parts = parsePathBreadcrumbs(load.path);
  const parent = parentPath ?? parts[parts.length - 2]?.fullPath;
  if (!parent) return [];
  try {
    const view = getListingView(`directory:${load.sessionId ?? 'shared'}`, false);
    const entries: ListingEntry[] = [];
    await scanImages(load, parent, false, (items) => {
      for (const [name, time, size] of items) {
        entries.push({
          name,
          isDirectory: false,
          size: size ?? null,
          modified: view.sort === 'modified' ? new Date(time).toISOString() : null,
        });
      }
    });
    return sortListing(entries, view).map((entry) => joinPath(parent, entry.name));
  } catch {
    // Direct file access may be granted even when listing its parent is unavailable.
    return [];
  }
}
