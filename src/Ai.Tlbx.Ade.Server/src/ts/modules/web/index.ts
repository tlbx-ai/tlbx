/**
 * Web Preview Module
 *
 * In-app website preview with session-scoped, named browser contexts.
 */

import { setWebClickHandler } from '../sessionTabs';
import { forgetPreview, restoreSessionPreviews } from './webPreviewRecovery';
import { createLogger } from '../logging';
import {
  $activeSessionId,
  $webPreviewDetached,
  $webPreviewUrl,
  $sessionList,
  $stateWsConnected,
} from '../../stores';
import {
  toggleWebPreviewDock,
  closeWebPreviewDock,
  setupWebPreviewDockResize,
  openWebPreviewDock,
  applyWebPreviewHiddenState,
  hideWebPreviewDockForDetach,
  initViewportReset,
} from './webDock';
import {
  destroyPreviewFrame,
  initWebPanel,
  loadBackgroundPreview,
  loadPreview,
  renderPreviewTabs,
  restoreLastUrl,
  setPreviewTabCloseHandler,
  setPreviewTabSelectHandler,
} from './webPanel';
import {
  closeDetachedPreview,
  closeDetachedIfOwnedBy,
  dockBack,
  initDetach,
  isDetachedOpenForSession,
} from './webDetach';
import { clearWebPreviewTarget, deleteWebPreviewSession, listWebPreviewSessions } from './webApi';
import {
  DEFAULT_PREVIEW_NAME,
  getSessionPreview,
  getSessionSelectedPreviewName,
  listSessionPreviews,
  removeSessionPreview,
  removeSessionState,
  setSessionMode,
  setSessionNavigationUrl,
  setSessionSelectedPreviewName,
  syncSessionPreviews,
} from './webSessionState';

let syncToken = 0;

export function initWebPreview(): void {
  setWebClickHandler(() => {
    toggleWebPreviewDock();
  });

  initWebPanel();
  initDetach();
  initViewportReset();
  setPreviewTabSelectHandler((previewName) => {
    void selectActivePreview(previewName);
  });
  setPreviewTabCloseHandler((previewName) => {
    void closeActivePreview(previewName);
  });

  document.getElementById('web-preview-close')?.addEventListener('click', closeWebPreviewDock);
  setupWebPreviewDockResize();

  let knownSessionIds = new Set<string>();
  const recoverPreviews = (id: string): void => {
    void restoreSessionPreviews(id, async (saved) => {
      const previews = await listWebPreviewSessions(id);
      if (!previews || !$sessionList.get().some((s) => s.id === id)) return;
      syncSessionPreviews(id, previews);
      const preview = getSessionPreview(id, saved.previewName);
      if (!preview?.active || preview.targetRevision !== saved.targetRevision) return;
      setSessionNavigationUrl(id, saved.previewName, saved.url);
      await syncBackgroundWebPreview(id, saved.previewName);
    }).catch((error: unknown) => {
      createLogger('web').warn(() => `Preview recovery failed: ${String(error)}`);
    });
  };
  let hasConnected = false;
  $stateWsConnected.subscribe((connected) => {
    if (!connected) return;
    // A compatible web restart can retain this shell and all session IDs.
    // Refresh route keys and capabilities without waiting for a page reload.
    if (hasConnected) {
      for (const id of knownSessionIds) recoverPreviews(id);
    }
    hasConnected = true;
  });
  $activeSessionId.subscribe(() => {
    void syncActiveWebPreview();
  });

  $sessionList.subscribe((sessions) => {
    const ids = new Set(sessions.map((s) => s.id).filter(Boolean));
    for (const oldId of knownSessionIds) {
      if (!ids.has(oldId)) {
        forgetPreview(oldId);
        closeDetachedIfOwnedBy(oldId);
        destroyMissingPreviewFrames(oldId, []);
        removeSessionState(oldId);
      }
    }
    const activeId = $activeSessionId.get();
    for (const id of ids) {
      if (!knownSessionIds.has(id) && (!activeId || id === activeId)) {
        recoverPreviews(id);
      }
    }
    knownSessionIds = ids;
  });
}

/** Re-sync the active session's selected web preview with server-side preview state. */
export async function syncActiveWebPreview(): Promise<void> {
  const token = ++syncToken;
  const sessionId = $activeSessionId.get();
  renderPreviewTabs();

  if (!sessionId) {
    $webPreviewDetached.set(false);
    $webPreviewUrl.set(null);
    applyWebPreviewHiddenState();
    renderPreviewTabs();
    return;
  }

  const previews = await listWebPreviewSessions(sessionId);
  if (token !== syncToken) {
    return;
  }
  if (previews === null) {
    return;
  }

  destroyMissingPreviewFrames(
    sessionId,
    previews.map((preview) => preview.previewName),
  );
  syncSessionPreviews(sessionId, previews);
  renderPreviewTabs();

  const previewName = getSessionSelectedPreviewName(sessionId);
  const preview = getSessionPreview(sessionId, previewName);
  const detached = isDetachedOpenForSession(sessionId, previewName);

  $webPreviewUrl.set(preview?.navigationUrl ?? preview?.url ?? null);

  if (!preview || preview.mode === 'hidden') {
    $webPreviewDetached.set(false);
    applyWebPreviewHiddenState();
    renderPreviewTabs();
    return;
  }

  if (preview.mode === 'detached' && detached) {
    $webPreviewDetached.set(true);
    hideWebPreviewDockForDetach();
    renderPreviewTabs();
    return;
  }

  if (preview.mode === 'detached' && !detached) {
    setSessionMode(sessionId, previewName, 'docked');
  }

  $webPreviewDetached.set(false);
  openWebPreviewDock();
  restoreLastUrl();
  renderPreviewTabs();
  await loadPreview();
}

/** Attach a background session preview without changing the active session or visible dock. */
export async function syncBackgroundWebPreview(
  sessionId: string,
  previewName: string,
): Promise<void> {
  const preview = getSessionPreview(sessionId, previewName);
  if (!preview?.url) {
    return;
  }

  await loadBackgroundPreview(
    sessionId,
    previewName,
    preview.navigationUrl ?? preview.url,
    preview.targetRevision,
  );
}

/** Select a named preview for the active session and show it in the dock. */
export async function selectActivePreview(previewName: string): Promise<void> {
  const sessionId = $activeSessionId.get();
  if (!sessionId) {
    return;
  }

  const normalized = setSessionSelectedPreviewName(sessionId, previewName);
  if (isDetachedOpenForSession(sessionId, normalized)) {
    dockBack(sessionId, normalized);
  } else {
    setSessionMode(sessionId, normalized, 'docked');
  }

  renderPreviewTabs();
  await syncActiveWebPreview();
}

export async function closeActivePreview(previewName: string): Promise<void> {
  const sessionId = $activeSessionId.get();
  if (!sessionId) {
    return;
  }

  const normalized = previewName.trim() || DEFAULT_PREVIEW_NAME;
  if (normalized === DEFAULT_PREVIEW_NAME) {
    await clearWebPreviewTarget(sessionId, normalized);
    await removePreviewFromUi(sessionId, normalized);
    return;
  }

  const deleted = await deleteWebPreviewSession(sessionId, normalized);
  if (!deleted) {
    return;
  }

  await removePreviewFromUi(sessionId, normalized);
}

export async function closePreviewFromServer(
  sessionId: string,
  previewName?: string | null,
): Promise<void> {
  const normalized = previewName?.trim() || DEFAULT_PREVIEW_NAME;
  await removePreviewFromUi(sessionId, normalized);
}

async function removePreviewFromUi(sessionId: string, previewName: string): Promise<void> {
  forgetPreview(sessionId, previewName);
  closeDetachedPreview(sessionId, previewName);
  destroyPreviewFrame(sessionId, previewName);
  removeSessionPreview(sessionId, previewName);

  if ($activeSessionId.get() !== sessionId) {
    return;
  }

  renderPreviewTabs();
  await syncActiveWebPreview();
}

function destroyMissingPreviewFrames(
  sessionId: string,
  retainedPreviewNames: readonly string[],
): void {
  const retained = new Set(retainedPreviewNames);
  for (const preview of listSessionPreviews(sessionId)) {
    if (!retained.has(preview.previewName)) {
      destroyPreviewFrame(sessionId, preview.previewName);
    }
  }
}

export { closeWebPreviewDock } from './webDock';
export { adjustInnerDockPositions, updateAllDockMargins } from './webDock';
