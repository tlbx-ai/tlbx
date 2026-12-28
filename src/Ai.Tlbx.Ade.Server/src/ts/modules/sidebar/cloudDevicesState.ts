export type CloudLaunchAction = 'create' | 'attach' | 'teleport' | 'browse';

export interface SidebarCloudEnvironment {
  id: string;
  label: string;
  repoFullName?: string | null;
}

export interface SidebarCloudSession {
  id: string;
  providerId: string;
  externalId?: string | null;
  title: string;
  subtitle?: string | null;
  status: string;
  source: string;
  webUrl?: string | null;
  environmentId?: string | null;
  localSessionId?: string | null;
  updatedAtUtc: string;
}

export interface SidebarCloudDevice {
  id: string;
  name: string;
  providerLabel: string;
  badge: string;
  cliName: string;
  online: boolean;
  authMode: string;
  supportsCreate: boolean;
  supportsAttach: boolean;
  supportsTeleport: boolean;
  supportsBrowse: boolean;
  supportsLiveList: boolean;
  agentChatProfile?: string | null;
  discoveryNote?: string | null;
  environments?: SidebarCloudEnvironment[];
  sessions: SidebarCloudSession[];
}

export interface CloudDevicesApiResponse {
  enabled: boolean;
  devices: SidebarCloudDevice[];
  refreshedAtUtc: string;
}

export interface CloudSessionLaunchPayload {
  action: CloudLaunchAction;
  prompt?: string | null;
  externalId?: string | null;
  environmentId?: string | null;
  title?: string | null;
  workingDirectory?: string | null;
  shell?: string | null;
}

export interface CloudSessionLaunchResponse {
  providerId: string;
  action: string;
  launchCommand: string;
  topic: string;
  name: string;
  workingDirectory?: string | null;
  session: SidebarCloudSession;
}

const EXPANDED_STORAGE_KEY = 'tlbx.sidebar.expandedCloudDevices';
const ACTIVE_CLOUD_SESSION_STATUSES = new Set(['running', 'queued']);
const POLL_MS = 45_000;
const FAILURE_BACKOFF_MS = 60_000;

let cachedEnabled = true;
let cachedDevices: SidebarCloudDevice[] = [];
let lastDevicesSignature = '';
const expandedDevices = new Set<string>(loadExpandedDevices());
const autoExpandedDevices = new Set<string>();
let failureBackoffUntil = 0;
let pollTimer: number | null = null;
let visibilityHandler: (() => void) | null = null;
let initialized = false;
let initialRefreshTimer: number | null = null;
let refreshRevision = 0;
let onChangeCallback: (() => void) | null = null;

function loadExpandedDevices(): string[] {
  try {
    const raw = localStorage.getItem(EXPANDED_STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw) as unknown;
    return Array.isArray(parsed)
      ? parsed.filter((id): id is string => typeof id === 'string' && id.length > 0)
      : [];
  } catch {
    return [];
  }
}

function saveExpandedDevices(): void {
  try {
    localStorage.setItem(EXPANDED_STORAGE_KEY, JSON.stringify([...expandedDevices]));
  } catch {
    // Ignore storage errors.
  }
}

export function isCloudSessionActive(
  session: SidebarCloudSession,
  hasOpenLocalSession: (session: SidebarCloudSession) => boolean = () => false,
): boolean {
  if (hasOpenLocalSession(session)) return true;
  return ACTIVE_CLOUD_SESSION_STATUSES.has(session.status.trim().toLowerCase());
}

export function getActiveCloudSessions(
  device: SidebarCloudDevice,
  hasOpenLocalSession: (session: SidebarCloudSession) => boolean = () => false,
): SidebarCloudSession[] {
  return device.sessions.filter((session) => isCloudSessionActive(session, hasOpenLocalSession));
}

export function getSidebarCloudDevices(): readonly SidebarCloudDevice[] {
  return cachedEnabled ? cachedDevices : [];
}

export function getSidebarCloudDevice(deviceId: string): SidebarCloudDevice | undefined {
  return cachedDevices.find((device) => device.id === deviceId);
}

export function isSidebarCloudDeviceExpanded(deviceId: string): boolean {
  return expandedDevices.has(deviceId);
}

export function expandSidebarCloudDevice(deviceId: string): void {
  if (!deviceId || expandedDevices.has(deviceId)) return;
  expandedDevices.add(deviceId);
  saveExpandedDevices();
  onChangeCallback?.();
}

export function toggleSidebarCloudDevice(deviceId: string): void {
  if (!deviceId) return;
  const expanding = !expandedDevices.has(deviceId);
  if (expanding) {
    expandedDevices.add(deviceId);
  } else {
    expandedDevices.delete(deviceId);
  }
  saveExpandedDevices();
  onChangeCallback?.();
  if (expanding) {
    void refreshSidebarCloudDevices(true);
  }
}

function applyFetchedCloudDevices(data: CloudDevicesApiResponse): void {
  const nextDevices = Array.isArray(data.devices) ? data.devices : [];
  let expandedChanged = false;
  for (const device of nextDevices) {
    const hasActive = getActiveCloudSessions(device).length > 0;
    if (hasActive) {
      if (!autoExpandedDevices.has(device.id)) {
        autoExpandedDevices.add(device.id);
        if (!expandedDevices.has(device.id)) {
          expandedDevices.add(device.id);
          saveExpandedDevices();
          expandedChanged = true;
        }
      }
    } else {
      autoExpandedDevices.delete(device.id);
    }
  }
  const nextSignature = JSON.stringify({ enabled: data.enabled, devices: nextDevices });
  cachedEnabled = data.enabled;
  cachedDevices = nextDevices;
  if (expandedChanged || nextSignature !== lastDevicesSignature) {
    lastDevicesSignature = nextSignature;
    onChangeCallback?.();
  }
}

function handleForbiddenCloudDevices(): void {
  const changed = cachedEnabled || cachedDevices.length > 0;
  cachedEnabled = false;
  cachedDevices = [];
  lastDevicesSignature = '';
  if (changed) onChangeCallback?.();
}

export async function refreshSidebarCloudDevices(force = false): Promise<void> {
  if (
    typeof navigator !== 'undefined' &&
    typeof navigator.onLine === 'boolean' &&
    !navigator.onLine
  ) {
    return;
  }
  if (!force && Date.now() < failureBackoffUntil) return;
  const revision = ++refreshRevision;
  const query = force ? '?refresh=true' : '';
  try {
    const response = await fetch(`/api/cloud/devices${query}`, {
      cache: 'no-store',
      signal: AbortSignal.timeout(10_000),
    });
    if (revision !== refreshRevision) return;
    if (!response.ok) {
      if (response.status === 403) handleForbiddenCloudDevices();
      failureBackoffUntil = Date.now() + FAILURE_BACKOFF_MS;
      return;
    }
    failureBackoffUntil = 0;
    const data = (await response.json()) as CloudDevicesApiResponse;
    if (revision === refreshRevision) applyFetchedCloudDevices(data);
  } catch {
    if (revision === refreshRevision) {
      failureBackoffUntil = Date.now() + FAILURE_BACKOFF_MS;
    }
  }
}

export async function fetchOnlineCloudDevices(force = false): Promise<SidebarCloudDevice[]> {
  await refreshSidebarCloudDevices(force);
  return getSidebarCloudDevices().filter((device) => device.online && device.supportsCreate);
}

export function initSidebarCloudDevices(onChange: () => void): void {
  onChangeCallback = onChange;
  if (initialized) {
    void refreshSidebarCloudDevices();
    return;
  }
  initialized = true;
  const syncPollTimer = (): void => {
    if (typeof document !== 'undefined' && document.visibilityState === 'hidden') {
      if (pollTimer !== null) {
        window.clearInterval(pollTimer);
        pollTimer = null;
      }
      return;
    }
    if (pollTimer === null) {
      pollTimer = window.setInterval(() => {
        if (typeof document !== 'undefined' && document.visibilityState === 'hidden') return;
        void refreshSidebarCloudDevices();
      }, POLL_MS);
    }
  };
  if (typeof document !== 'undefined') {
    visibilityHandler = () => {
      syncPollTimer();
      if (document.visibilityState === 'visible') {
        void refreshSidebarCloudDevices();
      }
    };
    document.addEventListener('visibilitychange', visibilityHandler);
  }
  // Defer initial cloud device discovery briefly so cold-start session and
  // agent-history requests never queue behind 5-8s cloud CLI probes.
  if (typeof window !== 'undefined' && typeof window.setTimeout === 'function') {
    if (initialRefreshTimer !== null) window.clearTimeout(initialRefreshTimer);
    initialRefreshTimer = window.setTimeout(() => {
      initialRefreshTimer = null;
      if (typeof document !== 'undefined' && document.visibilityState === 'hidden') return;
      void refreshSidebarCloudDevices();
    }, 2000);
  } else {
    void refreshSidebarCloudDevices();
  }
  syncPollTimer();
}

export function resetSidebarCloudDevicesForTests(): void {
  if (
    initialRefreshTimer !== null &&
    typeof window !== 'undefined' &&
    typeof window.clearTimeout === 'function'
  ) {
    window.clearTimeout(initialRefreshTimer);
    initialRefreshTimer = null;
  }
  if (pollTimer !== null) {
    window.clearInterval(pollTimer);
    pollTimer = null;
  }
  if (visibilityHandler && typeof document !== 'undefined') {
    document.removeEventListener('visibilitychange', visibilityHandler);
    visibilityHandler = null;
  }
  initialized = false;
  cachedEnabled = true;
  cachedDevices = [];
  lastDevicesSignature = '';
  expandedDevices.clear();
  autoExpandedDevices.clear();
  failureBackoffUntil = 0;
  refreshRevision = 0;
  onChangeCallback = null;
}

export async function prepareCloudSessionLaunch(
  providerId: string,
  payload: CloudSessionLaunchPayload,
): Promise<CloudSessionLaunchResponse> {
  const response = await fetch(
    `/api/cloud/devices/${encodeURIComponent(providerId)}/prepare-launch`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
      cache: 'no-store',
    },
  );
  if (!response.ok) {
    let detail = `HTTP ${String(response.status)}`;
    try {
      const parsed = (await response.json()) as { error?: string; detail?: string };
      if (typeof parsed.error === 'string' && parsed.error.trim()) detail = parsed.error.trim();
      else if (typeof parsed.detail === 'string' && parsed.detail.trim()) {
        detail = parsed.detail.trim();
      }
    } catch {
      // Fall back to HTTP status text.
    }
    throw new Error(detail);
  }
  return (await response.json()) as CloudSessionLaunchResponse;
}

export async function linkLocalSessionToCloudSession(
  cloudSessionId: string,
  localSessionId: string,
): Promise<void> {
  try {
    await fetch(`/api/cloud/sessions/${encodeURIComponent(cloudSessionId)}/link-local`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ localSessionId }),
      cache: 'no-store',
    });
  } catch {
    // Linking is best-effort metadata; keep the launched session uninterrupted.
  }
}

export async function removeTrackedCloudSession(cloudSessionId: string): Promise<boolean> {
  const response = await fetch(`/api/cloud/sessions/${encodeURIComponent(cloudSessionId)}`, {
    method: 'DELETE',
    cache: 'no-store',
  });
  if (!response.ok && response.status !== 404) return false;
  await refreshSidebarCloudDevices(true);
  return true;
}
