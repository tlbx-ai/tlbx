import { ASSET_VERSION } from '../../constants';
import { t } from '../i18n';
import { wrapConnectWorkspaceUrl } from '../web/connectPreview';

export type OfficeKind = 'docx' | 'xlsx' | 'pptx';

export function createAudioView(url: string, signal: AbortSignal): HTMLElement {
  const box = document.createElement('div');
  box.className = 'file-viewer-audio';
  const player = document.createElement('audio');
  player.controls = true;
  player.preload = 'metadata';
  player.addEventListener('error', () => {
    if (!signal.aborted) box.textContent = t('fileViewer.failedToLoadFile');
  });
  signal.addEventListener(
    'abort',
    () => {
      player.pause();
      player.removeAttribute('src');
      player.load();
    },
    { once: true },
  );
  player.src = wrapConnectWorkspaceUrl(url);
  box.append(player);
  return box;
}

export function createOfficeView(
  kind: OfficeKind,
  url: string,
  className: string,
  signal: AbortSignal,
  size?: number | null,
): HTMLElement {
  const frame = document.createElement('iframe');
  frame.className = className;
  frame.title = kind.toUpperCase();
  frame.sandbox.add('allow-scripts');
  frame.referrerPolicy = 'no-referrer';
  const maxBytes = 32 * 1024 * 1024;
  const fail = (): void => {
    if (signal.aborted) return;
    const message = document.createElement('div');
    message.className = 'file-viewer-error';
    message.textContent = t('fileViewer.failedToLoadFile') + ' · ' + t('fileViewer.downloadHint');
    frame.replaceWith(message);
  };
  // Only the parent has access to the authenticated file endpoint.
  const src = wrapConnectWorkspaceUrl(
    '/js/office/' + kind + '.js?v=' + encodeURIComponent(ASSET_VERSION),
  );
  const script = document.createElement('script');
  script.src = src;
  // Sandboxed documents have an opaque origin. Bind transfers to the
  // specific renderer instance, even when docking reloads the iframe.
  script.dataset.view = crypto.randomUUID();
  window.addEventListener(
    'message',
    (event: MessageEvent<unknown>) => {
      const port = event.ports[0];
      if (!port || event.source !== frame.contentWindow || event.data !== script.dataset.view)
        return;
      void (async () => {
        if ((size ?? 0) > maxBytes) throw new Error();
        const response = await fetch(url, { signal });
        if (!response.ok || Number(response.headers.get('Content-Length')) > maxBytes)
          throw new Error();
        const bytes = await response.arrayBuffer();
        if (bytes.byteLength > maxBytes) throw new Error();
        if (signal.aborted || !frame.isConnected) return;
        port.postMessage(
          {
            bytes,
            loading: t('fileViewer.loading'),
            error: t('fileViewer.failedToLoadFile'),
            plus: t('fileViewer.zoomIn'),
            minus: t('fileViewer.zoomOut'),
            reset: t('fileViewer.zoomReset'),
          },
          [bytes],
        );
      })()
        .catch(fail)
        .finally(() => {
          port.close();
        });
    },
    { signal },
  );
  frame.srcdoc = `<!doctype html><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; img-src data: blob:; font-src data: blob:; base-uri 'none'; form-action 'none'"><style>
body{margin:0;background:#25272b;color:white;font:14px system-ui}
nav{display:flex;flex-wrap:wrap;gap:6px;align-items:center;padding:6px;background:#1a1b1f}
button,select{font:inherit;color:inherit;background:#363940;border:0;border-radius:4px;padding:4px 10px;max-width:50%}
button{cursor:pointer}
main{overflow:auto;flex:1;min-height:0}
body{display:flex;flex-direction:column;height:100vh}
article{color:#161616}
.docx-wrapper{background:transparent!important;padding:12px!important;align-items:safe center!important}
table.grid{border-collapse:separate;border-spacing:0;background:white;white-space:pre}
.grid :is(td,th){border:solid #ddd;border-width:0 1px 1px 0;padding:3px 6px;max-width:600px;overflow:hidden;text-overflow:ellipsis}.grid th{background:#eee;position:sticky;left:0;z-index:1}.grid thead th{top:0;z-index:2}
</style><body>…${script.outerHTML}`;
  return frame;
}
