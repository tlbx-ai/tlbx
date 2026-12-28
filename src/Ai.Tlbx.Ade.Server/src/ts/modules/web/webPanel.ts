/**
 * Web Preview Panel
 *
 * Manages the URL bar, named preview tabs, and iframe content in the dock panel.
 */

import { $webPreviewUrl, $activeSessionId } from '../../stores';
import { applyStoredViewportToFrame } from './webViewport';
import { rememberPreview } from './webPreviewRecovery';
import {
  fetchPreviewCookie,
  resolvePreviewMessageTarget,
  type PreviewMessageTarget,
} from './previewMessageTarget';
import {
  clearWebPreviewState,
  getBrowserPreviewStatus,
  runBrowserCommand,
  captureBrowserScreenshotRaw,
  clearWebPreviewCookies,
  createBrowserPreviewClient,
  reloadWebPreview,
  setWebPreviewTarget,
  type BrowserPreviewClientResponse,
} from './webApi';
import { pasteToTerminal } from '../terminal';
import { sendInput } from '../comms/muxChannel';
import { getForegroundInfo } from '../process';
import { createLogger } from '../logging';
import { getAgentGuidanceFile } from '../midtermGuidance';
import { isDevMode } from '../sidebar/voiceSection';
import {
  buildPreviewLoadToken,
  PREVIEW_LOAD_TOKEN_ATTRIBUTE,
  PREVIEW_LOAD_TOKEN_DATASET_KEY,
  shouldReloadPreviewFrame,
  shouldRemountPreviewFrame,
} from './previewLoadToken';
import {
  buildProxyUrl,
  sanitizePreviewDisplayUrl,
  stripInternalPreviewQueryParams,
} from './previewProxyUrl';
import { openTopLevelPreview, resolveTopLevelProxyUrl } from './webTopLevelHandoff';
import { renderBrowserPreviewTabs } from './webPreviewTabs';
import {
  getActiveDockedClient,
  getActivePreview,
  getActivePreviewName,
  getActiveUrl,
  getSessionDockedClient,
  getSessionPreview,
  setActiveMode,
  setActiveUrl,
  setSessionDockedClient,
  setSessionNavigationUrl,
  upsertSessionPreview,
} from './webSessionState';
import { shouldSandboxPreviewFrame } from './previewSandbox';
import { getConnectPreviewIntegration } from './connectPreview';
import { buildBrowserPreviewStatusIndicatorState } from './webPreviewStatus';
import { decodeScreenshotDataUrl, normalizeUrl } from './webPanelUtils';
import { captureMobileDeviceScreenshot } from './mobileDeviceController';
import { initMobileDeviceUi, refreshMobileDeviceUi } from './mobileDeviceUi';
import type {
  PreviewCookieRequestMessage,
  PreviewCookieResponseMessage,
  PreviewLoadContext,
  PreviewNavigationMessage,
  UploadResponse,
} from './webPanelTypes';
import {
  FRAME_ALLOW_ATTR,
  PREVIEW_CONTEXT_COOKIE_NAME,
  PREVIEW_TAB_CHANGED_EVENT,
  PREVIEW_VISIBILITY_REFRESH_DELAYS_MS,
  SANDBOX_BASE_FLAGS,
  STATUS_REFRESH_INTERVAL_MS,
} from './webPanelConfig';

const log = createLogger('webPanel');
let urlInput: HTMLInputElement | null = null;
let iframeHost: HTMLElement | null = null;
let previewTabs: HTMLElement | null = null;
let statusIndicator: HTMLElement | null = null;
let actionMessage: HTMLElement | null = null;
let screenshotButton: HTMLButtonElement | null = null;
let responsiveFrameButton: HTMLButtonElement | null = null;
let loadedUrl: string | null = null;
let previewTabSelectHandler: ((previewName: string) => void) | null = null;
let previewTabCloseHandler: ((previewName: string) => void) | null = null;
let activeFrameKey: string | null = null;
const previewFrames = new Map<string, HTMLIFrameElement>();
const hiddenPreviewUnloadTimers = new Map<string, number>();
const HIDDEN_PREVIEW_IDLE_UNLOAD_MS = 180_000;
const visibilityRefreshRevision = new WeakMap<HTMLIFrameElement, number>();
const responsiveFrameByFrame = new Map<string, boolean>();
let statusRefreshTimer: number | null = null;
let screenshotInFlight = false;
type PreviewReloadMode = 'soft' | 'force' | 'hard';

/** Get the URL currently loaded in the iframe. */
export function getLoadedUrl(): string | null {
  return loadedUrl;
}

/** Register a callback for preview tab selection. */
export function setPreviewTabSelectHandler(handler: (previewName: string) => void): void {
  previewTabSelectHandler = handler;
}

export function setPreviewTabCloseHandler(handler: (previewName: string) => void): void {
  previewTabCloseHandler = handler;
}

/** Render the active session's named preview tabs. */
export function renderPreviewTabs(): void {
  if (!previewTabs) {
    return;
  }

  const sessionId = $activeSessionId.get();
  const selectedPreviewName = getActivePreviewName();
  renderBrowserPreviewTabs(
    previewTabs,
    sessionId,
    selectedPreviewName,
    (name) => previewTabSelectHandler?.(name),
    (name) => previewTabCloseHandler?.(name),
  );

  updateScreenshotButtonState();
}

/** Initialize the web preview panel. */
export function initWebPanel(): void {
  urlInput = document.getElementById('web-preview-url-input') as HTMLInputElement | null;
  iframeHost = document.getElementById('web-preview-iframe-host');
  previewTabs = document.getElementById('web-preview-tabs');
  statusIndicator = document.getElementById('web-preview-status-indicator');
  actionMessage = document.getElementById('web-preview-action-message');
  screenshotButton = document.getElementById('web-preview-screenshot') as HTMLButtonElement | null;
  responsiveFrameButton = document.getElementById(
    'web-preview-responsive-frame',
  ) as HTMLButtonElement | null;

  const goBtn = document.getElementById('web-preview-go');
  const refreshBtn = document.getElementById('web-preview-refresh');

  applyIframeSandbox();
  renderPreviewTabs();

  goBtn?.addEventListener('click', () => {
    void handleGo();
  });
  urlInput?.addEventListener('keydown', (e: KeyboardEvent) => {
    if (e.key === 'Enter') {
      e.preventDefault();
      void handleGo();
      return;
    }
    if (e.key === 'Escape') {
      e.preventDefault();
      restoreCurrentUrlToInput();
    }
  });
  refreshBtn?.addEventListener('click', (e: MouseEvent) => {
    const hard = e.shiftKey || e.ctrlKey || e.altKey;
    void handleRefresh(hard ? 'hard' : 'force');
  });
  screenshotButton?.addEventListener('click', (event: MouseEvent) => {
    void handleScreenshot(event.ctrlKey);
  });
  responsiveFrameButton?.addEventListener('click', () => {
    handleResponsiveFrameToggle();
  });
  document.getElementById('web-preview-clear-cookies')?.addEventListener('click', () => {
    closeWebPreviewOverflowMenu();
    void handleClearCookies();
  });
  document.getElementById('web-preview-open-top-level')?.addEventListener('click', () => {
    closeWebPreviewOverflowMenu();
    openTopLevelPreview({
      getProxyUrl: getActiveTopLevelProxyUrl,
      reload: () => void handleRefresh('force'),
      setMessage: setActionMessage,
    });
  });
  document.getElementById('web-preview-clear-state')?.addEventListener('click', () => {
    closeWebPreviewOverflowMenu();
    void handleClearState();
  });
  initWebPreviewOverflowMenu();
  initMobileDeviceUi({
    closeMenu: closeWebPreviewOverflowMenu,
    setMessage: setActionMessage,
  });
  document.getElementById('web-preview-agent-hint')?.addEventListener('click', handleAgentHint);
  const handleStatusActivityChange = (): void => {
    syncStatusRefreshTimer();
    void refreshBrowserPreviewStatus();
  };
  document.addEventListener('visibilitychange', handleStatusActivityChange);
  window.addEventListener('focus', handleStatusActivityChange);
  window.addEventListener('blur', handleStatusActivityChange);
  $webPreviewUrl.subscribe(() => {
    syncStatusRefreshTimer();
  });
  syncStatusRefreshTimer();

  window.addEventListener('message', (e: MessageEvent<unknown>) => {
    const frame = findPreviewIframeByWindow(e.source);
    if (!frame) return;
    const frameKey = frame.dataset.previewFrameKey;
    if (frameKey && frame.classList.contains('hidden')) {
      scheduleHiddenPreviewUnload(frameKey);
    }

    const data = e.data as { type?: string } | null;
    if (!data || typeof data.type !== 'string') {
      return;
    }

    if (data.type === 'mt-navigation') {
      const nav = e.data as PreviewNavigationMessage;
      const target = resolvePreviewMessageTarget(frame, e.source, nav);
      if (!target) return;
      // The bridge announces itself before load, which may be held up by images.
      refreshPreviewBridgeVisibility(frame, activeFrameKey === frame.dataset.previewFrameKey);
      updateUrlBarFromIframe(
        target,
        nav.url,
        nav.upstreamUrl,
        typeof nav.targetOrigin === 'string' ? nav.targetOrigin : undefined,
      );
      return;
    }

    if (data.type === 'mt-cookie-request') {
      const request = e.data as PreviewCookieRequestMessage;
      const target = resolvePreviewMessageTarget(frame, e.source, request);
      if (!target) return;
      void handleCookieBridgeRequest(e, request, target);
    }
  });
}

/** Restore the active preview URL into the URL bar. */
export function restoreLastUrl(): void {
  const saved = getActiveUrl();
  if (!urlInput) {
    return;
  }
  urlInput.value = saved ?? '';
  updateScreenshotButtonState();
}

function initWebPreviewOverflowMenu(): void {
  const trigger = document.getElementById('web-preview-more') as HTMLButtonElement | null;
  const menu = document.getElementById('web-preview-overflow-menu');
  if (!trigger || !menu) {
    return;
  }

  trigger.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    const open = menu.hidden;
    menu.hidden = !open;
    trigger.setAttribute('aria-expanded', String(open));
  });

  menu.addEventListener('click', (event) => {
    event.stopPropagation();
  });

  document.addEventListener('click', closeWebPreviewOverflowMenu);
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') {
      closeWebPreviewOverflowMenu();
    }
  });
}

function closeWebPreviewOverflowMenu(): void {
  const trigger = document.getElementById('web-preview-more') as HTMLButtonElement | null;
  const menu = document.getElementById('web-preview-overflow-menu');
  if (!trigger || !menu || menu.hidden) {
    return;
  }

  menu.hidden = true;
  trigger.setAttribute('aria-expanded', 'false');
}

function getProxyPrefix(routeKey: string): string {
  return `/webpreview/${encodeURIComponent(routeKey)}`;
}

function setPreviewContextCookie(previewClient: BrowserPreviewClientResponse): void {
  const routeKey = previewClient.routeKey.trim();
  if (!routeKey || !previewClient.previewId || !previewClient.previewToken) {
    return;
  }

  const payload = encodeURIComponent(
    JSON.stringify({
      sessionId: previewClient.sessionId ?? '',
      previewName: previewClient.previewName,
      routeKey: previewClient.routeKey,
      previewId: previewClient.previewId,
      previewToken: previewClient.previewToken,
    }),
  );

  document.cookie =
    `${PREVIEW_CONTEXT_COOKIE_NAME}=${payload}; ` +
    `path=${getProxyPrefix(routeKey)}/; secure; samesite=lax`;
}

function shouldAllowSameOriginSandbox(frameOrigin?: string): boolean {
  if (!frameOrigin) {
    return false;
  }

  try {
    return new URL(frameOrigin).origin !== window.location.origin;
  } catch {
    return false;
  }
}

function getSandboxFlags(frameOrigin?: string): string {
  const flags = [...SANDBOX_BASE_FLAGS];
  if (getConnectPreviewIntegration() && shouldAllowSameOriginSandbox(frameOrigin)) {
    flags.push('allow-same-origin');
  }
  return flags.join(' ');
}

function applyIframeSandbox(
  frameOrigin?: string,
  targetFrame?: HTMLIFrameElement | null,
  targetUrl?: string | null,
): void {
  const frame = targetFrame ?? getActiveIframe();
  if (!frame) {
    return;
  }

  if (
    !getConnectPreviewIntegration() ||
    shouldSandboxPreviewFrame(targetUrl ?? getActiveUrl(), isDevMode())
  ) {
    frame.setAttribute('sandbox', getSandboxFlags(frameOrigin));
    return;
  }
  frame.removeAttribute('sandbox');
}

async function handleGo(): Promise<void> {
  if (!urlInput) {
    return;
  }

  const sessionId = $activeSessionId.get();
  const previewName = getActivePreviewName();
  if (!sessionId) {
    return;
  }

  const url = normalizeUrl(urlInput.value.trim());
  if (!url) {
    return;
  }

  urlInput.value = url;

  setActionMessage('info', null);

  log.info(() => `Setting web preview target: ${sessionId}/${previewName} -> ${url}`);
  const result = await setWebPreviewTarget(sessionId, previewName, url);
  if (!result?.active) {
    setActionMessage('error', 'Navigation failed: tlbx could not set the preview target.');
    log.warn(() => 'Failed to set web preview target');
    return;
  }

  setActiveMode('docked');
  upsertSessionPreview(result);
  setCurrentPreviewUrl(result.url ?? url);
  await loadPreview();
}

function decodeIframeNavigationUrl(
  iframeUrl: string,
  routeKey: string,
  targetOrigin?: string,
  targetUrl?: string | null,
): string | null {
  const parsed = new URL(iframeUrl, window.location.origin);
  const prefix = getProxyPrefix(routeKey);

  if (parsed.pathname === `${prefix}/_ext`) {
    return parsed.searchParams.get('u');
  }

  let path = parsed.pathname;
  if (path.startsWith(`${prefix}/`)) {
    path = path.slice(prefix.length);
  } else if (path === prefix) {
    path = '/';
  } else {
    return parsed.toString();
  }

  stripInternalPreviewQueryParams(parsed);

  const baseOrigin =
    targetOrigin ||
    (() => {
      const target = targetUrl;
      if (!target) {
        return null;
      }
      return new URL(target).origin;
    })();

  if (!baseOrigin) {
    return null;
  }

  return `${baseOrigin}${path}${parsed.search}${parsed.hash}`;
}

function setCurrentPreviewUrl(url: string | null, updateInput = true): void {
  const sanitizedUrl = url ? sanitizePreviewDisplayUrl(url) : null;
  const nextInputValue = sanitizedUrl ?? '';
  if (
    loadedUrl === sanitizedUrl &&
    $webPreviewUrl.get() === sanitizedUrl &&
    (!updateInput || !urlInput || urlInput.value === nextInputValue)
  ) {
    return;
  }

  loadedUrl = sanitizedUrl;
  setActiveUrl(sanitizedUrl);
  $webPreviewUrl.set(sanitizedUrl);
  if (updateInput && urlInput) {
    urlInput.value = nextInputValue;
  }
  updateScreenshotButtonState();
}

function restoreCurrentUrlToInput(): void {
  if (!urlInput) {
    return;
  }

  urlInput.value = getActiveUrl() ?? $webPreviewUrl.get() ?? '';
  urlInput.select();
}

async function ensureDockedPreviewClient(
  sessionId: string,
  previewName: string,
  generation?: number,
): Promise<BrowserPreviewClientResponse | null> {
  const existing = getSessionDockedClient(sessionId, previewName);
  const status = existing ? await getBrowserPreviewStatus(sessionId, previewName) : null;
  if (generation !== undefined && generation !== loadGeneration) return null;
  if (
    existing?.previewId &&
    existing.previewToken &&
    existing.routeKey &&
    existing.ownershipGeneration === status?.ownershipGeneration
  ) {
    return existing;
  }

  const created = await createBrowserPreviewClient(sessionId, previewName);
  if (generation !== undefined && generation !== loadGeneration) return null;
  if (!created) {
    return null;
  }

  setSessionDockedClient(sessionId, previewName, created);
  return created;
}

function getPreviewFrameKey(sessionId: string, previewName: string): string {
  return `${sessionId}::${previewName}`;
}

function getActivePreviewFrameKey(): string | null {
  const sessionId = $activeSessionId.get();
  if (!sessionId) {
    return null;
  }

  return getPreviewFrameKey(sessionId, getActivePreviewName());
}

function getActiveIframe(): HTMLIFrameElement | null {
  const key = activeFrameKey ?? getActivePreviewFrameKey();
  if (!key) {
    return null;
  }

  return previewFrames.get(key) ?? null;
}

function createPreviewIframe(frameKey: string): HTMLIFrameElement | null {
  if (!iframeHost) {
    return null;
  }

  const frame = document.createElement('iframe');
  frame.className = 'web-preview-iframe hidden';
  frame.src = 'about:blank';
  frame.setAttribute('allow', FRAME_ALLOW_ATTR.trim());
  frame.dataset.previewFrameKey = frameKey;
  frame.addEventListener('load', () => {
    refreshPreviewBridgeVisibility(frame, activeFrameKey === frameKey);
  });
  iframeHost.appendChild(frame);
  previewFrames.set(frameKey, frame);
  applyStoredViewportToFrame(frame);
  return frame;
}

function replacePreviewIframe(frameKey: string): HTMLIFrameElement | null {
  const existing = previewFrames.get(frameKey);
  if (existing) {
    destroyPreviewFrameByKey(frameKey, existing);
  }

  if (activeFrameKey === frameKey) {
    activeFrameKey = null;
  }

  return createPreviewIframe(frameKey);
}

function ensurePreviewIframe(sessionId: string, previewName: string): HTMLIFrameElement | null {
  const frameKey = getPreviewFrameKey(sessionId, previewName);
  return previewFrames.get(frameKey) ?? createPreviewIframe(frameKey);
}

function cancelHiddenPreviewUnload(frameKey: string): void {
  const timer = hiddenPreviewUnloadTimers.get(frameKey);
  if (timer === undefined) return;
  window.clearTimeout(timer);
  hiddenPreviewUnloadTimers.delete(frameKey);
}

function scheduleHiddenPreviewUnload(frameKey: string): void {
  cancelHiddenPreviewUnload(frameKey);
  hiddenPreviewUnloadTimers.set(
    frameKey,
    window.setTimeout(() => {
      hiddenPreviewUnloadTimers.delete(frameKey);
      const frame = previewFrames.get(frameKey);
      if (frame && activeFrameKey !== frameKey && frame.classList.contains('hidden')) {
        destroyPreviewFrameByKey(frameKey, frame);
      }
    }, HIDDEN_PREVIEW_IDLE_UNLOAD_MS),
  );
}

function destroyPreviewFrameByKey(
  frameKey: string,
  frame: HTMLIFrameElement | null = previewFrames.get(frameKey) ?? null,
): void {
  cancelHiddenPreviewUnload(frameKey);
  if (!frame) return;

  frame.name = '';
  frame.src = 'about:blank';
  frame.removeAttribute(PREVIEW_LOAD_TOKEN_ATTRIBUTE);
  frame.remove();
  previewFrames.delete(frameKey);
  responsiveFrameByFrame.delete(frameKey);

  if (activeFrameKey === frameKey) {
    activeFrameKey = null;
    loadedUrl = null;
  }
}

export function destroyPreviewFrame(sessionId: string, previewName: string): void {
  destroyPreviewFrameByKey(getPreviewFrameKey(sessionId, previewName));
}

function findPreviewIframeByWindow(source: MessageEventSource | null): HTMLIFrameElement | null {
  if (!source) {
    return null;
  }

  for (const frame of previewFrames.values()) {
    if (frame.contentWindow === source) {
      return frame;
    }
  }

  return null;
}

function refreshPreviewBridgeVisibility(frame: HTMLIFrameElement, visible: boolean): void {
  const revision = (visibilityRefreshRevision.get(frame) ?? 0) + 1;
  visibilityRefreshRevision.set(frame, revision);
  const postRefresh = (): void => {
    if (!frame.isConnected || visibilityRefreshRevision.get(frame) !== revision) return;
    try {
      frame.contentWindow?.postMessage(
        {
          type: 'mt-refresh-browser-state',
          force: true,
          visible,
          panelVisible: visible,
          context: frame.name ? (JSON.parse(frame.name) as unknown) : null,
        },
        '*',
      );
    } catch {
      // Ignore cross-origin or not-yet-loaded frames; the next load creates a fresh bridge.
    }
  };

  for (const delayMs of PREVIEW_VISIBILITY_REFRESH_DELAYS_MS) {
    if (delayMs === 0) {
      postRefresh();
      continue;
    }

    window.setTimeout(postRefresh, delayMs);
  }
}

function setVisiblePreviewFrame(frameKey: string | null): void {
  activeFrameKey = frameKey;
  for (const [key, frame] of previewFrames) {
    const isActive = key === frameKey;
    if (!isActive && !frame.classList.contains('hidden')) {
      // Preserve the last real viewport when switching away from a visible document.
      const bounds = frame.getBoundingClientRect();
      if (bounds.width > 0 && bounds.height > 0) {
        frame.style.setProperty('--preview-background-width', `${Math.round(bounds.width)}px`);
        frame.style.setProperty('--preview-background-height', `${Math.round(bounds.height)}px`);
      }
    }
    frame.classList.toggle('hidden', !isActive);
    frame.setAttribute('aria-hidden', isActive ? 'false' : 'true');
    frame.tabIndex = isActive ? 0 : -1;
    if (isActive) {
      cancelHiddenPreviewUnload(key);
      applyStoredViewportToFrame(frame);
    } else {
      scheduleHiddenPreviewUnload(key);
    }
    refreshPreviewBridgeVisibility(frame, isActive);
  }
  applyResponsiveFrameChrome(frameKey);
  refreshMobileDeviceUi();
  window.dispatchEvent(new CustomEvent(PREVIEW_TAB_CHANGED_EVENT, { detail: { frameKey } }));
}

function isResponsiveFrameEnabled(frameKey: string | null = activeFrameKey): boolean {
  return frameKey !== null && responsiveFrameByFrame.get(frameKey) === true;
}

function applyResponsiveFrameChrome(frameKey: string | null = activeFrameKey): void {
  const enabled = isResponsiveFrameEnabled(frameKey);
  const dockBody = document.querySelector('.web-preview-dock-body');
  dockBody?.classList.toggle('responsive-mobile-frame', enabled);
  if (!responsiveFrameButton) {
    return;
  }

  responsiveFrameButton.setAttribute('aria-pressed', String(enabled));
  responsiveFrameButton.setAttribute(
    'aria-label',
    `${enabled ? 'Disable' : 'Enable'} responsive mobile frame`,
  );
  responsiveFrameButton.title = enabled ? 'Responsive mobile frame on' : 'Responsive mobile frame';
}

function handleResponsiveFrameToggle(): void {
  const frameKey = getActivePreviewFrameKey();
  if (!frameKey) {
    return;
  }

  const next = !isResponsiveFrameEnabled(frameKey);
  responsiveFrameByFrame.set(frameKey, next);
  applyResponsiveFrameChrome(frameKey);
}

function postCookieBridgeResponse(
  target: WindowProxy | null,
  message: PreviewCookieResponseMessage,
): void {
  if (!target) {
    return;
  }
  target.postMessage(message, '*');
}

function createCookieBridgeResponseMessage(
  request: PreviewCookieRequestMessage,
): PreviewCookieResponseMessage {
  const responseMessage: PreviewCookieResponseMessage = {
    type: 'mt-cookie-response',
    requestId: request.requestId,
  };
  if (typeof request.previewId === 'string') {
    responseMessage.previewId = request.previewId;
  }
  if (typeof request.previewToken === 'string') {
    responseMessage.previewToken = request.previewToken;
  }
  if (typeof request.sessionId === 'string') {
    responseMessage.sessionId = request.sessionId;
  }
  if (typeof request.previewName === 'string') {
    responseMessage.previewName = request.previewName;
  }
  return responseMessage;
}

function getActiveTopLevelProxyUrl(): string | null {
  const activePreview = getActivePreview();
  const activeClient = getActiveDockedClient();
  return resolveTopLevelProxyUrl({
    frameSrc: getActiveIframe()?.src,
    activeClient,
    currentUrl: activePreview?.url ?? getActiveUrl() ?? $webPreviewUrl.get(),
    targetRevision: activePreview?.targetRevision ?? 0,
    origin: activeClient?.origin ?? window.location.origin,
    buildProxyUrl,
  });
}

async function handleCookieBridgeRequest(
  event: MessageEvent<unknown>,
  request: PreviewCookieRequestMessage,
  previewTarget: PreviewMessageTarget,
): Promise<void> {
  const target = event.source as WindowProxy | null;
  const responseMessage = createCookieBridgeResponseMessage(request);

  try {
    const response = await fetchPreviewCookie(request, previewTarget, window.location.origin);

    if (!response.ok) {
      responseMessage.error = `Cookie bridge failed: ${response.status}`;
      postCookieBridgeResponse(target, responseMessage);
      return;
    }

    const data = (await response.json()) as { header?: string };
    responseMessage.header = typeof data.header === 'string' ? data.header : '';
  } catch (error) {
    responseMessage.error = String(error);
  }

  postCookieBridgeResponse(target, responseMessage);
}

function clearActivePreviewFrame(): void {
  setVisiblePreviewFrame(null);
  loadedUrl = null;
  hideStatusIndicator();
  updateScreenshotButtonState();
}

function isStillActivePreviewSession(sessionId: string, previewName: string): boolean {
  return $activeSessionId.get() === sessionId && getActivePreviewName() === previewName;
}

let loadGeneration = 0;
async function resolvePreviewLoadContext(generation: number): Promise<PreviewLoadContext | null> {
  const sessionId = $activeSessionId.get();
  const previewName = getActivePreviewName();
  const currentPreview = getActivePreview();
  const currentUrl = currentPreview?.url ?? $webPreviewUrl.get();
  const currentTargetRevision = currentPreview?.targetRevision ?? 0;

  if (!currentUrl || !sessionId) {
    clearActivePreviewFrame();
    return null;
  }

  const previewClient = await ensureDockedPreviewClient(sessionId, previewName, generation);
  if (generation !== loadGeneration || !isStillActivePreviewSession(sessionId, previewName)) {
    return null;
  }
  if (!previewClient) {
    setVisiblePreviewFrame(null);
    log.warn(() => `Failed to create browser preview client for ${sessionId}/${previewName}`);
    await refreshBrowserPreviewStatus();
    return null;
  }

  return {
    sessionId,
    previewName,
    currentUrl,
    currentTargetRevision,
    frameKey: getPreviewFrameKey(sessionId, previewName),
    previewClient,
  };
}

function ensurePreviewLoadFrame(sessionId: string, previewName: string): HTMLIFrameElement | null {
  const frame = ensurePreviewIframe(sessionId, previewName);
  if (!frame) {
    throw new Error(
      `Failed to allocate preview iframe for ${sessionId}/${previewName}. Reload the tlbx UI.`,
    );
  }
  return frame;
}

function resetBrokenPreviewFrame(frame: HTMLIFrameElement): void {
  frame.name = '';
  frame.src = 'about:blank';
  frame.classList.add('hidden');
  frame.removeAttribute(PREVIEW_LOAD_TOKEN_ATTRIBUTE);
}

/** Load the current active named preview into the iframe. */
export async function loadPreview(reloadToken?: string): Promise<void> {
  if (!iframeHost) {
    return;
  }

  const generation = ++loadGeneration;
  const context = await resolvePreviewLoadContext(generation);
  if (!context || generation !== loadGeneration) {
    return;
  }

  await renderPreviewFrame(context, true, reloadToken);
}

async function renderPreviewFrame(
  context: PreviewLoadContext,
  visible: boolean,
  reloadToken?: string,
): Promise<void> {
  const { sessionId, previewName, currentUrl, currentTargetRevision, frameKey, previewClient } =
    context;
  const initialFrame = ensurePreviewLoadFrame(sessionId, previewName);
  if (!initialFrame) {
    return;
  }

  let frame: HTMLIFrameElement = initialFrame;

  try {
    if (
      shouldRemountPreviewFrame(
        frame,
        JSON.stringify(previewClient),
        currentUrl,
        currentTargetRevision,
      )
    ) {
      const replacementFrame = replacePreviewIframe(frameKey);
      if (!replacementFrame) {
        log.warn(() => `Failed to recreate preview iframe for ${sessionId}/${previewName}`);
        return;
      }
      frame = replacementFrame;
    }

    applyIframeSandbox(previewClient.origin, frame, currentUrl);
    setPreviewContextCookie(previewClient);
    frame.name = JSON.stringify({ ...previewClient, targetRevision: currentTargetRevision });
    const proxyUrl = buildProxyUrl(
      currentUrl,
      previewClient,
      currentTargetRevision,
      previewClient.origin ?? window.location.origin,
      reloadToken ? { reloadToken } : {},
    );
    if (shouldReloadPreviewFrame(frame, proxyUrl, currentUrl, currentTargetRevision)) {
      if (frame.src === proxyUrl) {
        frame.src = 'about:blank';
      }
      frame.src = proxyUrl;
    }
    frame.dataset[PREVIEW_LOAD_TOKEN_DATASET_KEY] = buildPreviewLoadToken(
      currentUrl,
      currentTargetRevision,
    );
    rememberPreview({
      sessionId,
      previewName,
      url: currentUrl,
      targetRevision: currentTargetRevision,
    });
    if (visible) {
      setVisiblePreviewFrame(frameKey);
      loadedUrl = currentUrl;
      await refreshBrowserPreviewStatus();
    } else {
      frame.classList.add('hidden');
      frame.setAttribute('aria-hidden', 'true');
      frame.tabIndex = -1;
      refreshPreviewBridgeVisibility(frame, false);
    }
  } catch (error) {
    resetBrokenPreviewFrame(frame);
    if (visible) {
      await refreshBrowserPreviewStatus();
    }
    throw error;
  }
}

/**
 * Attach a preview owned by a background terminal without changing the visible
 * tlbx session or dock. This keeps CLI automation controllable while preserving
 * the user's current working context.
 */
export async function loadBackgroundPreview(
  sessionId: string,
  previewName: string,
  currentUrl: string,
  currentTargetRevision: number,
): Promise<void> {
  if (!iframeHost) throw new Error('The tlbx preview host is unavailable. Reload the UI.');
  if (isStillActivePreviewSession(sessionId, previewName)) {
    await loadPreview();
    return;
  }

  const previewClient = await ensureDockedPreviewClient(sessionId, previewName);
  if (!previewClient) throw new Error('Failed to register the browser preview. Reload the UI.');
  if (isStillActivePreviewSession(sessionId, previewName)) {
    await loadPreview();
    return;
  }

  await renderPreviewFrame(
    {
      sessionId,
      previewName,
      currentUrl,
      currentTargetRevision,
      frameKey: getPreviewFrameKey(sessionId, previewName),
      previewClient,
    },
    false,
  );
}

async function handleRefresh(mode: PreviewReloadMode = 'force'): Promise<void> {
  const sessionId = $activeSessionId.get();
  const previewName = getActivePreviewName();
  if (!sessionId) {
    return;
  }

  if (mode === 'hard') {
    await clearWebPreviewBrowserStateAsync();
  }

  // Keep the current document/revision alive through its storage flush barrier.
  // Replacing the target first invalidates its pending writes and loses data.
  if (!(await reloadWebPreview(sessionId, previewName, mode))) {
    setActionMessage(
      'error',
      'Reload cancelled: the preview could not confirm that storage was saved.',
    );
    return;
  }
  await refreshBrowserPreviewStatus();
}

/**
 * Update the URL bar to reflect in-iframe navigation.
 */
function updateUrlBarFromIframe(
  target: PreviewMessageTarget,
  iframeUrl: string,
  upstreamUrl?: string,
  targetOrigin?: string,
): void {
  try {
    const displayUrl =
      upstreamUrl ||
      decodeIframeNavigationUrl(
        iframeUrl,
        target.routeKey,
        targetOrigin,
        target.preview.navigationUrl ?? target.preview.url,
      );
    if (!displayUrl) {
      return;
    }
    const sanitized = sanitizePreviewDisplayUrl(displayUrl);
    setSessionNavigationUrl(target.sessionId, target.previewName, sanitized);
    rememberPreview({
      sessionId: target.sessionId,
      previewName: target.previewName,
      url: sanitized,
      targetRevision: target.preview.targetRevision,
    });
    if (isStillActivePreviewSession(target.sessionId, target.previewName)) {
      loadedUrl = sanitized;
      $webPreviewUrl.set(sanitized);
      if (urlInput) urlInput.value = sanitized;
    }
  } catch {
    // ignore malformed URLs
  }
}

/** Show the web preview iframe and hide the detached placeholder. */
export function showIframe(): void {
  const frameKey = getActivePreviewFrameKey();
  if (frameKey) {
    setVisiblePreviewFrame(frameKey);
  }
  const placeholder = document.getElementById('web-preview-detached-msg');
  if (placeholder) {
    placeholder.classList.add('hidden');
  }
}

/** Hide the web preview iframe. */
export function hideIframe(): void {
  setVisiblePreviewFrame(null);
}

/** Unload the iframe by navigating to about:blank and hiding it. */
export function unloadIframe(sessionId?: string | null, previewName?: string | null): void {
  if (!sessionId || !previewName || isStillActivePreviewSession(sessionId, previewName))
    loadGeneration++;
  const frameKey =
    sessionId && previewName
      ? getPreviewFrameKey(sessionId, previewName)
      : getActivePreviewFrameKey();
  if (!frameKey) {
    loadedUrl = null;
    return;
  }

  const frame = previewFrames.get(frameKey);
  if (frame) destroyPreviewFrameByKey(frameKey, frame);
  if (activeFrameKey === frameKey) {
    activeFrameKey = null;
    loadedUrl = null;
  }
}

/** Show the detached placeholder message and hide the iframe. */
export function showDetachedPlaceholder(): void {
  hideIframe();
  const placeholder = document.getElementById('web-preview-detached-msg');
  if (placeholder) {
    placeholder.classList.remove('hidden');
  }
}

/** Hide the detached placeholder message and show the iframe. */
export function hideDetachedPlaceholder(): void {
  const placeholder = document.getElementById('web-preview-detached-msg');
  if (placeholder) {
    placeholder.classList.add('hidden');
  }
  showIframe();
}

/**
 * Inject a chat message into the active terminal telling the agent to read
 * the browser control guidance file.
 */
function handleAgentHint(): void {
  const sessionId = $activeSessionId.get();
  if (!sessionId) {
    return;
  }

  const fg = getForegroundInfo(sessionId);
  const guidanceFile = getAgentGuidanceFile(fg.name);
  const message = `Read the file ${guidanceFile} for instructions on how to interact with this browser preview.\n`;

  sendInput(sessionId, message);
}

function setActionMessage(severity: 'info' | 'error', message: string | null): void {
  if (!actionMessage) {
    return;
  }

  if (!message) {
    actionMessage.textContent = '';
    actionMessage.classList.add('hidden');
    actionMessage.dataset.severity = '';
    return;
  }

  actionMessage.textContent = message;
  actionMessage.dataset.severity = severity;
  actionMessage.classList.remove('hidden');
}

function updateScreenshotButtonState(): void {
  if (!screenshotButton) {
    return;
  }

  const sessionId = $activeSessionId.get();
  const preview = getSessionPreview(sessionId, getActivePreviewName());
  screenshotButton.disabled = screenshotInFlight || !preview?.url;
}

function setScreenshotButtonBusy(active: boolean): void {
  if (!screenshotButton) {
    return;
  }

  const idleTitle = screenshotButton.dataset.idleTitle ?? screenshotButton.title;
  screenshotButton.dataset.idleTitle = idleTitle;

  if (active) {
    screenshotButton.disabled = true;
    screenshotButton.setAttribute('aria-busy', 'true');
    screenshotButton.classList.add('web-preview-action-working');
    screenshotButton.title = 'Capturing screenshot...';
    return;
  }

  screenshotButton.setAttribute('aria-busy', 'false');
  screenshotButton.classList.remove('web-preview-action-working');
  screenshotButton.title = idleTitle;
  updateScreenshotButtonState();
}

/**
 * Capture a screenshot of a named web preview.
 */
async function handleScreenshot(download = false, requestedPreviewName?: string): Promise<void> {
  if (screenshotInFlight) {
    return;
  }

  const sessionId = $activeSessionId.get();
  const previewName = requestedPreviewName ?? getActivePreviewName();
  const preview = getSessionPreview(sessionId, previewName);
  if (!sessionId || !preview?.url) {
    setActionMessage('error', 'Screenshot failed: there is no active browser preview to capture.');
    return;
  }

  screenshotInFlight = true;
  setActionMessage('info', null);
  setScreenshotButtonBusy(true);

  const ts = new Date().toISOString().replace(/[:.]/g, '-');
  const filename = `screenshot_${ts}.png`;

  try {
    const deviceCapture = await captureMobileDeviceScreenshot(sessionId, previewName);
    const dataUrl =
      deviceCapture ?? (await captureBrowserScreenshotRaw(sessionId, undefined, previewName));
    if (!dataUrl) {
      setActionMessage(
        'error',
        'Screenshot failed: tlbx did not receive image data back from the dev browser.',
      );
      log.warn(() => 'Browser screenshot capture failed');
      return;
    }

    const blob = decodeScreenshotDataUrl(dataUrl);
    if (!blob) {
      setActionMessage('error', 'Screenshot failed: the returned image data could not be decoded.');
      log.warn(() => 'Failed to decode browser screenshot');
      return;
    }

    if (download) {
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = filename;
      link.click();
      URL.revokeObjectURL(url);
      setActionMessage('info', null);
      log.info(() => 'Screenshot downloaded');
      return;
    }

    const file = new File([blob], filename, { type: 'image/png' });
    const formData = new FormData();
    formData.append('file', file);

    const resp = await fetch(`/api/sessions/${sessionId}/upload`, {
      method: 'POST',
      body: formData,
    });
    if (!resp.ok) {
      setActionMessage(
        'error',
        `Screenshot failed: tlbx could not upload it to the session (${resp.status}).`,
      );
      log.warn(() => `Screenshot upload failed: ${resp.status}`);
      return;
    }
    const result = (await resp.json()) as UploadResponse;
    if (result.path) {
      await pasteToTerminal(sessionId, result.path, true);
      setActionMessage('info', null);
      log.info(() => 'Screenshot pasted to terminal');
      return;
    }
    setActionMessage(
      'error',
      'Screenshot failed: the upload completed but tlbx did not return a usable file path.',
    );
  } catch (err) {
    setActionMessage('error', `Screenshot failed: ${String(err)}`);
    log.warn(() => `Screenshot upload error: ${String(err)}`);
  } finally {
    screenshotInFlight = false;
    setScreenshotButtonBusy(false);
  }
}

async function handleClearCookies(): Promise<void> {
  const sessionId = $activeSessionId.get();
  const previewName = getActivePreviewName();
  if (!sessionId) {
    return;
  }

  const ok = await clearWebPreviewCookies(sessionId, previewName);
  if (ok) {
    log.info(() => 'Cookies cleared');
    await loadPreview();
  } else {
    log.warn(() => 'Failed to clear cookies');
    await refreshBrowserPreviewStatus();
  }
}

async function handleClearState(): Promise<void> {
  const sessionId = $activeSessionId.get();
  const previewName = getActivePreviewName();
  if (!sessionId) {
    return;
  }

  const cleared = await clearWebPreviewState(sessionId, previewName);
  if (!cleared) {
    setStatusIndicatorMessage('error', 'Failed to clear the session-scoped preview state.');
    log.warn(() => 'Failed to clear session-scoped preview state');
    await refreshBrowserPreviewStatus();
    return;
  }

  upsertSessionPreview(cleared);
  setCurrentPreviewUrl(cleared.url);

  const browserResult = await runBrowserCommand('clearstate', sessionId, previewName);

  if (!browserResult?.success) {
    const error =
      browserResult?.error?.trim() ||
      'Server-side preview state was cleared, but browser-side state could not be cleared.';
    setStatusIndicatorMessage(
      'warn',
      `Server-side preview state cleared. Browser-side state could not be fully cleared: ${error}`,
    );
    log.warn(() => `Browser-side clearstate failed: ${error}`);
  } else {
    log.info(() => 'Preview state cleared');
  }

  await loadPreview();
}

async function clearWebPreviewBrowserStateAsync(): Promise<void> {
  if ('serviceWorker' in navigator) {
    try {
      const registrations = await navigator.serviceWorker.getRegistrations();
      await Promise.all(
        registrations.filter((r) => r.scope.includes('/webpreview')).map((r) => r.unregister()),
      );
    } catch {
      // ignore
    }
  }

  if ('caches' in window) {
    try {
      const keys = await caches.keys();
      await Promise.all(
        keys.filter((k) => k.toLowerCase().includes('webpreview')).map((k) => caches.delete(k)),
      );
    } catch {
      // ignore
    }
  }
}

function isWebPreviewDockVisible(): boolean {
  if (document.visibilityState !== 'visible') return false;
  const dock = document.getElementById('web-preview-dock');
  return Boolean(dock && !dock.classList.contains('hidden'));
}

function syncStatusRefreshTimer(): void {
  if (!isWebPreviewDockVisible() || !$webPreviewUrl.get()) {
    if (statusRefreshTimer !== null) window.clearInterval(statusRefreshTimer);
    statusRefreshTimer = null;
    return;
  }
  statusRefreshTimer ??= window.setInterval(
    () => void refreshBrowserPreviewStatus(),
    STATUS_REFRESH_INTERVAL_MS,
  );
}

function hideStatusIndicator(): void {
  if (!statusIndicator || statusIndicator.classList.contains('hidden')) {
    return;
  }

  statusIndicator.textContent = '!';
  statusIndicator.title = '';
  statusIndicator.classList.add('hidden');
  statusIndicator.dataset.severity = 'info';
  statusIndicator.setAttribute('aria-hidden', 'true');
  statusIndicator.removeAttribute('aria-label');
}

function setStatusIndicatorMessage(severity: 'info' | 'warn' | 'error', message: string): void {
  if (!statusIndicator) {
    return;
  }
  if (
    !statusIndicator.classList.contains('hidden') &&
    statusIndicator.dataset.severity === severity &&
    statusIndicator.title === message
  ) {
    return;
  }

  statusIndicator.textContent = '!';
  statusIndicator.title = message;
  statusIndicator.dataset.severity = severity;
  statusIndicator.classList.remove('hidden');
  statusIndicator.setAttribute('aria-hidden', 'false');
  statusIndicator.setAttribute('aria-label', message);
}

async function refreshBrowserPreviewStatus(): Promise<void> {
  if (!isWebPreviewDockVisible()) {
    syncStatusRefreshTimer();
    return;
  }

  const sessionId = $activeSessionId.get();
  if (!sessionId) {
    hideStatusIndicator();
    return;
  }

  const previewName = getActivePreviewName();
  const preview = getActivePreview();
  if (!preview?.url && !getActiveDockedClient()?.previewId) {
    hideStatusIndicator();
    return;
  }

  const status = await getBrowserPreviewStatus(sessionId, previewName);

  if (!status) {
    setStatusIndicatorMessage(
      'warn',
      'Browser status is currently unavailable, so the dev browser state cannot be verified honestly.',
    );
    return;
  }

  const indicatorState = buildBrowserPreviewStatusIndicatorState(status);
  if (!indicatorState) {
    hideStatusIndicator();
    return;
  }

  setStatusIndicatorMessage(indicatorState.severity, indicatorState.message);
}
