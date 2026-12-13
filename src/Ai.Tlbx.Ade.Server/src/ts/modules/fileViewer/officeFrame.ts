import { unzipSync } from 'fflate';

interface Payload {
  bytes: ArrayBuffer;
  loading: string;
  error: string;
  plus: string;
  minus: string;
  reset: string;
}
export function officeFrame(
  render: (
    bytes: ArrayBuffer,
    content: HTMLElement,
    bar: HTMLElement,
    error: string,
  ) => Promise<void>,
): void {
  const channel = new MessageChannel();
  const id = document.currentScript?.getAttribute('data-view');
  channel.port1.onmessage = (event: MessageEvent<Payload>) => {
    channel.port1.close();
    const { bytes, loading, error, plus, minus, reset } = event.data;
    const bar = document.createElement('nav');
    const main = document.createElement('main');
    const content = document.createElement('article');
    const status = document.createElement('span');
    status.textContent = loading;
    main.append(content);
    document.body.replaceChildren(bar, status, main);
    let zoom = 100;
    for (const [name, label, delta] of [
      [minus, '−', -10],
      [reset, '100%', 0],
      [plus, '+', 10],
    ] as const) {
      const button = document.createElement('button');
      button.title = name;
      button.textContent = label;
      button.onclick = () => {
        zoom = delta ? Math.max(30, Math.min(250, zoom + delta)) : 100;
        content.style.zoom = String(zoom) + '%';
      };
      bar.append(button);
    }
    document.addEventListener(
      'click',
      (e) => {
        if (e.target instanceof Element && e.target.closest('a')) e.preventDefault();
      },
      true,
    );
    void (async () => {
      // Inspect the central directory without allocating the decompressed entries.
      let expanded = 0;
      let count = 0;
      unzipSync(new Uint8Array(bytes), {
        filter: (entry) => {
          expanded += entry.originalSize;
          if (
            ++count > 4096 ||
            expanded > 96 * 1024 * 1024 ||
            entry.originalSize > 32 * 1024 * 1024
          )
            throw new Error();
          return false;
        },
      });
      if (!count) throw new Error();
      await render(bytes, content, bar, error);
      status.remove();
    })().catch(() => {
      document.body.textContent = error;
    });
  };
  parent.postMessage(id, '*', [channel.port2]);
}
