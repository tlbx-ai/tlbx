/**
 * Web Preview Dock
 *
 * Dock/undock logic for the web preview panel.
 * Unlike commands/git docks, this panel COEXISTS with other docks.
 * The web preview dock sits as the outermost (rightmost) panel.
 */

import { $activeSessionId, $webPreviewDocked, $webPreviewViewport } from '../../stores';
import { autoResizeAllTerminalsImmediate } from '../terminal/scaling';
import { setActionButtonActive } from '../sessionTabs';
import {
  hideIframe,
  renderPreviewTabs,
  restoreLastUrl,
  showIframe,
  unloadIframe,
} from './webPanel';
import { applyStoredViewportToFrame, getSessionPreviewFrame } from './webViewport';
import { isDetachedOpenForSession } from './webDetach';
import { clearWebPreviewTarget } from './webApi';
import { createLogger } from '../logging';
import {
  DEFAULT_PREVIEW_NAME,
  getActiveMode,
  getActivePreview,
  getActivePreviewName,
  listSessionPreviews,
  setActiveMode,
  setSessionSelectedPreviewName,
  setSessionViewport,
} from './webSessionState';

const log = createLogger('webDock');

const DOCK_MIN_WIDTH = 250;
const DOCK_MAX_WIDTH_RATIO = 0.8;
const DOCK_WIDTH_KEY = 'mt-web-preview-dock-width';

function getDockMaxWidth(panel: HTMLElement): number {
  const availableWidth = panel.parentElement?.clientWidth ?? window.innerWidth;
  return Math.max(DOCK_MIN_WIDTH, Math.floor(availableWidth * DOCK_MAX_WIDTH_RATIO));
}

function clampDockWidth(width: number, panel: HTMLElement): number {
  return Math.max(DOCK_MIN_WIDTH, Math.min(getDockMaxWidth(panel), width));
}

function handleDockLayoutChange(): void {
  autoResizeAllTerminalsImmediate();
}

function refreshDockReservations(): void {
  adjustInnerDockPositions();
  updateAllDockMargins();
}

/**
 * Get the current web preview dock width (0 if hidden).
 */
export function getWebPreviewDockWidth(): number {
  let width = 0;
  for (const id of ['web-preview-dock', 'android-device-dock']) {
    const dock = document.getElementById(id);
    if (dock && !dock.classList.contains('hidden')) width += dock.offsetWidth;
  }
  return width;
}

/**
 * Adjust the CSS `right` position of inner docks (commands, git, file-viewer)
 * so they sit to the left of the web preview dock.
 */
export function adjustInnerDockPositions(): void {
  const wpWidth = getWebPreviewDockWidth();
  for (const id of ['git-dock', 'commands-dock', 'file-viewer-dock']) {
    const el = document.getElementById(id);
    if (el) el.style.right = wpWidth > 0 && el.dataset.gitOverlay !== 'true' ? `${wpWidth}px` : '';
  }
}

/**
 * Recalculate the combined marginRight for all visible dock panels
 * on session-tab-panels elements.
 */
export function updateAllDockMargins(): void {
  let total = 0;
  for (const id of [
    'git-dock',
    'commands-dock',
    'file-viewer-dock',
    'web-preview-dock',
    'android-device-dock',
  ]) {
    const el = document.getElementById(id);
    if (
      el &&
      !el.classList.contains('hidden') &&
      el.dataset.fileOverlay !== 'true' &&
      el.dataset.gitOverlay !== 'true'
    )
      total += el.offsetWidth;
  }
  document.querySelectorAll<HTMLElement>('.session-tab-panels').forEach((p) => {
    p.style.marginRight = total > 0 ? `${total}px` : '';
    p.closest<HTMLElement>('.session-wrapper')?.classList.toggle(
      'has-right-dock-reservation',
      total > 0,
    );
  });
  const footerDock = document.getElementById('adaptive-footer-dock');
  if (footerDock) {
    footerDock.style.right = total > 0 ? `${total}px` : '';
  }
  const mainContent = document.querySelector<HTMLElement>('.main-content');
  if (mainContent) {
    if (total > 0) {
      mainContent.style.setProperty('--adaptive-footer-right-offset', `${total}px`);
    } else {
      mainContent.style.removeProperty('--adaptive-footer-right-offset');
    }
  }

  const managerQueue = document.getElementById('manager-bar-queue');
  if (managerQueue) {
    managerQueue.style.marginRight = total > 0 ? `${total}px` : '';
  }
}

/** Toggle the web preview dock panel open or closed based on current state. */
export function toggleWebPreviewDock(): void {
  const mode = getActiveMode();
  if (mode === 'docked' && $webPreviewDocked.get()) {
    closeWebPreviewDock();
  } else {
    openWebPreviewDock();
  }
}

/**
 * When the selected preview is still the empty default but the session already
 * has a live named preview target (e.g. set by an agent through the API),
 * opening the dock should show that target instead of adding an empty
 * default tab next to it.
 */
export function selectPreferredActivePreview(): void {
  const sessionId = $activeSessionId.get();
  if (!sessionId) return;
  if (getActivePreview()?.url) return;

  const named = listSessionPreviews(sessionId).find(
    (preview) => preview.previewName !== DEFAULT_PREVIEW_NAME && !!preview.url,
  );
  if (named) {
    setSessionSelectedPreviewName(sessionId, named.previewName);
  }
}

/** Open the web preview dock panel, restore saved width, and show the iframe. */
export function openWebPreviewDock(): void {
  selectPreferredActivePreview();
  renderPreviewTabs();
  setActiveMode('docked');
  $webPreviewDocked.set(true);
  setActionButtonActive('web', true);

  const dockPanel = document.getElementById('web-preview-dock');
  if (!dockPanel) return;

  dockPanel.classList.remove('hidden');

  // Restore saved width
  const savedWidth = localStorage.getItem(DOCK_WIDTH_KEY);
  if (savedWidth) {
    const w = parseInt(savedWidth, 10);
    if (w >= DOCK_MIN_WIDTH) {
      dockPanel.style.width = `${clampDockWidth(w, dockPanel)}px`;
    }
  }

  showIframe();
  restoreLastUrl();

  // Adjust inner docks and margins for coexistence
  refreshDockReservations();
  handleDockLayoutChange();

  log.info(() => 'Web preview dock opened');
}

/** Close the web preview dock panel and unload the iframe. */
export function closeWebPreviewDock(): void {
  const activeId = $activeSessionId.get();
  const activePreviewName = getActivePreviewName();
  const detachedActive = isDetachedOpenForSession(activeId, activePreviewName);
  if (!detachedActive) {
    setActiveMode('hidden');
  }
  $webPreviewDocked.set(false);
  setActionButtonActive('web', false);

  // Unload iframe to stop all network activity
  unloadIframe(activeId, activePreviewName);
  if (!detachedActive && activeId) {
    void clearWebPreviewTarget(activeId, activePreviewName);
  }
  const dockPanel = document.getElementById('web-preview-dock');
  if (dockPanel) {
    dockPanel.classList.add('hidden');
    dockPanel.style.width = '';
  }

  // Reset inner dock positions and margins
  refreshDockReservations();
  handleDockLayoutChange();

  log.info(() => 'Web preview dock closed');
}

/** Suspend the web preview dock: hide the panel but keep iframe loaded and proxy target active. */
export function suspendWebPreviewDock(): void {
  $webPreviewDocked.set(false);
  setActionButtonActive('web', false);

  const dockPanel = document.getElementById('web-preview-dock');
  if (dockPanel) {
    dockPanel.classList.add('hidden');
    dockPanel.style.width = '';
  }

  refreshDockReservations();
  handleDockLayoutChange();

  log.info(() => 'Web preview dock suspended (iframe kept alive)');
}

/** Hide the dock panel when detaching to a popup window, keeping the action button active. */
export function hideWebPreviewDockForDetach(): void {
  const activeId = $activeSessionId.get();
  const activePreviewName = getActivePreviewName();
  $webPreviewDocked.set(false);
  setActionButtonActive('web', true);
  unloadIframe(activeId, activePreviewName);

  const dockPanel = document.getElementById('web-preview-dock');
  if (dockPanel) {
    dockPanel.classList.add('hidden');
    dockPanel.style.width = '';
  }

  refreshDockReservations();
  handleDockLayoutChange();
}

/** Hide the dock during session selection without clearing an established preview target. */
export function applyWebPreviewHiddenState(): void {
  const previousWidth = getWebPreviewDockWidth();
  $webPreviewDocked.set(false);
  setActionButtonActive('web', false);
  hideIframe();

  const dockPanel = document.getElementById('web-preview-dock');
  if (dockPanel) {
    dockPanel.classList.add('hidden');
    dockPanel.style.width = '';
  }

  refreshDockReservations();
  if (previousWidth > 0) handleDockLayoutChange();
}

/** Set up mouse and touch drag handlers for resizing the web preview dock panel. */
export function setupWebPreviewDockResize(): void {
  const dockPanel = document.getElementById('web-preview-dock');
  const gripEl = dockPanel?.querySelector('.web-preview-dock-resize-grip') as HTMLElement | null;
  if (!dockPanel || !gripEl) return;

  const panel = dockPanel;
  const grip = gripEl;
  let isResizing = false;
  let startX = 0;
  let startWidth = 0;

  const getIframes = (): HTMLIFrameElement[] =>
    Array.from(panel.querySelectorAll<HTMLIFrameElement>('.web-preview-iframe'));

  function beginResize(clientX: number): void {
    isResizing = true;
    startX = clientX;
    startWidth = panel.offsetWidth;
    grip.classList.add('active');
    document.body.style.cursor = 'ew-resize';
    document.body.style.userSelect = 'none';
    for (const iframe of getIframes()) {
      iframe.style.pointerEvents = 'none';
    }
  }

  function updateResize(clientX: number): void {
    if (!isResizing) return;
    const delta = startX - clientX;
    const newWidth = clampDockWidth(startWidth + delta, panel);
    panel.style.width = `${newWidth}px`;
    refreshDockReservations();
  }

  function endResize(): void {
    if (!isResizing) return;
    isResizing = false;
    grip.classList.remove('active');
    document.body.style.cursor = '';
    document.body.style.userSelect = '';
    for (const iframe of getIframes()) {
      iframe.style.pointerEvents = '';
    }
    refreshDockReservations();
    localStorage.setItem(DOCK_WIDTH_KEY, String(panel.offsetWidth));
    handleDockLayoutChange();
  }

  const refreshAfterDockGeometryChange = (): void => {
    if (panel.classList.contains('hidden')) return;
    refreshDockReservations();
  };

  if (typeof ResizeObserver !== 'undefined') {
    const observer = new ResizeObserver(refreshAfterDockGeometryChange);
    observer.observe(panel);
  }
  window.addEventListener('resize', refreshAfterDockGeometryChange);

  grip.addEventListener('mousedown', (e: MouseEvent) => {
    beginResize(e.clientX);
    e.preventDefault();
  });
  document.addEventListener('mousemove', (e: MouseEvent) => {
    updateResize(e.clientX);
  });
  document.addEventListener('mouseup', endResize);
  window.addEventListener('blur', endResize);

  grip.addEventListener(
    'touchstart',
    (e: TouchEvent) => {
      const touch = e.touches[0];
      if (e.touches.length !== 1 || !touch) return;
      beginResize(touch.clientX);
      e.preventDefault();
    },
    { passive: false },
  );

  document.addEventListener(
    'touchmove',
    (e: TouchEvent) => {
      const touch = e.touches[0];
      if (!isResizing || e.touches.length !== 1 || !touch) return;
      updateResize(touch.clientX);
      e.preventDefault();
    },
    { passive: false },
  );

  document.addEventListener('touchend', endResize);
  document.addEventListener('touchcancel', endResize);
}

/**
 * Set the web preview iframe to a fixed viewport size for responsive testing.
 * Pass width=0, height=0 to reset to full size.
 */
export function setViewportSize(
  width: number,
  height: number,
  target?: { sessionId: string; previewName: string },
): boolean {
  const activeSessionId = $activeSessionId.get();
  const sessionId = target?.sessionId ?? activeSessionId;
  if (!sessionId) return false;
  const previewName = target?.previewName ?? getActivePreviewName();
  const iframe = getSessionPreviewFrame(sessionId, previewName);
  if (!iframe) return false;

  setSessionViewport(sessionId, previewName, width, height);
  applyStoredViewportToFrame(iframe);
  // Named background targets must not change the active preview's chrome or stores.
  if (activeSessionId !== sessionId || getActivePreviewName() !== previewName) return true;
  const body = document.querySelector<HTMLElement>('.web-preview-dock-body');
  const badge = document.getElementById('web-preview-viewport-badge');

  if (width <= 0 && height <= 0) {
    $webPreviewViewport.set(null);
    body?.classList.remove('viewport-constrained');
    if (badge) badge.classList.add('hidden');
    log.info(() => 'Viewport reset to full size');
    return true;
  }

  $webPreviewViewport.set({ width, height });
  body?.classList.add('viewport-constrained');

  if (badge) {
    badge.textContent = `${width}\u00D7${height}`;
    badge.classList.remove('hidden');
  }

  log.info(() => `Viewport set to ${width}\u00D7${height}`);
  return true;
}

/** Wire up the viewport reset badge click handler. */
export function initViewportReset(): void {
  const badge = document.getElementById('web-preview-viewport-badge');
  if (badge) {
    badge.addEventListener('click', () => {
      setViewportSize(0, 0);
    });
  }
}
