import { t } from '../i18n';
import { MAX_APP_SERVER_CONTROL_IMAGE_BYTES } from '../smartInput/appServerControlAttachments';
import { normalizeLauncherPathKey } from '../filePaths';
import { createHudIconButton, type ImageAnnotationLayer } from './imageAnnotationLayer';
import type { FileViewLoad } from './loadState';

function imageBlob(canvas: HTMLCanvasElement, type = 'image/png', quality?: number): Promise<Blob> {
  return new Promise((resolve, reject) => {
    canvas.toBlob(
      (blob) => {
        if (blob) resolve(blob);
        else reject(new Error(t('smartInput.richImageFailed')));
      },
      type,
      quality,
    );
  });
}

export function addImageActions(
  hud: HTMLElement,
  load: FileViewLoad,
  name: string,
  render: () => HTMLCanvasElement | null,
): void {
  const copy = createHudIconButton(
    '<rect x="5.5" y="5.5" width="8" height="9" rx="1.5"/><path d="M10.5 3V2.5a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v7a1 1 0 0 0 1 1"/>',
    t('fileViewer.clipboard'),
  );
  copy.classList.add('file-viewer-image-copy');
  const attach = createHudIconButton(
    '<path d="M14 9.5a2 2 0 0 1-2 2H7l-4 3v-3a2 2 0 0 1-1-2V4a2 2 0 0 1 2-2h8a2 2 0 0 1 2 2zM5.5 6.75h5M8 4.25v5"/>',
    t('fileViewer.sendToChat'),
  );
  for (const button of [copy, attach]) {
    const label = document.createElement('span');
    label.textContent = button.title;
    button.append(label);
  }
  const status = document.createElement('span');
  status.className = 'file-viewer-image-status';
  status.setAttribute('role', 'status');
  hud.append(copy, attach, status);
  let timer: number | undefined;
  const report = (message: string): void => {
    window.clearTimeout(timer);
    status.textContent = message;
    timer = window.setTimeout(() => {
      status.textContent = '';
    }, 3200);
  };
  copy.onclick = async () => {
    copy.disabled = true;
    try {
      const canvas = render();
      if (!canvas) throw new Error();
      // Start the write within the click's user activation, including on Safari.
      await navigator.clipboard.write([new ClipboardItem({ 'image/png': imageBlob(canvas) })]);
      report(t('trust.copied'));
    } catch {
      report(t('git.copyFailed'));
    } finally {
      copy.disabled = false;
    }
  };
  attach.onclick = async () => {
    attach.disabled = true;
    try {
      if (!load.sessionId) throw new Error(t('fileViewer.noChat'));
      const canvas = render();
      if (!canvas) throw new Error(t('smartInput.richImageFailed'));
      // A full-resolution camera photo can expand well past the chat limit as a PNG.
      let blob = await imageBlob(canvas);
      if (/\.(?:jpe?g|jfif|jpe)$/i.test(name)) {
        for (const quality of [0.94, 0.82]) {
          if (blob.size <= MAX_APP_SERVER_CONTROL_IMAGE_BYTES) break;
          blob = await imageBlob(canvas, 'image/jpeg', quality);
        }
      }
      if (blob.size > MAX_APP_SERVER_CONTROL_IMAGE_BYTES)
        throw new Error(t('smartInput.imageTooLarge'));
      const extension = blob.type === 'image/jpeg' ? 'jpg' : 'png';
      const file = new File([blob], `${name.replace(/\.[^.]+$/, '')}-edited.${extension}`, {
        type: blob.type,
      });
      const { attachViewerImage } = await import('../smartInput/smartInput');
      await attachViewerImage(load.sessionId, file, load.path);
      report(t('fileViewer.attached'));
    } catch (error) {
      report(error instanceof Error ? error.message : t('smartInput.attachmentUploadFailed'));
    } finally {
      attach.disabled = false;
    }
  };
}

const backwards = new Set(['ArrowLeft', 'ArrowUp', 'PageUp']);
const forwards = new Set(['ArrowRight', 'ArrowDown', 'PageDown']);

export function addImageNavigation(
  stage: HTMLElement,
  load: FileViewLoad,
  images: readonly string[] | Promise<readonly string[]>,
  open: (path: string, paths: readonly string[]) => void,
  layer: ImageAnnotationLayer,
): void {
  const previous = createHudIconButton('<path d="M10 3 5 8l5 5"/>', t('fileViewer.previousImage'));
  const next = createHudIconButton('<path d="m6 3 5 5-5 5"/>', t('fileViewer.nextImage'));
  void Promise.resolve(images).then((paths) => {
    if (!load.isActive() || paths.length < 2) return;
    let index = paths.indexOf(load.path);
    if (index < 0) {
      const key = normalizeLauncherPathKey(load.path);
      index = paths.findIndex((path) => normalizeLauncherPathKey(path) === key);
    }
    if (index < 0) return;
    previous.classList.add('file-viewer-image-previous');
    next.classList.add('file-viewer-image-next');
    const count = `${index + 1} / ${paths.length}`;
    previous.title += ` · ${count}`;
    next.title += ` · ${count}`;
    previous.hidden = previous.disabled = index === 0;
    next.hidden = next.disabled = index === paths.length - 1;
    const before = paths[index - 1],
      after = paths[index + 1];
    if (before)
      previous.onclick = () => {
        open(before, paths);
      };
    if (after)
      next.onclick = () => {
        open(after, paths);
      };
    for (const control of [previous, next]) {
      control.classList.add('file-viewer-image-arrow');
      control.addEventListener('pointerdown', (event) => {
        event.stopPropagation();
      });
      control.addEventListener('dblclick', (event) => {
        event.stopPropagation();
      });
    }
    stage.append(previous, next);
    let hide: number | undefined;
    const reveal = (): void => {
      stage.classList.add('show-image-arrows');
      window.clearTimeout(hide);
      hide = window.setTimeout(() => {
        stage.classList.remove('show-image-arrows');
      }, 1600);
    };
    stage.addEventListener('pointermove', (event) => {
      if (!event.buttons && event.pointerType !== 'touch') reveal();
    });
    stage.addEventListener('pointerup', (event) => {
      if (event.pointerType === 'touch' && !layer.isDrawingMode()) reveal();
    });
    stage.addEventListener('pointerleave', (event) => {
      if (event.pointerType === 'mouse') stage.classList.remove('show-image-arrows');
    });
    load.signal.addEventListener(
      'abort',
      () => {
        window.clearTimeout(hide);
      },
      { once: true },
    );
  });
  document.addEventListener(
    'keydown',
    (event) => {
      if (!ownsImageKeys(stage, event)) return;
      if (
        (event.ctrlKey || event.metaKey) &&
        event.key.toLowerCase() === 'z' &&
        layer.hasStrokes()
      ) {
        event.preventDefault();
        layer.undo();
      } else if (
        !event.ctrlKey &&
        !event.metaKey &&
        (backwards.has(event.key) || forwards.has(event.key))
      ) {
        const button = backwards.has(event.key) ? previous : next;
        if (!button.isConnected) return;
        event.preventDefault();
        event.stopPropagation();
        button.click();
      }
    },
    { signal: load.signal, capture: true },
  );
}

function ownsImageKeys(stage: HTMLElement, event: KeyboardEvent): boolean {
  if (
    event.defaultPrevented ||
    event.altKey ||
    event.shiftKey ||
    !stage.isConnected ||
    document.querySelector('.modal-overlay, .file-unsaved-overlay')
  )
    return false;
  const target = event.target;
  if (
    !(target instanceof HTMLElement) ||
    target.isContentEditable ||
    target.closest('input, textarea, select')
  )
    return false;
  const modal = document.querySelector('#file-viewer-modal:not(.hidden)');
  if (modal) return modal.contains(stage);
  return (
    stage.contains(target) ||
    (target === document.body &&
      !!stage.closest('.file-browser[data-file-pane="detail"]') &&
      stage.getClientRects().length > 0) ||
    !!stage.closest('.file-gallery-detail, .file-browser-preview')?.contains(target)
  );
}
