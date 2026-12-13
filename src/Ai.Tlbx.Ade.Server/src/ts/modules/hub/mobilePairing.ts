import qrcode from 'qrcode-generator';
import { t } from '../i18n';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';

const prefix = 'tlbx-i3-';

function decode(value: unknown): Uint8Array<ArrayBuffer> {
  if (typeof value !== 'string' || !/^[\w-]+$/.test(value)) throw new Error();
  const raw = atob(value.replace(/-/g, '+').replace(/_/g, '/'));
  return Uint8Array.from(raw, (ch) => ch.charCodeAt(0));
}

function parse(bytes: Uint8Array): Record<string, unknown> {
  return JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes)) as Record<
    string,
    unknown
  >;
}

function prefixed(domain: string, data: Uint8Array): Uint8Array<ArrayBuffer> {
  const marker = new TextEncoder().encode(domain);
  const bytes = new Uint8Array(marker.length + data.length);
  bytes.set(marker);
  bytes.set(data, marker.length);
  return bytes;
}

function validateEnvelope(invite: Record<string, unknown>, origin: string, scopeId: string): void {
  if (
    invite.v !== 3 ||
    invite.origin !== origin ||
    invite.scopeId !== scopeId ||
    typeof invite.inviteId !== 'string' ||
    !/^[\da-f]{32}$/.test(invite.inviteId) ||
    decode(invite.invitePriv).length !== 32 ||
    decode(invite.metaKey).length !== 32
  )
    throw new Error();
}

// Verify the grant locally against the enrolled scope. The QR payload contains
// private keys and must never reach an API, URL, log or form field.
async function expiration(token: string, origin: string, scopeId: string): Promise<number> {
  if (!token.startsWith(prefix) || token.length > 2331) throw new Error();
  const invite = parse(decode(token.slice(prefix.length)));
  validateEnvelope(invite, origin, scopeId);
  const bytes = decode(invite.grant);
  const grant = parse(bytes);
  if (
    grant.v !== 3 ||
    grant.kind !== 'browser' ||
    grant.origin !== origin ||
    grant.scopeId !== scopeId ||
    grant.inviteId !== invite.inviteId ||
    typeof grant.expiresAt !== 'number' ||
    !Number.isSafeInteger(grant.expiresAt)
  )
    throw new Error();
  await verifyGrant(decode(invite.scopePub), origin, scopeId, bytes, decode(invite.grantSig));
  return grant.expiresAt * 1000;
}

async function verifyGrant(
  pub: Uint8Array<ArrayBuffer>,
  origin: string,
  scopeId: string,
  grant: Uint8Array,
  sig: Uint8Array<ArrayBuffer>,
): Promise<void> {
  const hash = await crypto.subtle.digest(
    'SHA-256',
    prefixed(`tlbx-link/v3/scope|${origin}|`, pub),
  );
  const id = Array.from(new Uint8Array(hash, 0, 16), (b) => b.toString(16).padStart(2, '0')).join(
    '',
  );
  if (id !== scopeId) throw new Error();
  const key = await crypto.subtle.importKey(
    'raw',
    pub,
    { name: 'ECDSA', namedCurve: 'P-256' },
    false,
    ['verify'],
  );
  if (
    !(await crypto.subtle.verify(
      { name: 'ECDSA', hash: 'SHA-256' },
      key,
      sig,
      prefixed('tlbx-link/v3/invite|', grant),
    ))
  )
    throw new Error();
}

function drawCode(canvas: HTMLCanvasElement, token: string): void {
  const code = qrcode(0, 'M');
  code.addData(token, 'Byte');
  code.make();
  const count = code.getModuleCount();
  const context = canvas.getContext('2d');
  if (!context) throw new Error();
  // Four clear modules on each edge. Integer module sizes keep dense Link invites sharp.
  const scale = Math.max(3, Math.floor(620 / (count + 8)));
  canvas.width = canvas.height = (count + 8) * scale;
  context.fillStyle = '#fff';
  context.fillRect(0, 0, canvas.width, canvas.height);
  context.fillStyle = '#000';
  for (let row = 0; row < count; row++) {
    for (let col = 0; col < count; col++) {
      if (code.isDark(row, col))
        context.fillRect((col + 4) * scale, (row + 4) * scale, scale, scale);
    }
  }
}

export function openMobilePairing(serverUrl: string, scopeId: string): void {
  const dialog = document.querySelector<HTMLDialogElement>('#link-mobile');
  const setup = document.getElementById('link-mobile-setup');
  const portal = document.querySelector<HTMLAnchorElement>('#link-mobile-portal');
  const paste = document.querySelector<HTMLButtonElement>('#link-mobile-paste');
  const close = document.getElementById('link-mobile-close');
  const status = document.getElementById('link-mobile-status');
  const canvas = document.querySelector<HTMLCanvasElement>('#link-mobile-qr');
  if (!dialog || dialog.open || !setup || !portal || !paste || !close || !status || !canvas) return;

  const origin = new URL(serverUrl).origin;
  portal.href = origin;
  const controller = new AbortController();
  const { signal } = controller;
  let timer: number | undefined;
  const clear = (): void => {
    window.clearTimeout(timer);
    canvas.width = canvas.height = 0;
    canvas.hidden = status.hidden = true;
    status.textContent = '';
    setup.hidden = false;
    paste.disabled = false;
  };
  const error = (key: string): void => {
    if (signal.aborted) return;
    clear();
    status.dataset.tone = 'error';
    status.textContent = t(key);
    status.hidden = false;
  };
  const expire = (): void => {
    error('link.mobile.expired');
  };

  const active = (): boolean => !signal.aborted && dialog.open;
  const display = async (input: string): Promise<void> => {
    if (!active() || setup.hidden || paste.disabled) return;
    paste.disabled = true;
    try {
      const token = input.trim();
      const until = await expiration(token, origin, scopeId);
      if (!active()) return;
      if (until <= Date.now()) {
        expire();
        return;
      }
      drawCode(canvas, token);
      status.dataset.tone = 'info';
      status.textContent = t('link.mobile.scan');
      setup.hidden = true;
      canvas.hidden = status.hidden = false;
      close.focus();
      timer = window.setTimeout(expire, until - Date.now());
    } catch {
      error('link.mobile.invalid');
    }
  };
  const readClipboard = async (): Promise<void> => {
    try {
      await display(await navigator.clipboard.readText());
    } catch {
      error('link.mobile.keyboard');
    }
  };
  paste.addEventListener(
    'click',
    () => {
      void readClipboard();
    },
    { signal },
  );
  window.addEventListener(
    'paste',
    (event) => {
      if (!active()) return;
      event.stopPropagation();
      event.preventDefault();
      void display(event.clipboardData?.getData('text/plain') ?? '');
    },
    { signal, capture: true },
  );
  const dismiss = (): void => {
    dialog.close();
  };
  const release = registerBackButtonLayer(dismiss);
  close.addEventListener('click', dismiss, { signal });
  window.addEventListener('pagehide', dismiss, { signal });
  document.addEventListener(
    'visibilitychange',
    () => {
      if (document.hidden && !canvas.hidden) dismiss();
    },
    { signal },
  );
  dialog.addEventListener(
    'close',
    () => {
      controller.abort();
      release();
      clear();
    },
    { once: true },
  );
  dialog.showModal();
  paste.focus();
}
