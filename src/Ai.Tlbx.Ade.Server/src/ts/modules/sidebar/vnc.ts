import RFB from '@novnc/novnc';
import type { DesktopClient } from './desktop';

export const connect: DesktopClient = async ({
  host,
  url,
  signal,
  credentials,
  loginFailed,
  connected,
}) => {
  const viewer = new RFB(host, url);
  viewer.scaleViewport = true;
  await new Promise<void>((resolve, reject) => {
    const abort = (): void => {
      viewer.disconnect();
      resolve();
    };
    signal.addEventListener('abort', abort, { once: true });
    viewer.addEventListener('connect', () => {
      connected();
    });
    viewer.addEventListener('disconnect', () => {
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
          if (!signal.aborted) viewer.sendCredentials(data);
        })
        .catch(reject);
    });
  });
};
