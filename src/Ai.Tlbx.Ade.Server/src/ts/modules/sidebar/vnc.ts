import RFB from '@novnc/novnc';
import type { DesktopClient } from './desktop';

export const connect: DesktopClient = async ({ host, url, signal, credentials, connected }) => {
  const viewer = new RFB(host, url);
  viewer.scaleViewport = true;
  await new Promise<void>((resolve, reject) => {
    signal.addEventListener(
      'abort',
      () => {
        viewer.disconnect();
        resolve();
      },
      { once: true },
    );
    viewer.addEventListener('connect', () => {
      connected();
    });
    viewer.addEventListener('disconnect', () => {
      resolve();
    });
    viewer.addEventListener('credentialsrequired', (event) => {
      const { types } = (event as CustomEvent<{ types: string[] }>).detail;
      if (types.some((type) => type !== 'username' && type !== 'password')) {
        reject(new Error('Unsupported VNC authentication'));
        return;
      }
      void credentials(types.includes('username'))
        .then((data) => {
          if (!signal.aborted) viewer.sendCredentials(data);
        })
        .catch(reject);
    });
  });
};
