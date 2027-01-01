import type { IronError } from '@devolutions/iron-remote-desktop';
import {
  Backend,
  colorDepth,
  credentialsCallback,
  init,
} from '@devolutions/iron-remote-desktop-rdp';

export interface ComputerUseRdpTarget {
  protocol: 'vnc' | 'rdp';
  host?: string | null;
  port: number;
  peer?: string | null;
  peerName?: string | null;
  width?: number;
  height?: number;
  displayTarget: string;
}

export interface ComputerUseRdpCredentials {
  username: string;
  password: string;
  domain?: string;
}

export interface ComputerUseRdpBridgeOptions {
  proxyUrl: string;
  bridgeUrl: string;
  target: ComputerUseRdpTarget;
  credentials: ComputerUseRdpCredentials;
  onClosed?: (reason?: string) => void;
}

export interface ComputerUseRdpBridgeHandle {
  close: () => void;
}

interface RdpActionStep {
  action?: string;
  button?: string;
  clicks?: number;
  modifiers?: string[];
  keys?: string;
  text?: string;
  pressEnter?: boolean;
  deltaX?: number;
  deltaY?: number;
  points?: number[][];
}

interface RdpBridgeServerCommand {
  type: string;
  requestId: number;
  step?: RdpActionStep;
  screenX?: number | null;
  screenY?: number | null;
  toScreenX?: number | null;
  toScreenY?: number | null;
  text?: string | null;
}

const SCANCODES: Record<string, number> = {
  esc: 0x0001,
  escape: 0x0001,
  '1': 0x0002,
  '2': 0x0003,
  '3': 0x0004,
  '4': 0x0005,
  '5': 0x0006,
  '6': 0x0007,
  '7': 0x0008,
  '8': 0x0009,
  '9': 0x000a,
  '0': 0x000b,
  '-': 0x000c,
  minus: 0x000c,
  '=': 0x000d,
  equal: 0x000d,
  equals: 0x000d,
  backspace: 0x000e,
  back: 0x000e,
  bs: 0x000e,
  tab: 0x000f,
  q: 0x0010,
  w: 0x0011,
  e: 0x0012,
  r: 0x0013,
  t: 0x0014,
  y: 0x0015,
  u: 0x0016,
  i: 0x0017,
  o: 0x0018,
  p: 0x0019,
  '[': 0x001a,
  ']': 0x001b,
  enter: 0x001c,
  return: 0x001c,
  ctrl: 0x001d,
  control: 0x001d,
  lctrl: 0x001d,
  rctrl: 0xe01d,
  a: 0x001e,
  s: 0x001f,
  d: 0x0020,
  f: 0x0021,
  g: 0x0022,
  h: 0x0023,
  j: 0x0024,
  k: 0x0025,
  l: 0x0026,
  ';': 0x0027,
  "'": 0x0028,
  '`': 0x0029,
  shift: 0x002a,
  lshift: 0x002a,
  '\\': 0x002b,
  z: 0x002c,
  x: 0x002d,
  c: 0x002e,
  v: 0x002f,
  b: 0x0030,
  n: 0x0031,
  m: 0x0032,
  ',': 0x0033,
  comma: 0x0033,
  '.': 0x0034,
  period: 0x0034,
  '/': 0x0035,
  slash: 0x0035,
  rshift: 0x0036,
  alt: 0x0038,
  lalt: 0x0038,
  option: 0x0038,
  ralt: 0xe038,
  altgr: 0xe038,
  space: 0x0039,
  ' ': 0x0039,
  capslock: 0x003a,
  f1: 0x003b,
  f2: 0x003c,
  f3: 0x003d,
  f4: 0x003e,
  f5: 0x003f,
  f6: 0x0040,
  f7: 0x0041,
  f8: 0x0042,
  f9: 0x0043,
  f10: 0x0044,
  f11: 0x0057,
  f12: 0x0058,
  home: 0xe047,
  up: 0xe048,
  arrowup: 0xe048,
  pageup: 0xe049,
  pgup: 0xe049,
  left: 0xe04b,
  arrowleft: 0xe04b,
  right: 0xe04d,
  arrowright: 0xe04d,
  end: 0xe04f,
  down: 0xe050,
  arrowdown: 0xe050,
  pagedown: 0xe051,
  pgdn: 0xe051,
  insert: 0xe052,
  ins: 0xe052,
  delete: 0xe053,
  del: 0xe053,
  win: 0xe05b,
  meta: 0xe05b,
  cmd: 0xe05b,
  super: 0xe05b,
  lwin: 0xe05b,
  rwin: 0xe05c,
  menu: 0xe05d,
  apps: 0xe05d,
  printscreen: 0xe037,
  prtsc: 0xe037,
};

export function resolveRdpScancode(token: string): number | null {
  const key = token.trim().toLowerCase();
  if (!key) return null;
  const direct = SCANCODES[key];
  return typeof direct === 'number' ? direct : null;
}

export function parseRdpHotkeyScancodes(keys: string): number[] {
  const parts = keys
    .split('+')
    .map((p) => p.trim())
    .filter((p) => p.length > 0);
  const codes: number[] = [];
  for (const part of parts) {
    const code = resolveRdpScancode(part);
    if (code === null) {
      throw new Error(`Unsupported RDP key '${part}'.`);
    }
    codes.push(code);
  }
  return codes;
}

export function splitDomainUsername(
  rawUsername: string,
  explicitDomain?: string,
): {
  username: string;
  domain?: string;
} {
  const trimmed = rawUsername.trim();
  if (explicitDomain && explicitDomain.trim().length > 0) {
    return { username: trimmed, domain: explicitDomain.trim() };
  }
  const idx = trimmed.indexOf('\\');
  if (idx > 0 && idx < trimmed.length - 1) {
    return {
      domain: trimmed.slice(0, idx),
      username: trimmed.slice(idx + 1),
    };
  }
  return { username: trimmed };
}

function mapMouseButton(button?: string): number {
  switch ((button ?? 'left').trim().toLowerCase()) {
    case 'right':
      return 2;
    case 'middle':
      return 1;
    default:
      return 0;
  }
}

function isIronError(value: unknown): value is IronError {
  return (
    typeof value === 'object' &&
    value !== null &&
    typeof (value as IronError).kind === 'function' &&
    typeof (value as IronError).backtrace === 'function'
  );
}

function formatIronError(err: IronError): string {
  const kind: number = err.kind();
  const details =
    typeof err.rdcleanpathDetails === 'function' ? err.rdcleanpathDetails() : undefined;
  switch (kind) {
    case 1:
      return 'RDP authentication failed (wrong password).';
    case 2:
      return 'RDP logon failed (check username, domain, or password).';
    case 3:
      return 'RDP access denied (user is not allowed to connect via Remote Desktop).';
    case 4:
      if (details?.wsaErrorCode === 10061) {
        return 'RDP port refused (enable Remote Desktop on the target machine).';
      }
      if (details?.tlsAlertCode !== undefined) {
        return `RDP TLS handshake failed (alert ${details.tlsAlertCode}).`;
      }
      return 'RDP proxy handshake failed (check target host, port, and Remote Desktop status).';
    case 5:
      return 'Could not connect to tlbx RDP proxy WebSocket.';
    case 6:
      return 'RDP protocol negotiation failed with target PC.';
    default:
      return 'RDP connection failed.';
  }
}

let ironReady: Promise<void> | undefined;

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => window.setTimeout(resolve, ms));
}

async function captureCanvasPng(canvas: HTMLCanvasElement): Promise<Uint8Array> {
  const blob = await new Promise<Blob | null>((resolve) => {
    canvas.toBlob((b) => {
      resolve(b);
    }, 'image/png');
  });
  if (!blob) {
    throw new Error('Failed to encode RDP canvas frame.');
  }
  const buf = await blob.arrayBuffer();
  return new Uint8Array(buf);
}

type RdpDeviceEvent = ReturnType<typeof Backend.DeviceEvent.mouseMove>;

function makeWheelEvent(vertical: boolean, amount: number): RdpDeviceEvent {
  // RotationUnit.Line === 1 in @devolutions/iron-remote-desktop-rdp (enum is not re-exported).
  // eslint-disable-next-line @typescript-eslint/no-unsafe-enum-assignment
  return Backend.DeviceEvent.wheelRotations(vertical, amount, 1);
}

async function executeClickAction(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  step: RdpActionStep,
  action: string,
  sx: number | null,
  sy: number | null,
): Promise<void> {
  const button =
    action === 'right_click' ? 2 : action === 'middle_click' ? 1 : mapMouseButton(step.button);
  const clicks = Math.max(1, Math.min(step.clicks ?? (action === 'double_click' ? 2 : 1), 3));
  const modCodes: number[] = [];
  for (const mod of step.modifiers ?? []) {
    const code = resolveRdpScancode(mod);
    if (code !== null) {
      modCodes.push(code);
      applyEvents([Backend.DeviceEvent.keyPressed(code)]);
    }
  }
  try {
    if (sx !== null && sy !== null) {
      applyEvents([Backend.DeviceEvent.mouseMove(sx, sy)]);
    }
    for (let i = 0; i < clicks; i++) {
      applyEvents([Backend.DeviceEvent.mouseButtonPressed(button)]);
      await sleep(25);
      applyEvents([Backend.DeviceEvent.mouseButtonReleased(button)]);
      if (i + 1 < clicks) await sleep(60);
    }
  } finally {
    for (let i = modCodes.length - 1; i >= 0; i--) {
      const code = modCodes[i];
      if (code !== undefined) applyEvents([Backend.DeviceEvent.keyReleased(code)]);
    }
  }
}

async function executeDragAction(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  step: RdpActionStep,
  sx: number | null,
  sy: number | null,
  tx: number | null | undefined,
  ty: number | null | undefined,
): Promise<void> {
  if (sx === null || sy === null || tx == null || ty == null) {
    throw new Error('drag requires fromX, fromY, toX, toY.');
  }
  const button = mapMouseButton(step.button);
  applyEvents([Backend.DeviceEvent.mouseMove(sx, sy)]);
  await sleep(20);
  applyEvents([Backend.DeviceEvent.mouseButtonPressed(button)]);
  const steps = 10;
  for (let i = 1; i <= steps; i++) {
    const ix = Math.round(sx + ((tx - sx) * i) / steps);
    const iy = Math.round(sy + ((ty - sy) * i) / steps);
    applyEvents([Backend.DeviceEvent.mouseMove(ix, iy)]);
    await sleep(15);
  }
  applyEvents([Backend.DeviceEvent.mouseButtonReleased(button)]);
}

async function executeDrawPathAction(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  step: RdpActionStep,
  offX: number,
  offY: number,
): Promise<void> {
  const pts = step.points;
  if (!pts || pts.length < 2) throw new Error('draw_path requires at least 2 points.');
  const first = pts[0];
  if (!first || first.length < 2) throw new Error('draw_path points must be [x, y].');
  const button = mapMouseButton(step.button);
  applyEvents([Backend.DeviceEvent.mouseMove((first[0] ?? 0) + offX, (first[1] ?? 0) + offY)]);
  await sleep(20);
  applyEvents([Backend.DeviceEvent.mouseButtonPressed(button)]);
  for (let i = 1; i < pts.length; i++) {
    const pt = pts[i];
    if (!pt || pt.length < 2) continue;
    applyEvents([Backend.DeviceEvent.mouseMove((pt[0] ?? 0) + offX, (pt[1] ?? 0) + offY)]);
    await sleep(12);
  }
  applyEvents([Backend.DeviceEvent.mouseButtonReleased(button)]);
}

async function executeTextInputAction(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  step: RdpActionStep,
): Promise<void> {
  for (const ch of step.text ?? '') {
    if (ch === '\n' || ch === '\r') {
      applyEvents([
        Backend.DeviceEvent.keyPressed(0x001c),
        Backend.DeviceEvent.keyReleased(0x001c),
      ]);
    } else {
      applyEvents([
        Backend.DeviceEvent.unicodePressed(ch),
        Backend.DeviceEvent.unicodeReleased(ch),
      ]);
    }
    await sleep(6);
  }
  if (step.pressEnter) {
    applyEvents([Backend.DeviceEvent.keyPressed(0x001c), Backend.DeviceEvent.keyReleased(0x001c)]);
  }
}

async function executeHotkeyAction(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  keys?: string,
): Promise<void> {
  if (!keys) throw new Error('hotkey requires keys.');
  const codes = parseRdpHotkeyScancodes(keys);
  for (const code of codes) {
    applyEvents([Backend.DeviceEvent.keyPressed(code)]);
  }
  await sleep(25);
  for (let i = codes.length - 1; i >= 0; i--) {
    const code = codes[i];
    if (code !== undefined) applyEvents([Backend.DeviceEvent.keyReleased(code)]);
  }
}

function executeMouseWheelAction(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  step: RdpActionStep,
  sx: number | null,
  sy: number | null,
): void {
  if (sx !== null && sy !== null) {
    applyEvents([Backend.DeviceEvent.mouseMove(sx, sy)]);
  }
  if (step.deltaY) {
    applyEvents([makeWheelEvent(true, step.deltaY)]);
  }
  if (step.deltaX) {
    applyEvents([makeWheelEvent(false, step.deltaX)]);
  }
}

const CLICK_ACTIONS = new Set(['click', 'double_click', 'right_click', 'middle_click']);

async function dispatchPointerAction(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  action: string,
  step: RdpActionStep,
  cmd: RdpBridgeServerCommand,
): Promise<boolean> {
  const sx = cmd.screenX ?? null;
  const sy = cmd.screenY ?? null;
  if (CLICK_ACTIONS.has(action)) {
    await executeClickAction(applyEvents, step, action, sx, sy);
    return true;
  }
  switch (action) {
    case 'move':
      if (sx !== null && sy !== null) applyEvents([Backend.DeviceEvent.mouseMove(sx, sy)]);
      return true;
    case 'drag':
      await executeDragAction(applyEvents, step, sx, sy, cmd.toScreenX, cmd.toScreenY);
      return true;
    case 'draw_path':
      await executeDrawPathAction(applyEvents, step, sx ?? 0, sy ?? 0);
      return true;
    case 'mousewheel':
      executeMouseWheelAction(applyEvents, step, sx, sy);
      return true;
    default:
      return false;
  }
}

async function dispatchRdpInputCommand(
  applyEvents: (events: RdpDeviceEvent[]) => void,
  cmd: RdpBridgeServerCommand,
): Promise<void> {
  const step = cmd.step;
  if (!step) return;
  const action = (step.action ?? '').trim().toLowerCase();

  if (await dispatchPointerAction(applyEvents, action, step, cmd)) return;
  if (action === 'text_input') {
    await executeTextInputAction(applyEvents, step);
    return;
  }
  if (action === 'hotkey') {
    await executeHotkeyAction(applyEvents, step.keys);
    return;
  }
  throw new Error(`Unsupported RDP Computer Use action '${action}'.`);
}

function encodeBinaryFrame(
  requestId: number,
  width: number,
  height: number,
  png: Uint8Array,
): ArrayBuffer {
  const buffer = new ArrayBuffer(12 + png.byteLength);
  const view = new DataView(buffer);
  view.setInt32(0, requestId, true);
  view.setInt32(4, width, true);
  view.setInt32(8, height, true);
  new Uint8Array(buffer, 12).set(png);
  return buffer;
}

export async function connectComputerUseRdp(
  options: ComputerUseRdpBridgeOptions,
): Promise<ComputerUseRdpBridgeHandle> {
  ironReady ??= init('warn');
  await ironReady;

  const width = Math.max(800, Math.min(options.target.width ?? 1280, 2560)) & ~1;
  const height = Math.max(600, Math.min(options.target.height ?? 800, 1440));
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;

  const bridgeWs = new WebSocket(options.bridgeUrl);
  bridgeWs.binaryType = 'arraybuffer';

  await new Promise<void>((resolve, reject) => {
    const onOpen = (): void => {
      cleanup();
      resolve();
    };
    const onError = (): void => {
      cleanup();
      reject(new Error('Could not open RDP Computer Use bridge WebSocket.'));
    };
    const onClose = (): void => {
      cleanup();
      reject(new Error('RDP Computer Use bridge closed before handshake.'));
    };
    const cleanup = (): void => {
      bridgeWs.removeEventListener('open', onOpen);
      bridgeWs.removeEventListener('error', onError);
      bridgeWs.removeEventListener('close', onClose);
    };
    bridgeWs.addEventListener('open', onOpen);
    bridgeWs.addEventListener('error', onError);
    bridgeWs.addEventListener('close', onClose);
  });

  const sendJson = (payload: Record<string, unknown>): void => {
    if (bridgeWs.readyState === WebSocket.OPEN) {
      bridgeWs.send(JSON.stringify(payload));
    }
  };

  let closed = false;
  let session: Awaited<ReturnType<InstanceType<typeof Backend.SessionBuilder>['connect']>> | null =
    null;

  const teardown = (reason?: string): void => {
    if (closed) return;
    closed = true;
    try {
      session?.shutdown();
    } catch {
      // Ignore shutdown errors.
    }
    session = null;
    try {
      if (bridgeWs.readyState === WebSocket.OPEN || bridgeWs.readyState === WebSocket.CONNECTING) {
        bridgeWs.close();
      }
    } catch {
      // Ignore close errors.
    }
    options.onClosed?.(reason);
  };

  const login = splitDomainUsername(options.credentials.username, options.credentials.domain);
  let pendingPassword = options.credentials.password;

  const dest = options.target.host
    ? `${options.target.host}:${options.target.port}`
    : '127.0.0.1:3389';

  const builder = new Backend.SessionBuilder()
    .destination(dest)
    .proxyAddress(options.proxyUrl)
    .authToken('tlbx')
    .renderCanvas(canvas)
    .desktopSize(new Backend.DesktopSize(width, height))
    .extension(colorDepth(24))
    .extension(
      credentialsCallback(() => {
        const creds = {
          username: login.username,
          password: pendingPassword,
          ...(login.domain ? { domain: login.domain } : {}),
        };
        pendingPassword = '';
        return creds;
      }),
    )
    .canvasResizedCallback((w: number, h: number) => {
      if (w > 0 && h > 0) {
        sendJson({ type: 'resized', width: w, height: h });
      }
    })
    .remoteClipboardChangedCallback(
      (clipData: { items?: () => Array<{ mimeType: () => string; value: () => unknown }> }) => {
        try {
          const items = typeof clipData.items === 'function' ? clipData.items() : [];
          for (const item of items) {
            const mime = item.mimeType();
            if (mime === 'text/plain' || mime.startsWith('text/')) {
              const val = item.value();
              if (typeof val === 'string') {
                sendJson({ type: 'clipboard', text: val });
                break;
              }
            }
          }
        } catch {
          // Ignore clipboard read errors.
        }
      },
    );

  let connectErr: unknown = null;
  try {
    session = await builder.connect();
  } catch (err) {
    connectErr = err;
  }
  pendingPassword = '';
  if (connectErr !== null || !session) {
    const message = isIronError(connectErr)
      ? formatIronError(connectErr)
      : connectErr instanceof Error
        ? connectErr.message
        : 'RDP connection failed.';
    sendJson({ type: 'error', error: message });
    teardown(message);
    throw new Error(message);
  }
  const activeSession = session;
  const actualSize = activeSession.desktopSize();
  sendJson({
    type: 'ready',
    width: actualSize.width || canvas.width || width,
    height: actualSize.height || canvas.height || height,
  });

  const applyEvents = (events: RdpDeviceEvent[]): void => {
    const tx = new Backend.InputTransaction();
    for (const ev of events) {
      tx.addEvent(ev);
    }
    activeSession.applyInputs(tx);
  };

  let queue = Promise.resolve();
  bridgeWs.addEventListener('message', (event) => {
    if (typeof event.data !== 'string') return;
    let cmd: RdpBridgeServerCommand;
    try {
      cmd = JSON.parse(event.data) as RdpBridgeServerCommand;
    } catch {
      return;
    }
    queue = queue.then(async () => {
      if (closed) return;
      try {
        switch (cmd.type) {
          case 'capture': {
            const png = await captureCanvasPng(canvas);
            if (bridgeWs.readyState === WebSocket.OPEN) {
              bridgeWs.send(encodeBinaryFrame(cmd.requestId, canvas.width, canvas.height, png));
            }
            break;
          }
          case 'input':
            await dispatchRdpInputCommand(applyEvents, cmd);
            sendJson({ type: 'ack', requestId: cmd.requestId, ok: true });
            break;
          case 'clipboard_write': {
            const data = new Backend.ClipboardData();
            data.addText('text/plain', cmd.text ?? '');
            await activeSession.onClipboardPaste(data);
            sendJson({ type: 'ack', requestId: cmd.requestId, ok: true });
            break;
          }
          case 'release_all':
            activeSession.releaseAllInputs();
            break;
          default:
            sendJson({
              type: 'ack',
              requestId: cmd.requestId,
              ok: false,
              error: `Unknown bridge command '${cmd.type}'.`,
            });
            break;
        }
      } catch (err) {
        sendJson({
          type: 'ack',
          requestId: cmd.requestId,
          ok: false,
          error: err instanceof Error ? err.message : 'RDP bridge command failed.',
        });
      }
    });
  });

  bridgeWs.addEventListener('close', () => {
    teardown('Bridge WebSocket closed');
  });

  void activeSession
    .run()
    .then((termination) => {
      const reason = typeof termination.reason === 'function' ? termination.reason() : undefined;
      teardown(reason || 'RDP session ended');
    })
    .catch((err: unknown) => {
      const msg = isIronError(err)
        ? formatIronError(err)
        : err instanceof Error
          ? err.message
          : 'RDP session failed';
      teardown(msg);
    });

  return {
    close: () => {
      teardown('Stopped by user');
    },
  };
}
