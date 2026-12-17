import '@devolutions/iron-remote-desktop';
import type { UserInteraction } from '@devolutions/iron-remote-desktop';
import { Backend, init, credentialsCallback } from '@devolutions/iron-remote-desktop-rdp';
import type { DesktopClient } from './desktop';

let ready: Promise<void> | undefined;
export const connect: DesktopClient = async ({ host, url, signal, credentials, connected }) => {
  ready ??= init('error');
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
    .withDesktopSize(
      new Backend.DesktopSize(
        Math.max(800, Math.min(host.clientWidth, 2560)) & ~1,
        Math.max(600, Math.min(host.clientHeight, 1440)),
      ),
    );
  const pending = api.connect(builder.build());
  signal.addEventListener(
    'abort',
    () => {
      api.shutdown();
    },
    { once: true },
  );
  const session = await pending;
  if (signal.aborted) {
    api.shutdown();
    return;
  }
  api.setVisibility(true);
  connected();
  await session.run();
};
