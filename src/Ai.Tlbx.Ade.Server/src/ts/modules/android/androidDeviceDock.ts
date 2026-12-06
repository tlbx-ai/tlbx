/**
 * Android Device Side-by-Side Dock
 *
 * Opens side-by-side next to the active Agent/Terminal view (like Browser),
 * manages per-session one-time ADB device approval, live screenshot watching,
 * interactive click-to-tap, hardware keys, text input, and short screen recordings.
 */

import { $activeSessionId } from '../../stores';
import { t } from '../i18n';
import { setActionButtonActive, setDeviceClickHandler } from '../sessionTabs';
import { autoResizeAllTerminalsImmediate } from '../terminal/scaling';
import { adjustInnerDockPositions, updateAllDockMargins } from '../web/webDock';
import { createLogger } from '../logging';

const log = createLogger('androidDeviceDock');

const DOCK_WIDTH_KEY = 'mt-android-device-dock-width';
const DOCK_MIN_WIDTH = 280;
const DOCK_DEFAULT_WIDTH = 380;
const POLL_INTERVAL_MS = 1800;

interface AndroidDeviceInfo {
  serial: string;
  state: string;
  model: string;
  device?: string | null;
  isEmulator: boolean;
  approvedForSession: boolean;
}

interface AndroidDevicesResponse {
  available: boolean;
  endpoint: string;
  error?: string | null;
  devices: AndroidDeviceInfo[];
}

interface AndroidScreenshotInfo {
  serial: string;
  width: number;
  height: number;
  revision: number;
  artifactUrl: string;
}

interface AndroidScreenrecordResponse {
  serial: string;
  durationSeconds: number;
  bytes: number;
  artifactId: string;
  artifactUrl: string;
}

let isOpen = false;
let autoRefresh = true;
let selectedSerial: string | null = null;
let devices: AndroidDeviceInfo[] = [];
let lastRevision = -1;
let pollTimer: ReturnType<typeof globalThis.setInterval> | null = null;
let busy = false;
let initialized = false;

function getEl(id: string): HTMLElement | null {
  return document.getElementById(id);
}

function getInputEl(id: string): HTMLInputElement | null {
  return document.getElementById(id) as HTMLInputElement | null;
}

function getSelectEl(id: string): HTMLSelectElement | null {
  return document.getElementById(id) as HTMLSelectElement | null;
}

function getButtonEl(id: string): HTMLButtonElement | null {
  return document.getElementById(id) as HTMLButtonElement | null;
}

function getImageEl(id: string): HTMLImageElement | null {
  return document.getElementById(id) as HTMLImageElement | null;
}

function getAnchorEl(id: string): HTMLAnchorElement | null {
  return document.getElementById(id) as HTMLAnchorElement | null;
}

function getSelectedDevice(): AndroidDeviceInfo | null {
  if (!selectedSerial) return null;
  return devices.find((d) => d.serial === selectedSerial) ?? null;
}

function setStatusMessage(message: string, isError = false): void {
  const statusEl = getEl('android-device-status');
  if (!statusEl) return;
  statusEl.textContent = message;
  statusEl.classList.toggle('is-error', isError);
  statusEl.classList.toggle('hidden', !message);
}

function renderDeviceSelect(): void {
  const select = getSelectEl('android-device-select');
  if (!select) return;

  select.innerHTML = '';
  if (devices.length === 0) {
    const opt = document.createElement('option');
    opt.value = '';
    opt.textContent = t('androidDevice.noDevices');
    select.appendChild(opt);
    selectedSerial = null;
    updateApprovalButton();
    return;
  }

  if (!selectedSerial || !devices.some((d) => d.serial === selectedSerial)) {
    const firstOnline = devices.find((d) => d.state === 'device') ?? devices[0];
    selectedSerial = firstOnline?.serial ?? null;
  }

  for (const device of devices) {
    const opt = document.createElement('option');
    opt.value = device.serial;
    const tag = device.isEmulator ? 'Emulator' : device.state;
    const check = device.approvedForSession ? ' ✓' : '';
    opt.textContent = `${device.model} (${device.serial} · ${tag})${check}`;
    opt.selected = device.serial === selectedSerial;
    select.appendChild(opt);
  }

  updateApprovalButton();
}

function updateApprovalButton(): void {
  const btn = getButtonEl('android-device-approve-btn');
  if (!btn) return;
  const dev = getSelectedDevice();
  const sessionId = $activeSessionId.get();
  if (!dev || !sessionId) {
    btn.disabled = true;
    btn.classList.remove('is-approved');
    btn.textContent = t('androidDevice.approve');
    return;
  }

  btn.disabled = dev.state !== 'device';
  btn.classList.toggle('is-approved', dev.approvedForSession);
  btn.textContent = dev.approvedForSession
    ? t('androidDevice.approved')
    : t('androidDevice.approve');
  btn.title = dev.approvedForSession ? t('androidDevice.revoke') : t('androidDevice.approve');
}

async function refreshDevices(captureIfOnline = false): Promise<void> {
  const sessionId = $activeSessionId.get();
  const query = sessionId ? `?sessionId=${encodeURIComponent(sessionId)}` : '';
  try {
    const res = await fetch(`/api/android/devices${query}`, { credentials: 'same-origin' });
    if (!res.ok) {
      setStatusMessage(`HTTP ${res.status}`, true);
      return;
    }
    const data = (await res.json()) as AndroidDevicesResponse;
    devices = data.devices;
    renderDeviceSelect();

    if (!data.available) {
      setStatusMessage(data.error ?? `ADB unavailable (${data.endpoint})`, true);
      return;
    }
    if (devices.length === 0) {
      setStatusMessage(t('androidDevice.noDevices'), false);
      return;
    }

    const active = getSelectedDevice();
    if (active && active.state !== 'device') {
      setStatusMessage(`${active.serial}: ${active.state}`, true);
      return;
    }
    setStatusMessage('', false);
    if (captureIfOnline && active) {
      await captureFreshScreenshot();
    }
  } catch (error) {
    log.warn(() => `Failed to list Android devices: ${String(error)}`);
    setStatusMessage(String(error), true);
  }
}

async function toggleSessionApproval(): Promise<void> {
  const sessionId = $activeSessionId.get();
  const dev = getSelectedDevice();
  if (!sessionId || !dev) return;

  const nextApproved = !dev.approvedForSession;
  try {
    const res = await fetch(`/api/android/sessions/${encodeURIComponent(sessionId)}/approve`, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ serial: dev.serial, approved: nextApproved }),
    });
    if (!res.ok) {
      setStatusMessage(`Approval failed (${res.status})`, true);
      return;
    }
    dev.approvedForSession = nextApproved;
    renderDeviceSelect();
    if (nextApproved) {
      await captureFreshScreenshot();
    }
  } catch (error) {
    setStatusMessage(String(error), true);
  }
}

function updateScreenImage(serial: string, revision: number, width: number, height: number): void {
  const img = getImageEl('android-device-screen');
  const empty = getEl('android-device-empty');
  const dims = getEl('android-device-dims');
  if (!img) return;

  lastRevision = revision;
  img.src = `/api/android/devices/${encodeURIComponent(serial)}/screenshot.png?rev=${revision}&t=${Date.now()}`;
  img.classList.remove('hidden');
  empty?.classList.add('hidden');
  if (dims && width > 0 && height > 0) {
    dims.textContent = `${width}×${height}`;
  }
}

async function captureFreshScreenshot(): Promise<void> {
  const dev = getSelectedDevice();
  if (!dev || dev.state !== 'device' || busy) return;
  busy = true;
  try {
    const sessionId = $activeSessionId.get();
    const params = new URLSearchParams({ serial: dev.serial });
    if (sessionId) params.set('sessionId', sessionId);
    const res = await fetch(`/api/android/screenshot?${params.toString()}`, {
      method: 'POST',
      credentials: 'same-origin',
    });
    if (!res.ok) {
      const errBody = await res.text();
      setStatusMessage(errBody || `Screenshot failed (${res.status})`, true);
      return;
    }
    const info = (await res.json()) as AndroidScreenshotInfo;
    setStatusMessage('', false);
    updateScreenImage(dev.serial, info.revision, info.width, info.height);
  } catch (error) {
    setStatusMessage(String(error), true);
  } finally {
    busy = false;
  }
}

async function pollLiveUpdates(): Promise<void> {
  if (!isOpen || !autoRefresh || busy) return;
  const dev = getSelectedDevice();
  if (!dev || dev.state !== 'device') return;
  try {
    const infoRes = await fetch(
      `/api/android/devices/${encodeURIComponent(dev.serial)}/screenshot-info`,
      { credentials: 'same-origin' },
    );
    if (infoRes.ok) {
      const info = (await infoRes.json()) as AndroidScreenshotInfo;
      if (info.revision !== lastRevision) {
        updateScreenImage(dev.serial, info.revision, info.width, info.height);
        return;
      }
    }
    await captureFreshScreenshot();
  } catch {
    // ignore transient poll failures
  }
}

async function sendBatchSteps(steps: Array<Record<string, unknown>>): Promise<void> {
  const dev = getSelectedDevice();
  if (!dev || dev.state !== 'device' || busy) return;
  busy = true;
  try {
    const sessionId = $activeSessionId.get();
    const res = await fetch('/api/android/batch', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        sessionId,
        serial: dev.serial,
        steps,
        captureScreenshot: true,
        captureUiTree: false,
      }),
    });
    if (!res.ok) {
      const errText = await res.text();
      setStatusMessage(errText || `Action failed (${res.status})`, true);
      return;
    }
    const result = (await res.json()) as {
      screenshot?: AndroidScreenshotInfo | null;
      error?: string | null;
    };
    if (result.error) {
      setStatusMessage(result.error, true);
    } else {
      setStatusMessage('', false);
    }
    if (result.screenshot) {
      updateScreenImage(
        dev.serial,
        result.screenshot.revision,
        result.screenshot.width,
        result.screenshot.height,
      );
    }
  } catch (error) {
    setStatusMessage(String(error), true);
  } finally {
    busy = false;
  }
}

async function recordClip(): Promise<void> {
  const dev = getSelectedDevice();
  const btn = getButtonEl('android-device-record-btn');
  const link = getAnchorEl('android-device-recording-link');
  if (!dev || dev.state !== 'device' || busy) return;
  busy = true;
  if (btn) {
    btn.disabled = true;
    btn.textContent = t('androidDevice.recording');
  }
  try {
    const sessionId = $activeSessionId.get();
    const res = await fetch('/api/android/screenrecord', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ sessionId, serial: dev.serial, durationSeconds: 5 }),
    });
    if (!res.ok) {
      setStatusMessage(await res.text(), true);
      return;
    }
    const rec = (await res.json()) as AndroidScreenrecordResponse;
    if (link) {
      link.href = rec.artifactUrl;
      link.download = rec.artifactId;
      link.textContent = `MP4 (${Math.round(rec.bytes / 1024)} KB)`;
      link.classList.remove('hidden');
    }
    setStatusMessage('', false);
  } catch (error) {
    setStatusMessage(String(error), true);
  } finally {
    busy = false;
    if (btn) {
      btn.disabled = false;
      btn.textContent = t('androidDevice.record');
    }
  }
}

function handleScreenClick(event: MouseEvent): void {
  const img = getImageEl('android-device-screen');
  if (!img || !img.naturalWidth || !img.naturalHeight) return;
  const rect = img.getBoundingClientRect();
  if (rect.width <= 0 || rect.height <= 0) return;

  const relX = (event.clientX - rect.left) / rect.width;
  const relY = (event.clientY - rect.top) / rect.height;
  const x = Math.round(Math.max(0, Math.min(1, relX)) * img.naturalWidth);
  const y = Math.round(Math.max(0, Math.min(1, relY)) * img.naturalHeight);
  void sendBatchSteps([{ action: 'tap', x, y, delayMs: 250 }]);
}

function startPolling(): void {
  stopPolling();
  pollTimer = globalThis.setInterval(() => {
    void pollLiveUpdates();
  }, POLL_INTERVAL_MS);
}

function stopPolling(): void {
  if (pollTimer !== null) {
    globalThis.clearInterval(pollTimer);
    pollTimer = null;
  }
}

function initResizeGrip(dock: HTMLElement): void {
  const grip = dock.querySelector<HTMLElement>('.android-device-dock-resize-grip');
  if (!grip) return;

  grip.addEventListener('pointerdown', (startEvent) => {
    startEvent.preventDefault();
    const startX = startEvent.clientX;
    const startWidth = dock.offsetWidth;

    const onMove = (moveEvent: PointerEvent): void => {
      const delta = startX - moveEvent.clientX;
      const maxWidth = Math.max(DOCK_MIN_WIDTH, Math.floor(window.innerWidth * 0.7));
      const nextWidth = Math.max(DOCK_MIN_WIDTH, Math.min(maxWidth, startWidth + delta));
      dock.style.width = `${nextWidth}px`;
      adjustInnerDockPositions();
      updateAllDockMargins();
      autoResizeAllTerminalsImmediate();
    };

    const onUp = (): void => {
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
      try {
        localStorage.setItem(DOCK_WIDTH_KEY, String(dock.offsetWidth));
      } catch {
        // ignore storage failures
      }
    };

    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp);
  });
}

export function openAndroidDeviceDock(): void {
  const dock = getEl('android-device-dock');
  if (!dock) return;

  isOpen = true;
  const savedWidth = Number.parseInt(localStorage.getItem(DOCK_WIDTH_KEY) ?? '', 10);
  dock.style.width = `${Number.isFinite(savedWidth) && savedWidth >= DOCK_MIN_WIDTH ? savedWidth : DOCK_DEFAULT_WIDTH}px`;
  dock.classList.remove('hidden');
  setActionButtonActive('device', true);
  adjustInnerDockPositions();
  updateAllDockMargins();
  autoResizeAllTerminalsImmediate();

  void refreshDevices(true);
  if (autoRefresh) startPolling();
}

export function closeAndroidDeviceDock(): void {
  const dock = getEl('android-device-dock');
  isOpen = false;
  stopPolling();
  dock?.classList.add('hidden');
  setActionButtonActive('device', false);
  adjustInnerDockPositions();
  updateAllDockMargins();
  autoResizeAllTerminalsImmediate();
}

export function toggleAndroidDeviceDock(): void {
  if (isOpen) {
    closeAndroidDeviceDock();
  } else {
    openAndroidDeviceDock();
  }
}

function bindNavigationControls(): void {
  getButtonEl('android-device-back-btn')?.addEventListener('click', () => {
    void sendBatchSteps([{ action: 'key', key: 'BACK', delayMs: 250 }]);
  });
  getButtonEl('android-device-home-btn')?.addEventListener('click', () => {
    void sendBatchSteps([{ action: 'key', key: 'HOME', delayMs: 250 }]);
  });
  getButtonEl('android-device-recents-btn')?.addEventListener('click', () => {
    void sendBatchSteps([{ action: 'key', key: 'RECENTS', delayMs: 250 }]);
  });
  getButtonEl('android-device-shot-btn')?.addEventListener('click', () => {
    void captureFreshScreenshot();
  });
  getButtonEl('android-device-record-btn')?.addEventListener('click', () => {
    void recordClip();
  });
}

function bindTextInputControls(): void {
  const textInput = getInputEl('android-device-text-input');
  const sendTextAction = (): void => {
    const value = textInput?.value ?? '';
    if (!value) return;
    if (textInput) textInput.value = '';
    void sendBatchSteps([
      { action: 'text', text: value, delayMs: 150 },
      { action: 'key', key: 'ENTER', delayMs: 250 },
    ]);
  };
  getButtonEl('android-device-text-send')?.addEventListener('click', sendTextAction);
  textInput?.addEventListener('keydown', (event) => {
    if (event.key === 'Enter') {
      event.preventDefault();
      sendTextAction();
    }
  });
}

export function initAndroidDeviceDock(): void {
  if (initialized) return;
  initialized = true;

  setDeviceClickHandler(() => {
    toggleAndroidDeviceDock();
  });

  const dock = getEl('android-device-dock');
  if (!dock) return;

  initResizeGrip(dock);

  getButtonEl('android-device-close')?.addEventListener('click', () => {
    closeAndroidDeviceDock();
  });
  getButtonEl('android-device-refresh')?.addEventListener('click', () => {
    void refreshDevices(true);
  });
  getSelectEl('android-device-select')?.addEventListener('change', (event) => {
    selectedSerial = (event.target as HTMLSelectElement).value || null;
    lastRevision = -1;
    updateApprovalButton();
    void captureFreshScreenshot();
  });
  getButtonEl('android-device-approve-btn')?.addEventListener('click', () => {
    void toggleSessionApproval();
  });
  getButtonEl('android-device-auto-btn')?.addEventListener('click', (event) => {
    autoRefresh = !autoRefresh;
    const btn = event.currentTarget as HTMLButtonElement;
    btn.classList.toggle('active', autoRefresh);
    btn.setAttribute('aria-pressed', autoRefresh ? 'true' : 'false');
    if (autoRefresh && isOpen) startPolling();
    else stopPolling();
  });
  getImageEl('android-device-screen')?.addEventListener('click', handleScreenClick);
  bindNavigationControls();
  bindTextInputControls();

  $activeSessionId.subscribe(() => {
    if (isOpen) {
      void refreshDevices(false);
    }
  });
}
