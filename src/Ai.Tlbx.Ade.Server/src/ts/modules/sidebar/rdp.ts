import '@devolutions/iron-remote-desktop';
import type { IronError, UserInteraction } from '@devolutions/iron-remote-desktop';
import { Backend, init, credentialsCallback } from '@devolutions/iron-remote-desktop-rdp';
import type { DesktopClient } from './desktop';

let ready: Promise<void> | undefined;

function clampDesktopSize(host: HTMLElement): { width: number; height: number } {
  const width = Math.max(800, Math.min(Math.round(host.clientWidth) || 1280, 2560)) & ~1;
  const height = Math.max(600, Math.min(Math.round(host.clientHeight) || 720, 1440));
  return { width, height };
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
    case 1: // WrongPassword
      return 'RDP authentication failed (wrong password).';
    case 2: // LogonFailure
      return 'RDP logon failed (check username, domain, or password).';
    case 3: // AccessDenied
      return 'RDP access denied (user is not allowed to connect via Remote Desktop).';
    case 4: // RDCleanPath
      if (details?.wsaErrorCode === 10061) {
        return 'RDP port 3389 refused (enable Remote Desktop on this PC).';
      }
      if (details?.errorCode === 3) {
        return 'RDP security negotiation rejected by target PC.';
      }
      if (details?.tlsAlertCode !== undefined) {
        return `RDP TLS handshake failed (alert ${details.tlsAlertCode}).`;
      }
      return 'RDP proxy handshake failed (check that Remote Desktop is enabled on port 3389).';
    case 5: // ProxyConnect
      return 'Could not connect to tlbx RDP WebSocket endpoint.';
    case 6: // NegotiationFailure
      return 'RDP protocol negotiation failed with target PC.';
    default:
      return 'RDP connection failed.';
  }
}

export const connect: DesktopClient = async ({ host, url, signal, credentials, connected }) => {
  ready ??= init('warn');
  await ready;
  signal.throwIfAborted();
  const element = document.createElement('iron-remote-desktop');
  Object.assign(element, { module: Backend });
  const api = await new Promise<UserInteraction>((resolve, reject) => {
    signal.addEventListener(
      'abort',
      () => {
        reject(new Error('Closed'));
      },
      { once: true },
    );
    element.addEventListener(
      'ready',
      (event) => {
        resolve(
          (event as CustomEvent<{ irgUserInteraction: UserInteraction }>).detail.irgUserInteraction,
        );
      },
      { once: true },
    );
    host.append(element);
  });
  api.setEnableClipboard(false);
  api.setEnableAutoClipboard(false);
  signal.throwIfAborted();
  const initialSize = clampDesktopSize(host);
  const builder = api
    .configBuilder()
    .withDestination('127.0.0.1:3389')
    .withProxyAddress(url)
    .withAuthToken('tlbx')
    .withExtension(
      credentialsCallback(async () => {
        const login = await credentials(true);
        signal.throwIfAborted();
        const divider = login.username.indexOf('\\');
        if (divider < 1) return login;
        return {
          domain: login.username.slice(0, divider),
          username: login.username.slice(divider + 1),
          password: login.password,
        };
      }),
    )
    .withDesktopSize(new Backend.DesktopSize(initialSize.width, initialSize.height));

  let resizeTimer: number | undefined;
  let lastWidth = initialSize.width;
  let lastHeight = initialSize.height;
  const observer =
    typeof ResizeObserver === 'function'
      ? new ResizeObserver(() => {
          if (signal.aborted || host.clientWidth < 100 || host.clientHeight < 100) return;
          window.clearTimeout(resizeTimer);
          resizeTimer = window.setTimeout(() => {
            if (signal.aborted) return;
            const next = clampDesktopSize(host);
            if (next.width !== lastWidth || next.height !== lastHeight) {
              lastWidth = next.width;
              lastHeight = next.height;
              try {
                api.resize(next.width, next.height);
              } catch {
                // Ignore resize before session supports display control channel.
              }
            }
          }, 250);
        })
      : null;

  const cleanup = (): void => {
    window.clearTimeout(resizeTimer);
    observer?.disconnect();
  };

  signal.addEventListener(
    'abort',
    () => {
      cleanup();
      api.shutdown();
    },
    { once: true },
  );

  let caughtError: unknown = null;
  try {
    const session = await api.connect(builder.build());
    if (signal.aborted) {
      cleanup();
      api.shutdown();
      return;
    }
    api.setVisibility(true);
    observer?.observe(host);
    connected({
      ctrlAltDel: () => {
        api.ctrlAltDel();
      },
      resize: () => {
        if (host.clientWidth < 100 || host.clientHeight < 100) return;
        const next = clampDesktopSize(host);
        if (next.width !== lastWidth || next.height !== lastHeight) {
          lastWidth = next.width;
          lastHeight = next.height;
          try {
            api.resize(next.width, next.height);
          } catch {
            // Ignore resize if display control channel is unavailable.
          }
        }
      },
    });
    const termination = await session.run();
    const reason = termination.reason();
    if (reason) {
      caughtError = new Error(`RDP session ended: ${reason}`);
    }
  } catch (err) {
    caughtError = err;
  } finally {
    cleanup();
  }
  if (caughtError !== null) {
    if (isIronError(caughtError)) {
      throw new Error(formatIronError(caughtError));
    }
    if (caughtError instanceof Error) {
      throw caughtError;
    }
    throw new Error(typeof caughtError === 'string' ? caughtError : 'RDP connection failed.');
  }
};
