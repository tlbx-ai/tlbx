/**
 * Mobile Device Side-by-Side Dock (Android ADB + macOS iOS Simulator/iPhone)
 *
 * Opens side-by-side next to the active Agent/Terminal view (like Browser),
 * manages session-scoped device selection, high-framerate live video streaming
 * (H.264 WebCodecs / JPEG and PNG frames), mouse click-to-tap and drag-to-swipe,
 * hardware keys, text input, and short screen recordings.
 */

import { $activeSessionId, $sessions } from '../../stores';
import { reconcileKeyedChildren } from '../../utils/domReconcile';
import { t } from '../i18n';
import { setActionButtonActive, setDeviceClickHandler } from '../sessionTabs';
import { autoResizeAllTerminalsImmediate } from '../terminal/scaling';
import { adjustInnerDockPositions, updateAllDockMargins } from '../web/webDock';
import { createLogger } from '../logging';
import { DeviceKeyboard } from './deviceKeyboard';
import {
  DeviceVideoStream,
  isPhysicalIphone,
  mapDevicePoint,
  type DeviceControlState,
  type SimulatorPose,
} from './deviceVideoStream';

const log = createLogger('androidDeviceDock');

const DOCK_MIN_WIDTH = 280;
const DOCK_DEFAULT_WIDTH = 380;
const SWIPE_THRESHOLD_PX = 12;

interface AndroidDeviceInfo {
  serial: string;
  state: string;
  model: string;
  device?: string | null;
  platform?: string;
  supportsTouchControl?: boolean;
  supportsHinge?: boolean;
  hasCoverDisplay?: boolean;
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

interface DeviceBatchResult {
  screenshot?: AndroidScreenshotInfo | null;
  results?: { pose?: SimulatorPose }[];
  error?: string | null;
}

interface AndroidScreenrecordResponse {
  serial: string;
  durationSeconds: number;
  bytes: number;
  artifactId: string;
  artifactUrl: string;
}

interface PointerStartState {
  pointerId: number;
  clientX: number;
  clientY: number;
  deviceX: number;
  deviceY: number;
  startedAt: number;
}

interface DeviceDockState {
  open: boolean;
  serial: string | null;
  phone: AndroidDeviceInfo | null;
  controls: boolean;
  width: string;
}

const sessionDocks = new Map<string, DeviceDockState>();
let owner: string | null = null;
let requests = new AbortController();
let listRevision = 0;
let isOpen = false;
let controlsPopoverOpen = false;
let posePopoverOpen = false;
let displayedPose: SimulatorPose | undefined;
let selectedSerial: string | null = null;
let devices: AndroidDeviceInfo[] = [];
let busy = false;
let initialized = false;
let videoStream: DeviceVideoStream | null = null;
let iphoneControl: DeviceControlState | undefined;
let canRequestVideo = false;
let videoDismissed = false;
let offlineRetry: number | undefined;
let offlineDelay = 500;
let keyboard: DeviceKeyboard | undefined;
let fallbackQueue = Promise.resolve();
let pointerStart: PointerStartState | null = null;
let lastWheelSwipeAt = 0;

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

function getCanvasEl(id: string): HTMLCanvasElement | null {
  return document.getElementById(id) as HTMLCanvasElement | null;
}

function getAnchorEl(id: string): HTMLAnchorElement | null {
  return document.getElementById(id) as HTMLAnchorElement | null;
}

function getSelectedDevice(): AndroidDeviceInfo | null {
  if (!selectedSerial) return null;
  return devices.find((d) => d.serial === selectedSerial) ?? null;
}

function approvedPhone(): AndroidDeviceInfo | null {
  const dev = getSelectedDevice();
  return dev?.state === 'device' && dev.approvedForSession && isPhysicalIphone(dev.serial)
    ? dev
    : null;
}

function setStatusMessage(message: string, isError = false): void {
  const statusEl = getEl('android-device-status');
  if (!statusEl) return;
  statusEl.textContent = message;
  statusEl.classList.toggle('is-error', isError);
  statusEl.classList.toggle('hidden', !message);
}

function updateStreamStatus(): void {
  const pending = videoStream?.isReady() ? '' : t('appServerControl.status.connecting');
  setStatusMessage(iphoneControl?.message || pending);
}

function setStreamBadge(label: string): void {
  const badge = getEl('android-device-stream-badge');
  if (!badge) return;
  const dev = getSelectedDevice();
  const viewOnly = dev && !canControl(dev) && videoStream?.isReady();
  badge.textContent = label && viewOnly ? `${t('androidDevice.viewOnly')} · ${label}` : label;
  badge.classList.toggle('hidden', !label);
}

function setDimensionsLabel(width: number, height: number): void {
  const dims = getEl('android-device-dims');
  if (dims && width > 0 && height > 0) {
    dims.textContent = `${width}×${height}`;
    getButtonEl('android-device-portrait')?.setAttribute('aria-pressed', String(height > width));
    getButtonEl('android-device-landscape')?.setAttribute('aria-pressed', String(width > height));
  }
}

function ensureVideoStream(): DeviceVideoStream | null {
  if (videoStream) return videoStream;
  const canvas = getCanvasEl('android-device-canvas');
  if (!canvas) return null;

  videoStream = new DeviceVideoStream({
    canvas,
    onFirstFrame: () => {
      offlineDelay = 500;
      canvas.classList.remove('hidden');
      getImageEl('android-device-screen')?.classList.add('hidden');
      getEl('android-device-empty')?.classList.add('hidden');
      if (isPhysicalIphone(selectedSerial)) renderDeviceSelect();
      updateStreamStatus();
    },
    onInterrupted: (reconnecting) => {
      keyboard?.reset();
      pointerStart = null;
      if (reconnecting) {
        iphoneControl = undefined;
        canRequestVideo = false;
        const label = t('agentSession.reconnecting');
        setStreamBadge(label);
        setStatusMessage(label);
      }
      if (reconnecting) canvas.classList.add('hidden');
      updateControls(getSelectedDevice());
    },
    onControl: (state) => {
      if (!isPhysicalIphone(selectedSerial)) return;
      iphoneControl = state;
      updateStreamStatus();
      renderDeviceSelect();
    },
    onVideoPermission: (requestable) => {
      if (!isPhysicalIphone(selectedSerial)) return;
      canRequestVideo = requestable && !videoDismissed;
      updateIphonePanel(getSelectedDevice());
    },
    onDimensions: (w, h) => {
      pointerStart = null;
      setDimensionsLabel(w, h);
      // Device Hub can also change the display outside tlbx.
      if (posePopoverOpen && (displayedPose?.width !== w || displayedPose.height !== h)) {
        void requestPose();
      }
    },
    onPose: (pose) => {
      if (posePopoverOpen && getSelectedDevice()?.supportsHinge) renderPose(pose);
    },
    onBadge: (label) => {
      setStreamBadge(label);
    },
    onError: (message) => {
      setStatusMessage(message, true);
    },
  });
  return videoStream;
}

function syncLiveStream(): void {
  const stream = ensureVideoStream();
  if (!stream) return;

  const dev = getSelectedDevice();
  if (!isOpen || !dev || dev.state !== 'device') {
    stream.stop();
    return;
  }
  // Android screenrecord keeps its initial canvas across a display handoff.
  // Full frames track both the active display and its touch coordinate space.
  if (owner) stream.start(dev.serial, owner, dev.platform === 'android' && !!dev.supportsHinge);
}

function formatDeviceLabel(device: AndroidDeviceInfo, allDevices: AndroidDeviceInfo[]): string {
  const baseName = (device.model || device.device || device.serial).trim();
  const duplicateModel = allDevices.some(
    (other) =>
      other.serial !== device.serial &&
      (other.model || other.device || other.serial).trim().toLowerCase() === baseName.toLowerCase(),
  );
  const parts: string[] = [baseName];
  if (duplicateModel) {
    const shortSerial =
      device.serial.length > 10
        ? `${device.serial.replace(/^ios-(sim|dev):/, '').slice(0, 8)}…`
        : device.serial;
    parts.push(`(${shortSerial})`);
  }
  if (device.platform === 'ios') {
    parts.push(device.isEmulator ? '· Simulator' : '· iPhone');
    if (device.state !== 'device') parts.push(`· ${device.state}`);
    else if (device.serial === selectedSerial ? !canControl(device) : !device.supportsTouchControl)
      parts.push(`· ${t('androidDevice.viewOnly')}`);
  } else if (device.isEmulator) {
    parts.push('· Emulator');
  } else if (device.state !== 'device') {
    parts.push(`· ${device.state}`);
  }
  return parts.join(' ');
}

function renderDeviceSelect(): void {
  const select = getSelectEl('android-device-select');
  if (!select) return;

  if (devices.length === 0) {
    const opt = document.createElement('option');
    opt.value = '';
    opt.textContent = t('androidDevice.noDevices');
    select.replaceChildren(opt);
    select.title = '';
    selectedSerial = null;
    updateControls(getSelectedDevice());
    return;
  }

  if (!selectedSerial || !devices.some((d) => d.serial === selectedSerial)) {
    const firstOnline = devices.find((d) => d.state === 'device') ?? devices[0];
    selectedSerial = firstOnline?.serial ?? null;
  }

  reconcileKeyedChildren<AndroidDeviceInfo, HTMLOptionElement>(select, devices, {
    key: (device) => device.serial,
    create: () => document.createElement('option'),
    patch: (option, device) => {
      option.value = device.serial;
      option.textContent = formatDeviceLabel(device, devices);
    },
  });
  select.value = selectedSerial ?? '';

  const active = getSelectedDevice();
  select.title = active
    ? `${active.model || active.serial} · ${active.serial} (${active.state})`
    : '';
  updateControls(getSelectedDevice());
}

function setControlsPopoverOpen(open: boolean): void {
  if (open) setPosePopoverOpen(false);
  controlsPopoverOpen = open;
  const popover = getEl('android-device-controls-popover');
  const toggleBtn = getButtonEl('android-device-controls-toggle');
  popover?.classList.toggle('hidden', !open);
  toggleBtn?.classList.toggle('active', open);
  toggleBtn?.setAttribute('aria-expanded', open ? 'true' : 'false');
}

function setPosePopoverOpen(open: boolean): void {
  if (open) setControlsPopoverOpen(false);
  posePopoverOpen = open;
  getEl('android-device-pose')?.classList.toggle('hidden', !open);
  const button = getButtonEl('android-device-pose-toggle');
  button?.classList.toggle('active', open);
  button?.setAttribute('aria-expanded', String(open));
  if (open) void requestPose();
}

function showAngle(angle?: number): void {
  const output = getEl('android-device-angle-value');
  if (output) output.textContent = angle === undefined ? '—' : `${Math.round(angle * 10) / 10}°`;
}

function renderPosePresets(pose?: SimulatorPose): void {
  const hint = getEl('android-device-split-hint');
  if (hint) {
    hint.hidden =
      getSelectedDevice()?.platform !== 'ios' ||
      !pose ||
      pose.display !== 'inner' ||
      pose.width <= pose.height;
  }
  getEl('android-device-pose')
    ?.querySelectorAll<HTMLButtonElement>('[data-preset]')
    .forEach((button) => {
      if (pose?.preset)
        button.setAttribute('aria-pressed', String(button.dataset.preset === pose.preset));
      else button.removeAttribute('aria-pressed');
    });
}

function renderPose(pose?: SimulatorPose): void {
  displayedPose = pose;
  renderPosePresets(pose);
  const slider = getInputEl('android-device-angle');
  const rotation = getSelectEl('android-device-rotation');
  const display = getEl('android-device-display');
  if (display) {
    display.textContent = pose
      ? t(pose.display === 'inner' ? 'androidDevice.inner' : 'androidDevice.outer')
      : '';
  }
  showAngle(pose?.angle);
  if (slider && pose?.angle !== undefined) slider.value = String(Math.round(pose.angle));
  if (rotation) rotation.value = pose?.orientation ?? '';
}

async function waitForDisplay(pose: SimulatorPose, signal: AbortSignal): Promise<void> {
  const canvas = getCanvasEl('android-device-canvas');
  if (!canvas || !videoStream?.isActive()) return;
  const ready = (): boolean => canvas.width === pose.width && canvas.height === pose.height;
  if (ready()) return;
  // The HTTP response can beat the screen stream. Keep input paused until
  // the new canvas is painted, with a bound in case the socket disconnects.
  await new Promise<void>((resolve) => {
    const observer = new MutationObserver(() => {
      if (ready()) finish();
    });
    const timer = window.setTimeout(finish, 2500);
    function finish(): void {
      observer.disconnect();
      window.clearTimeout(timer);
      signal.removeEventListener('abort', finish);
      resolve();
    }
    signal.addEventListener('abort', finish, { once: true });
    observer.observe(canvas, { attributeFilter: ['width', 'height'] });
  });
}

async function sendPose(
  dev: AndroidDeviceInfo,
  change: Partial<SimulatorPose> | undefined,
  signal: AbortSignal,
): Promise<SimulatorPose | undefined> {
  const result = await sendBatchSteps([{ action: 'pose', ...change }], !!change);
  const pose = result?.results?.[0]?.pose;
  if (change && dev.platform === 'android' && pose && !signal.aborted) {
    await waitForDisplay(pose, signal);
  }
  return pose;
}

async function requestPose(change?: Partial<SimulatorPose>): Promise<void> {
  const dev = getSelectedDevice();
  const panel = getEl('android-device-pose') as HTMLFieldSetElement | null;
  if (!dev?.supportsHinge || dev.state !== 'device' || !panel || panel.disabled) return;
  const { signal } = requests;
  panel.disabled = true;
  if (change) {
    pointerStart = null;
    panel.setAttribute('aria-busy', 'true');
  }
  if (!change) renderPose();
  const previous = displayedPose;
  try {
    const pose = await sendPose(dev, change, signal);
    if (signal.aborted || selectedSerial !== dev.serial) return;
    // Keep a newer measured result delivered on the live stream during the request.
    if (displayedPose === previous) renderPose(pose);
  } finally {
    if (!signal.aborted) {
      panel.disabled = false;
      panel.removeAttribute('aria-busy');
    }
  }
}

function bindPoseControls(): void {
  getButtonEl('android-device-pose-toggle')?.addEventListener('click', () => {
    setPosePopoverOpen(!posePopoverOpen);
  });
  getButtonEl('android-device-pose-read')?.addEventListener('click', () => void requestPose());
  getEl('android-device-pose')
    ?.querySelectorAll<HTMLButtonElement>('[data-preset]')
    .forEach((button) => {
      button.addEventListener('click', () => {
        if (button.dataset.preset) void requestPose({ preset: button.dataset.preset });
      });
    });
  const slider = getInputEl('android-device-angle');
  slider?.addEventListener('input', () => {
    showAngle(slider.valueAsNumber);
  });
  slider?.addEventListener('change', () => void requestPose({ angle: slider.valueAsNumber }));
  const rotation = getSelectEl('android-device-rotation');
  rotation?.addEventListener('change', () => void requestPose({ orientation: rotation.value }));
}

function isShutdownIosSimulator(dev: AndroidDeviceInfo): boolean {
  return dev.platform === 'ios' && dev.isEmulator && dev.state === 'shutdown';
}

function canControl(dev: AndroidDeviceInfo | null): boolean {
  if (dev?.state !== 'device') return false;
  if (!isPhysicalIphone(dev.serial)) return dev.supportsTouchControl !== false;
  return (
    dev.serial === selectedSerial &&
    dev.approvedForSession &&
    iphoneControl?.supported === true &&
    videoStream?.isReady() === true
  );
}

function updateIphonePanel(dev: AndroidDeviceInfo | null): void {
  const phone = dev?.state === 'device' && isPhysicalIphone(dev.serial);
  getEl('android-device-dock')?.classList.toggle('iphone-stream', phone);
  const connected = phone && videoStream?.isActive();
  const approve = getButtonEl('iphone-approve');
  const permission = getEl('iphone-video-permission');
  const panel = getEl('iphone-access');
  if (!approve || !permission || !panel) return;
  approve.hidden = !connected || dev.approvedForSession;
  permission.hidden = !connected || !dev.approvedForSession || !canRequestVideo;
  panel.hidden = approve.hidden && permission.hidden;
}

function showDeviceControl(suffix: string, visible: boolean): void {
  getEl(`android-device-${suffix}`)?.classList.toggle('hidden', !visible);
}

function updateRotationControls(dev: AndroidDeviceInfo | null): void {
  const simulator = !!dev?.isEmulator && canControl(dev);
  const ios = dev?.platform === 'ios';
  const foldable = simulator && !!dev.supportsHinge;
  showDeviceControl('pose-toggle', foldable);
  showDeviceControl('angle-row', ios);
  showDeviceControl('pose-auto', !ios);
  showDeviceControl('pose-closed', dev?.hasCoverDisplay !== false);
  if (!foldable) setPosePopoverOpen(false);
  showDeviceControl('portrait', ios && simulator && !foldable);
  showDeviceControl('landscape', ios && simulator && !foldable);
}

function updateControls(dev: AndroidDeviceInfo | null): void {
  const ios = dev?.platform === 'ios';
  const online = dev?.state === 'device';
  const input = canControl(dev);
  if (!input) {
    keyboard?.reset();
    pointerStart = null;
  }
  updateIphonePanel(dev);
  const simulator = ios && dev.isEmulator;
  showDeviceControl('back-btn', !ios && input);
  showDeviceControl('recents-btn', !ios && input);
  showDeviceControl('home-btn', input);
  showDeviceControl('text-row', input);
  showDeviceControl('shot-btn', online);
  showDeviceControl('record-btn', online && (!ios || simulator));
  showDeviceControl('shutdown-btn', online && simulator);
  showDeviceControl('boot-btn', !!dev && isShutdownIosSimulator(dev));
  updateRotationControls(dev);
  getEl('android-device-dock')?.classList.toggle('view-only', !input);
}

let displayedSerial: string | null = null;

function clearDevicePreview(): void {
  iphoneControl = undefined;
  canRequestVideo = false;
  updateIphonePanel(null);
  setPosePopoverOpen(false);
  const pose = getEl('android-device-pose') as HTMLFieldSetElement | null;
  if (pose) {
    pose.disabled = false;
    pose.removeAttribute('aria-busy');
  }
  keyboard?.reset();
  fallbackQueue = Promise.resolve();
  pointerStart = null;
  getEl('android-device-canvas')?.classList.add('hidden');
  getEl('android-device-screen')?.classList.add('hidden');
  getEl('android-device-recording-link')?.classList.add('hidden');
  const dims = getEl('android-device-dims');
  if (dims) dims.textContent = '';
  for (const mode of ['portrait', 'landscape']) {
    getButtonEl(`android-device-${mode}`)?.removeAttribute('aria-pressed');
  }
}

function applyActiveDeviceState(): void {
  const active = getSelectedDevice();
  if (displayedSerial !== selectedSerial || active?.state !== 'device') {
    clearDevicePreview();
    displayedSerial = selectedSerial;
  }
  getEl('android-device-empty')?.classList.toggle('hidden', !!active);
  if (!active) return;
  if (active.state !== 'device') {
    videoStream?.stop();
    if (isPhysicalIphone(active.serial)) {
      setStatusMessage(`${active.model} · ${t('agentSession.reconnecting')}`);
      retryOfflinePhone();
    } else if (isShutdownIosSimulator(active)) {
      setStatusMessage(`${active.device || active.serial} · ${t('androidDevice.boot')}`, false);
    } else {
      setStatusMessage(`${active.serial}: ${active.state}`, true);
    }
    return;
  }
  updateStreamStatus();
  syncLiveStream();
}

function retryOfflinePhone(): void {
  if (!isOpen || !isPhysicalIphone(selectedSerial)) return;
  window.clearTimeout(offlineRetry);
  offlineRetry = window.setTimeout(() => void refreshDevices(), offlineDelay);
  offlineDelay = Math.min(5000, offlineDelay * 2);
}

async function activateSelection(deliberate: boolean): Promise<void> {
  const dev = getSelectedDevice();
  if (!dev) return;
  const phone = isPhysicalIphone(dev.serial);
  // The phone socket checks session approval at open. Never grant a newly
  // discovered device during background refresh or restoration.
  if (deliberate && phone && dev.state === 'device' && !dev.approvedForSession) {
    const { signal } = requests;
    if (!videoStream?.isReady()) updateStreamStatus();
    const granted = await enableSelectedDevice();
    if (signal.aborted || dev.serial !== selectedSerial) return;
    if (granted && videoStream) {
      videoStream.stop();
      clearDevicePreview();
    }
  }
  applyActiveDeviceState();
  if (deliberate && !phone) await enableSelectedDevice();
}

function bindIphoneAccess(): void {
  const approve = getButtonEl('iphone-approve');
  approve?.addEventListener('click', () => {
    if (approve.hidden || !isOpen || owner !== $activeSessionId.get()) return;
    approve.disabled = true;
    void activateSelection(true).finally(() => {
      approve.disabled = false;
    });
  });
  const dismiss = (): void => {
    videoDismissed = true;
    canRequestVideo = false;
    updateIphonePanel(getSelectedDevice());
  };
  getButtonEl('iphone-skip-video')?.addEventListener('click', dismiss);
  getButtonEl('iphone-enable-video')?.addEventListener('click', () => {
    const dev = getSelectedDevice();
    if (
      !isOpen ||
      owner !== $activeSessionId.get() ||
      !canRequestVideo ||
      !dev?.approvedForSession ||
      !isPhysicalIphone(dev.serial)
    )
      return;
    if (videoStream?.sendControl({ type: 'requestVideoPermission' })) dismiss();
  });
}

function deviceUrl(path: string): string {
  if (!owner || owner !== $activeSessionId.get()) throw new Error('No active device session');
  const url = new URL(path, location.origin);
  url.searchParams.set('sessionId', owner);
  return url.pathname + url.search;
}

async function deviceRequest<T>(path: string, signal: AbortSignal, body?: object): Promise<T> {
  const response = await fetch(deviceUrl(path), {
    signal,
    credentials: 'same-origin',
    ...(body && {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    }),
  });
  const raw = await response.text();
  signal.throwIfAborted();
  if (!response.ok) throw new Error(raw || `HTTP ${response.status}`);
  return (raw ? JSON.parse(raw) : undefined) as T;
}

function updateDeviceList(data: AndroidDevicesResponse): boolean {
  // Keep the exact unplugged phone selected. Never switch its session to
  // another device merely because the list was refreshed.
  const missingPhone =
    isPhysicalIphone(selectedSerial) &&
    !data.devices.some((device) => device.serial === selectedSerial);
  if (missingPhone && selectedSerial) {
    data.devices.push({
      serial: selectedSerial,
      state: 'offline',
      model: getSelectedDevice()?.model ?? 'iPhone',
      platform: 'ios',
      isEmulator: false,
      approvedForSession: false,
    });
  }
  devices = data.devices;
  renderDeviceSelect();
  if (devices.length && (data.available || missingPhone)) return true;
  if (!devices.length) applyActiveDeviceState();
  videoStream?.stop();
  const error = data.error ?? `ADB unavailable (${data.endpoint})`;
  setStatusMessage(data.available ? t('androidDevice.noDevices') : error, !data.available);
  return false;
}

async function refreshDevices(userOpened = false): Promise<void> {
  window.clearTimeout(offlineRetry);
  const revision = ++listRevision;
  const { signal } = requests;
  try {
    const data = await deviceRequest<AndroidDevicesResponse>('/api/android/devices', signal);
    if (signal.aborted || revision !== listRevision) return;
    if (updateDeviceList(data)) await activateSelection(userOpened);
  } catch (error) {
    if (signal.aborted || revision !== listRevision) return;
    log.warn(() => `Failed to list devices: ${String(error)}`);
    setStatusMessage(String(error), true);
    if (!videoStream?.isReady()) retryOfflinePhone();
  }
}

function setSimulatorPending(pending: boolean): void {
  for (const id of [
    'boot-btn',
    'shutdown-btn',
    'portrait',
    'landscape',
    'pose-toggle',
    'refresh',
  ]) {
    const button = getButtonEl(`android-device-${id}`);
    if (button) button.disabled = pending;
  }
}

// A cold boot can outlast the HTTP connection and temporarily stall simctl list.
// Recheck the exact simulator without switching targets or replaying the command.
async function simulatorReachedState(
  serial: string,
  state: string,
  signal: AbortSignal,
): Promise<boolean> {
  for (let attempt = 0; attempt < 3; attempt++) {
    if (attempt > 0) await new Promise((resolve) => setTimeout(resolve, 1200));
    if (signal.aborted) return false;
    try {
      const result = await deviceRequest<AndroidDevicesResponse>('/api/android/devices', signal);
      if (result.devices.some((device) => device.serial === serial && device.state === state)) {
        return true;
      }
    } catch (error) {
      log.warn(() => `Simulator status unavailable: ${String(error)}`);
    }
  }
  return false;
}

async function requestSimulatorPower(
  serial: string,
  action: 'boot' | 'shutdown',
  signal: AbortSignal,
): Promise<string> {
  const targetState = action === 'boot' ? 'device' : 'shutdown';
  try {
    await deviceRequest<undefined>(
      `/api/android/devices/${encodeURIComponent(serial)}/${action}`,
      signal,
      {},
    );
  } catch (error) {
    if (!(await simulatorReachedState(serial, targetState, signal))) throw error;
  }
  return targetState;
}

async function changeSimulatorPower(
  dev: AndroidDeviceInfo,
  action: 'boot' | 'shutdown',
): Promise<void> {
  if (busy || dev.platform !== 'ios' || !dev.isEmulator) return;
  setSimulatorPending(true);
  setControlsPopoverOpen(false);
  listRevision++;
  busy = true;
  setStatusMessage(`${t(action === 'boot' ? 'androidDevice.boot' : 'androidDevice.shutdown')}…`);
  if (action === 'shutdown') {
    videoStream?.stop();
    clearDevicePreview();
  }
  const { signal } = requests;
  try {
    const state = await requestSimulatorPower(dev.serial, action, signal);
    if (signal.aborted) return;
    dev.state = state;
    renderDeviceSelect();
    applyActiveDeviceState();
    await enableSelectedDevice();
  } catch (error) {
    if (signal.aborted) return;
    setStatusMessage(String(error), true);
    if (action === 'shutdown') syncLiveStream();
  } finally {
    if (!signal.aborted) {
      busy = false;
      setSimulatorPending(false);
    }
  }
}

// A deliberate open, boot or selection is the user's grant for this session.
// Passive session restoration and list refreshes must not grant a replacement device.
async function enableSelectedDevice(): Promise<boolean> {
  const dev = getSelectedDevice();
  if (!owner || !dev || dev.state !== 'device' || dev.approvedForSession) return false;
  const { signal } = requests;
  try {
    const result = await deviceRequest<{ approved: boolean }>(
      `/api/android/sessions/${encodeURIComponent(owner)}/approve`,
      signal,
      { serial: dev.serial, approved: true },
    );
    // A concurrent refresh can replace the selected list entry while approving.
    const current = getSelectedDevice();
    if (!signal.aborted && current?.serial === dev.serial)
      current.approvedForSession = result.approved;
    return result.approved;
  } catch (error) {
    if (!signal.aborted) setStatusMessage(String(error), true);
    return false;
  }
}

function updateScreenImage(serial: string, revision: number, width: number, height: number): void {
  const img = getImageEl('android-device-screen');
  const canvas = getCanvasEl('android-device-canvas');
  const empty = getEl('android-device-empty');
  if (!img || serial !== selectedSerial) return;

  img.src = deviceUrl(
    `/api/android/devices/${encodeURIComponent(serial)}/screenshot.png?rev=${revision}&t=${Date.now()}`,
  );
  img.classList.remove('hidden');
  canvas?.classList.add('hidden');
  empty?.classList.add('hidden');
  setDimensionsLabel(width, height);
}

async function captureFreshScreenshot(): Promise<void> {
  const dev = getSelectedDevice();
  if (!dev || dev.state !== 'device' || busy) return;
  busy = true;
  const { signal } = requests;
  try {
    const info = await deviceRequest<AndroidScreenshotInfo>(
      `/api/android/screenshot?serial=${encodeURIComponent(dev.serial)}`,
      signal,
      {},
    );
    if (signal.aborted) return;
    setStatusMessage('', false);
    if (!videoStream?.isActive()) {
      updateScreenImage(dev.serial, info.revision, info.width, info.height);
    }
  } catch (error) {
    if (signal.aborted) return;
    setStatusMessage(String(error), true);
  } finally {
    if (!signal.aborted) busy = false;
  }
}

async function sendBatchSteps(
  steps: Array<Record<string, unknown>>,
  captureIfNeeded = true,
): Promise<DeviceBatchResult | undefined> {
  const dev = getSelectedDevice();
  if (!dev || dev.state !== 'device') return;
  const streamActive = videoStream?.isActive() ?? false;
  const { signal } = requests;
  try {
    const result = await deviceRequest<DeviceBatchResult>('/api/android/batch', signal, {
      sessionId: owner,
      serial: dev.serial,
      steps,
      captureScreenshot: captureIfNeeded && !streamActive,
      captureUiTree: false,
    });
    if (signal.aborted || dev.serial !== selectedSerial) return;
    if (result.error) {
      setStatusMessage(result.error, true);
    } else {
      setStatusMessage('', false);
    }
    if (result.screenshot && !streamActive) {
      updateScreenImage(
        dev.serial,
        result.screenshot.revision,
        result.screenshot.width,
        result.screenshot.height,
      );
    }
    return result;
  } catch (error) {
    if (signal.aborted) return;
    setStatusMessage(String(error), true);
    return undefined;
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
  const { signal } = requests;
  try {
    const rec = await deviceRequest<AndroidScreenrecordResponse>(
      '/api/android/screenrecord',
      signal,
      {
        sessionId: owner,
        serial: dev.serial,
        durationSeconds: 5,
      },
    );
    if (signal.aborted) return;
    if (link && dev.serial === selectedSerial) {
      link.href = deviceUrl(rec.artifactUrl);
      link.download = rec.artifactId;
      link.textContent = `MP4 (${Math.round(rec.bytes / 1024)} KB)`;
      link.classList.remove('hidden');
    }
    setStatusMessage('', false);
  } catch (error) {
    if (signal.aborted) return;
    setStatusMessage(String(error), true);
  } finally {
    if (!signal.aborted) busy = false;
    if (!signal.aborted && btn) {
      btn.disabled = false;
      btn.textContent = t('androidDevice.record');
    }
  }
}

function sendControlOrBatch(
  action: 'tap' | 'swipe' | 'text' | 'key',
  payload: Record<string, unknown>,
): void {
  const dev = getSelectedDevice();
  if (!isOpen || owner !== $activeSessionId.get() || !canControl(dev)) return;
  if (isPhysicalIphone(dev?.serial)) {
    // Keep input bound to the exact approved stream and display we painted.
    // A disconnected socket must never fall back to an HTTP retry.
    const dims = videoStream?.getTouchDimensions();
    if (!dims?.width || !dims.height) return;
    if (!videoStream?.sendControl({ type: action, ...payload, ...dims })) {
      setStatusMessage(t('connect.sidebar.closed'), true);
    }
    return;
  }
  if (videoStream?.sendControl({ type: action, ...payload })) return;
  const { signal } = requests;
  const serial = selectedSerial;
  fallbackQueue = fallbackQueue.then(async () => {
    if (!signal.aborted && serial === selectedSerial && isOpen)
      await sendBatchSteps([{ action, ...payload }]);
  });
}

function mapPointerToDevice(
  target: HTMLCanvasElement | HTMLImageElement,
  clientX: number,
  clientY: number,
): { x: number; y: number; height: number } | null {
  if (getEl('android-device-pose')?.hasAttribute('aria-busy')) return null;
  return mapDevicePoint(target, clientX, clientY, videoStream?.getTouchDimensions());
}

function showTapRipple(target: HTMLElement, clientX: number, clientY: number): void {
  const ripple = getEl('android-device-ripple');
  const viewport = target.parentElement;
  if (!ripple || !viewport) return;
  const vpRect = viewport.getBoundingClientRect();
  ripple.style.left = `${clientX - vpRect.left}px`;
  ripple.style.top = `${clientY - vpRect.top}px`;
  ripple.classList.remove('hidden');
  // Restart CSS animation
  ripple.style.animation = 'none';
  ripple.getBoundingClientRect();
  ripple.style.animation = '';
}

function handleSurfacePointerDown(
  target: HTMLCanvasElement | HTMLImageElement,
  event: PointerEvent,
): void {
  if (!event.isPrimary || event.button !== 0 || !canControl(getSelectedDevice())) return;
  const mapped = mapPointerToDevice(target, event.clientX, event.clientY);
  if (!mapped) return;

  keyboard?.flush();
  if (event.pointerType === 'mouse') {
    event.preventDefault();
    keyboard?.focus();
  }
  pointerStart = {
    pointerId: event.pointerId,
    clientX: event.clientX,
    clientY: event.clientY,
    deviceX: mapped.x,
    deviceY: mapped.y,
    startedAt: Date.now(),
  };
  target.setPointerCapture(event.pointerId);
}

function handleSurfacePointerUp(
  target: HTMLCanvasElement | HTMLImageElement,
  event: PointerEvent,
): void {
  if (pointerStart?.pointerId !== event.pointerId) return;
  const start = pointerStart;
  pointerStart = null;

  const mapped = mapPointerToDevice(target, event.clientX, event.clientY);
  if (!mapped) return;

  const dist = Math.hypot(event.clientX - start.clientX, event.clientY - start.clientY);
  showTapRipple(target, event.clientX, event.clientY);

  if (dist > SWIPE_THRESHOLD_PX) {
    const durationMs = Math.max(120, Math.min(1200, Date.now() - start.startedAt));
    sendControlOrBatch('swipe', {
      x1: start.deviceX,
      y1: start.deviceY,
      x2: mapped.x,
      y2: mapped.y,
      durationMs,
    });
    return;
  }

  const held = Date.now() - start.startedAt;
  const longPress = getSelectedDevice()?.supportsHinge || isPhysicalIphone(selectedSerial);
  sendControlOrBatch('tap', {
    x: mapped.x,
    y: mapped.y,
    durationMs: longPress && held >= 500 ? Math.min(held, 1000) : undefined,
  });
}

function handleSurfaceWheel(target: HTMLCanvasElement | HTMLImageElement, event: WheelEvent): void {
  if (!canControl(getSelectedDevice()) || Math.abs(event.deltaY) < 4) return;
  event.preventDefault();
  const now = Date.now();
  if (now - lastWheelSwipeAt < (isPhysicalIphone(selectedSerial) ? 220 : 140)) return;
  lastWheelSwipeAt = now;

  const center = mapPointerToDevice(target, event.clientX, event.clientY);
  if (!center) return;
  const span = Math.round(center.height * 0.22);
  const dir = event.deltaY > 0 ? -1 : 1;
  const margin = Math.round(center.height * 0.06);
  const y1 = Math.max(
    margin + (dir < 0 ? span : 0),
    Math.min(center.height - margin - (dir > 0 ? span : 0), center.y),
  );
  const y2 = y1 + dir * span;
  sendControlOrBatch('swipe', { x1: center.x, y1, x2: center.x, y2, durationMs: 180 });
}

function bindSurfaceInteraction(target: HTMLCanvasElement | HTMLImageElement | null): void {
  if (!target) return;
  const el: HTMLElement = target;
  el.addEventListener('pointerdown', (event) => {
    handleSurfacePointerDown(target, event);
  });
  el.addEventListener('pointerup', (event) => {
    handleSurfacePointerUp(target, event);
  });
  el.addEventListener('lostpointercapture', (event) => {
    if (pointerStart?.pointerId === event.pointerId) pointerStart = null;
  });
  el.addEventListener(
    'wheel',
    (event) => {
      handleSurfaceWheel(target, event);
    },
    { passive: false },
  );
}

function initResizeGrip(dock: HTMLElement): void {
  const grip = dock.querySelector<HTMLElement>('.android-device-dock-resize-grip');
  if (!grip) return;

  grip.addEventListener('pointerdown', (startEvent) => {
    startEvent.preventDefault();
    const resizingSession = owner;
    const startX = startEvent.clientX;
    const startWidth = dock.offsetWidth;

    const onMove = (moveEvent: PointerEvent): void => {
      if (owner !== resizingSession) return;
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
    };

    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onUp);
  });
}

function resetDeviceTarget(): void {
  videoDismissed = false;
  window.clearTimeout(offlineRetry);
  offlineDelay = 500;
  lastWheelSwipeAt = 0;
  requests.abort();
  setSimulatorPending(false);
  requests = new AbortController();
  busy = false;
  videoStream?.stop();
  clearDevicePreview();
  displayedSerial = null;
  setStatusMessage('');
  getImageEl('android-device-screen')?.removeAttribute('src');
  getAnchorEl('android-device-recording-link')?.removeAttribute('href');
  const text = getInputEl('android-device-text-input');
  if (text) text.value = '';
  const record = getButtonEl('android-device-record-btn');
  if (record) {
    record.disabled = false;
    record.textContent = t('androidDevice.record');
  }
}

function rememberDock(dock: HTMLElement | null): void {
  if (owner && $sessions.get()[owner]) {
    sessionDocks.set(owner, {
      open: isOpen,
      serial: selectedSerial,
      phone: approvedPhone(),
      controls: controlsPopoverOpen,
      width: dock?.style.width ?? '',
    });
  }
}

function switchDeviceSession(sessionId: string | null): void {
  if (sessionId === owner) return;
  const dock = getEl('android-device-dock');
  rememberDock(dock);
  const wasOpen = isOpen;
  resetDeviceTarget();
  owner = sessionId;
  const saved = sessionId ? sessionDocks.get(sessionId) : undefined;
  devices = saved?.phone ? [saved.phone] : [];
  renderDeviceSelect();
  selectedSerial = saved?.serial ?? null;
  if (dock) dock.style.width = saved?.width || `${DOCK_DEFAULT_WIDTH}px`;
  isOpen = false;
  setControlsPopoverOpen(false);
  if (saved?.open) {
    openAndroidDeviceDock(false);
    setControlsPopoverOpen(saved.controls);
  } else if (wasOpen) {
    closeAndroidDeviceDock();
  }
}

export function openAndroidDeviceDock(userOpened = true): void {
  const dock = getEl('android-device-dock');
  if (!dock || !owner) return;

  isOpen = true;
  dock.classList.remove('hidden');
  setActionButtonActive('device', true);
  adjustInnerDockPositions();
  updateAllDockMargins();
  autoResizeAllTerminalsImmediate();

  getEl('android-device-empty')?.classList.add('hidden');
  setStatusMessage(t('appServerControl.status.connecting'));
  // An exact, previously approved phone can connect in parallel with discovery.
  // The socket must still confirm control before the new picture accepts input.
  if (approvedPhone()) applyActiveDeviceState();
  void refreshDevices(userOpened);
}

export function closeAndroidDeviceDock(): void {
  const dock = getEl('android-device-dock');
  isOpen = false;
  setControlsPopoverOpen(false);
  resetDeviceTarget();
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
  getButtonEl('android-device-boot-btn')?.addEventListener('click', () => {
    const dev = getSelectedDevice();
    if (dev && isShutdownIosSimulator(dev)) void changeSimulatorPower(dev, 'boot');
  });
  getButtonEl('android-device-shutdown-btn')?.addEventListener('click', () => {
    const dev = getSelectedDevice();
    if (dev?.state === 'device') void changeSimulatorPower(dev, 'shutdown');
  });
  getButtonEl('android-device-back-btn')?.addEventListener('click', () => {
    sendControlOrBatch('key', { key: 'BACK' });
  });
  getButtonEl('android-device-home-btn')?.addEventListener('click', () => {
    sendControlOrBatch('key', { key: 'HOME' });
  });
  getButtonEl('android-device-recents-btn')?.addEventListener('click', () => {
    sendControlOrBatch('key', { key: 'RECENTS' });
  });
  getButtonEl('android-device-shot-btn')?.addEventListener('click', () => {
    void captureFreshScreenshot();
  });
  getButtonEl('android-device-record-btn')?.addEventListener('click', () => {
    void recordClip();
  });
}

function bindTextInputControls(): void {
  const surfaceInput = document.getElementById('android-device-keyboard');
  if (surfaceInput instanceof HTMLTextAreaElement) {
    keyboard = new DeviceKeyboard(surfaceInput, (action, value) => {
      sendControlOrBatch(action, { [action]: value });
    });
  }
  const textInput = getInputEl('android-device-text-input');
  const sendTextAction = (): void => {
    const value = textInput?.value ?? '';
    if (!value || !canControl(getSelectedDevice())) return;
    if (textInput) textInput.value = '';
    void sendBatchSteps([
      { action: 'text', text: value, delayMs: 120 },
      { action: 'key', key: 'ENTER' },
    ]);
  };
  getButtonEl('android-device-text-send')?.addEventListener('click', sendTextAction);
  textInput?.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && !event.isComposing) {
      event.preventDefault();
      sendTextAction();
    }
  });
}

export function initAndroidDeviceDock(selectSession: (id: string) => void): void {
  if (initialized) return;
  initialized = true;

  setDeviceClickHandler((sessionId) => {
    const switching = owner !== sessionId;
    if (switching) selectSession(sessionId);
    if (owner !== sessionId) return;
    if (switching && isOpen) return;
    toggleAndroidDeviceDock();
  });

  const dock = getEl('android-device-dock');
  if (!dock) return;

  initResizeGrip(dock);
  bindIphoneAccess();

  getButtonEl('android-device-close')?.addEventListener('click', () => {
    closeAndroidDeviceDock();
  });
  getButtonEl('android-device-refresh')?.addEventListener('click', () => {
    void refreshDevices();
  });
  getSelectEl('android-device-select')?.addEventListener('change', (event) => {
    resetDeviceTarget();
    selectedSerial = (event.target as HTMLSelectElement).value || null;
    if (!getSelectedDevice()) return;
    renderDeviceSelect();
    void activateSelection(true);
  });
  for (const action of ['portrait', 'landscape']) {
    getButtonEl(`android-device-${action}`)?.addEventListener('click', () => {
      const dev = getSelectedDevice();
      if (dev?.platform !== 'ios' || !dev.isEmulator || busy) return;
      const { signal } = requests;
      busy = true;
      void sendBatchSteps([{ action }]).finally(() => {
        if (!signal.aborted) busy = false;
      });
    });
  }
  getButtonEl('android-device-controls-toggle')?.addEventListener('click', (event) => {
    event.stopPropagation();
    setControlsPopoverOpen(!controlsPopoverOpen);
  });
  document.addEventListener('pointerdown', (event) => {
    if (getEl('android-device-drawer')?.contains(event.target as Node)) return;
    if (controlsPopoverOpen) setControlsPopoverOpen(false);
    if (posePopoverOpen) setPosePopoverOpen(false);
  });
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && controlsPopoverOpen) setControlsPopoverOpen(false);
    if (event.key === 'Escape' && posePopoverOpen) {
      setPosePopoverOpen(false);
      getButtonEl('android-device-pose-toggle')?.focus();
    }
  });
  bindPoseControls();
  bindSurfaceInteraction(getCanvasEl('android-device-canvas'));
  bindSurfaceInteraction(getImageEl('android-device-screen'));
  bindNavigationControls();
  bindTextInputControls();

  $activeSessionId.subscribe(switchDeviceSession);
  $sessions.subscribe((sessions) => {
    for (const id of sessionDocks.keys()) {
      if (!sessions[id]) sessionDocks.delete(id);
    }
  });
}
