import RFB from '@novnc/novnc';
import type { DesktopClient, DesktopLogin } from './desktop';

export const connect: DesktopClient = async ({
  host,
  url,
  signal,
  credentials,
  loginFailed,
  connected,
}) => {
  const viewer = new RFB(host, url);
  viewer.background = '#000';
  viewer.scaleViewport = true;
  // The Mac's raw framebuffer may omit the pointer. Keep a local cursor
  // visible until the server supplies its own cursor shape.
  viewer.showDotCursor = new URL(url, location.href).searchParams.has('viewWidth');
  // Follow the rendered host, not keyboard focus. A split pane can stay
  // visible while another session is active, and desktops can change parents.
  const updateVisibility = (): void => {
    viewer.updatesPaused = document.hidden || !host.clientWidth || !host.clientHeight;
  };
  const size = new ResizeObserver(updateVisibility);
  size.observe(host);
  document.addEventListener('visibilitychange', updateVisibility, { signal });
  signal.addEventListener(
    'abort',
    () => {
      size.disconnect();
    },
    { once: true },
  );
  updateVisibility();

  await new Promise<void>((resolve, reject) => {
    // noVNC retains and mutates the object it receives. Keep it separate from
    // the optional vault write and release the password when negotiation ends.
    let submitted: DesktopLogin | undefined;
    const clearCredentials = (): void => {
      if (!submitted) return;
      submitted.username = '';
      submitted.password = '';
      submitted = undefined;
    };
    const abort = (): void => {
      clearCredentials();
      viewer.disconnect();
      resolve();
    };
    signal.addEventListener('abort', abort, { once: true });
    viewer.addEventListener('connect', () => {
      clearCredentials();
      connected({ updateVisibility });
    });
    viewer.addEventListener('disconnect', () => {
      clearCredentials();
      signal.removeEventListener('abort', abort);
      resolve();
    });
    viewer.addEventListener('securityfailure', loginFailed);
    // Apple Remote Desktop can prompt again when its challenge arrives while the form is open.
    let credentialsPending = false;
    viewer.addEventListener('credentialsrequired', (event) => {
      if (credentialsPending || signal.aborted) return;
      const { types } = (event as CustomEvent<{ types: string[] }>).detail;
      if (types.some((type) => type !== 'username' && type !== 'password')) {
        reject(new Error('Unsupported VNC authentication'));
        return;
      }
      credentialsPending = true;
      void credentials(types.includes('username'))
        .then((data) => {
          credentialsPending = false;
          if (signal.aborted) return;
          submitted = { username: data.username, password: data.password };
          viewer.sendCredentials(submitted);
        })
        .catch(reject);
    });
  });
};
