import type { Schemas } from '../../api/types';
import { t } from '../i18n';

export type FileNavigation = Schemas['FileNavigationResponse'];

export async function readFileNavigation(
  path: string,
  sessionId: string,
  signal: AbortSignal,
  includeDetectedRoots = true,
): Promise<FileNavigation> {
  const params = new URLSearchParams({
    path,
    sessionId,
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
