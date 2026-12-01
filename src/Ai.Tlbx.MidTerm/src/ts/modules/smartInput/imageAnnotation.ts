import { t } from '../i18n';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import {
  annotationHasChanges,
  annotationPoint,
  drawAnnotationStroke,
  undoAnnotationStroke,
  type AnnotationStroke,
} from './imageAnnotationModel';

export interface ImageAnnotationOptions {
  src: string;
  name: string;
  signal?: AbortSignal;
  closed?: () => void;
  save: (file: File, signal: AbortSignal) => Promise<void>;
}

const PEN_ICON_SVG =
  '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M11.6 2.4l2 2L5.5 12.5l-3 .9.9-3z"/></svg>';
const UNDO_ICON_SVG =
  '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3.5 6.5h6.2a3.3 3.3 0 1 1 0 6.6H7.2"/><path d="M6 4L3.5 6.5 6 9"/></svg>';

function button(label: string, action: () => void): HTMLButtonElement {
  const element = document.createElement('button');
  element.type = 'button';
  element.className = 'btn-secondary';
  element.textContent = label;
  element.addEventListener('click', action);
  return element;
}

function createIconButton(
  svg: string,
  label: string,
  className: string,
  action: () => void,
): HTMLButtonElement {
  const element = document.createElement('button');
  element.type = 'button';
  element.className = `btn-secondary ${className}`;
  element.title = label;
  element.setAttribute('aria-label', label);
  element.innerHTML = svg;
  element.addEventListener('click', action);
  return element;
}

function trapAnnotationFocus(event: KeyboardEvent, overlay: HTMLElement): void {
  if (event.key !== 'Tab') return;
  const controls = Array.from(
    overlay.querySelectorAll<HTMLElement>(
      'button:not(:disabled), input:not(:disabled):not([hidden]), [tabindex="0"]',
    ),
  );
  const first = controls[0];
  const last = controls[controls.length - 1];
  if (!first || !last) return;
  if (event.shiftKey && document.activeElement === first) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && document.activeElement === last) {
    event.preventDefault();
    first.focus();
  }
}

// Fetch the owned attachment bytes into this document's origin. Direct HTTP
// images taint the canvas in an opaque preview sandbox and cannot be exported.
export async function loadAnnotationImageUrl(src: string, signal: AbortSignal): Promise<string> {
  signal.throwIfAborted();
  const response = await fetch(src, { signal });
  if (!response.ok) throw new Error(t('smartInput.richImageFailed'));
  const blob = await response.blob();
  signal.throwIfAborted();
  return URL.createObjectURL(blob);
}

export function openImageAnnotation(options: ImageAnnotationOptions): void {
  if (options.signal?.aborted) return;
  const previousFocus =
    document.activeElement instanceof HTMLElement ? document.activeElement : null;
  const controller = new AbortController();
  const isClosed = (): boolean => controller.signal.aborted;
  const overlay = document.createElement('div');
  overlay.className = 'modal-overlay rich-image-annotation-overlay';
  const modal = document.createElement('div');
  modal.className = 'modal rich-image-annotation';
  modal.setAttribute('role', 'dialog');
  modal.setAttribute('aria-modal', 'true');
  modal.setAttribute('aria-label', options.name || t('smartInput.richAnnotate'));
  const title = document.createElement('h3');
  title.textContent = options.name || t('smartInput.richAnnotate');
  const header = document.createElement('div');
  header.className = 'modal-header';
  const toolbar = document.createElement('div');
  toolbar.className = 'rich-image-annotation-toolbar';
  const body = document.createElement('div');
  body.className = 'modal-body';
  const canvas = document.createElement('canvas');
  canvas.tabIndex = 0;
  canvas.setAttribute('aria-label', options.name);
  const status = document.createElement('div');
  status.className = 'rich-composer-error';
  status.setAttribute('role', 'status');
  const image = new Image();
  let imageUrl: string | null = null;
  let strokes: AnnotationStroke[] = [];
  let current: AnnotationStroke | null = null;
  let pointerId: number | null = null;
  let loaded = false;
  let saving = false;
  let drawMode = false;
  let revision = 0;
  let exported: { revision: number; file: File } | null = null;
  let releaseBack = (): void => {
    /* Registered after the modal is mounted. */
  };

  const close = (): void => {
    if (isClosed()) return;
    options.signal?.removeEventListener('abort', close);
    controller.abort();
    if (imageUrl) URL.revokeObjectURL(imageUrl);
    imageUrl = null;
    options.closed?.();
    releaseBack();
    overlay.remove();
    previousFocus?.focus({ preventScroll: true });
  };

  const closeAndCommitIfEdited = (): void => {
    if (saving) return;
    if (loaded && annotationHasChanges(strokes)) {
      void exportImage();
      return;
    }
    close();
  };

  const syncDrawModeUi = (): void => {
    penBtn.setAttribute('aria-pressed', drawMode ? 'true' : 'false');
    penBtn.classList.toggle('active', drawMode);
    canvas.dataset.drawMode = drawMode ? 'true' : 'false';
    color.hidden = !drawMode;
    width.hidden = !drawMode;
  };

  const undoLastStroke = (): void => {
    if (saving || strokes.length === 0) return;
    strokes = undoAnnotationStroke(strokes);
    revision++;
    redraw();
  };

  const redraw = (): void => {
    const context = canvas.getContext('2d');
    if (!context || !loaded) return;
    context.clearRect(0, 0, canvas.width, canvas.height);
    context.drawImage(image, 0, 0);
    for (const stroke of strokes) drawAnnotationStroke(context, stroke);
    if (current) drawAnnotationStroke(context, current);
    undo.disabled = saving || strokes.length === 0;
    doneBtn.disabled = saving;
    doneBtn.textContent = annotationHasChanges(strokes)
      ? t('smartInput.richSave')
      : t('dialog.close');
  };

  const penBtn = createIconButton(
    PEN_ICON_SVG,
    t('smartInput.richAnnotate'),
    'rich-image-annotation-pen-btn',
    () => {
      drawMode = !drawMode;
      syncDrawModeUi();
    },
  );
  const color = document.createElement('input');
  color.type = 'color';
  color.value = '#ff453a';
  color.setAttribute('aria-label', t('smartInput.richPenColor'));
  color.addEventListener('input', () => {
    drawMode = true;
    syncDrawModeUi();
  });
  const width = document.createElement('input');
  width.type = 'range';
  width.min = '1';
  width.max = '16';
  width.value = '3';
  width.setAttribute('aria-label', t('smartInput.richPenWidth'));
  width.addEventListener('input', () => {
    drawMode = true;
    syncDrawModeUi();
  });
  const undo = createIconButton(
    UNDO_ICON_SVG,
    t('smartInput.richUndo'),
    'rich-image-annotation-undo-btn',
    undoLastStroke,
  );
  undo.disabled = true;
  const doneBtn = button(t('dialog.close'), closeAndCommitIfEdited);

  toolbar.append(penBtn, color, width, undo, doneBtn);
  header.append(title, toolbar);
  syncDrawModeUi();
  body.append(canvas, status);
  modal.append(header, body);
  overlay.append(modal);
  document.body.appendChild(overlay);
  releaseBack = registerBackButtonLayer(closeAndCommitIfEdited);
  options.signal?.addEventListener('abort', close, { once: true });
  overlay.addEventListener('click', (event) => {
    if (event.target === overlay) closeAndCommitIfEdited();
  });
  overlay.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      closeAndCommitIfEdited();
      return;
    }
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'z') {
      event.preventDefault();
      undoLastStroke();
      return;
    }
    trapAnnotationFocus(event, overlay);
  });

  image.onload = () => {
    if (isClosed()) return;
    if (image.naturalWidth * image.naturalHeight > 32_000_000) {
      status.textContent = t('smartInput.imageTooLarge');
      return;
    }
    canvas.width = image.naturalWidth;
    canvas.height = image.naturalHeight;
    loaded = true;
    redraw();
  };
  image.onerror = () => {
    if (!isClosed()) status.textContent = t('smartInput.richImageFailed');
  };
  void loadAnnotationImageUrl(options.src, controller.signal)
    .then((url) => {
      if (isClosed()) {
        URL.revokeObjectURL(url);
        return;
      }
      imageUrl = url;
      image.src = url;
    })
    .catch(() => {
      if (!isClosed()) status.textContent = t('smartInput.richImageFailed');
    });
  penBtn.focus();

  canvas.addEventListener('pointerdown', (event) => {
    if (!drawMode || !loaded || saving || pointerId !== null) return;
    event.preventDefault();
    pointerId = event.pointerId;
    canvas.setPointerCapture(event.pointerId);
    current = {
      points: [
        annotationPoint(
          event.clientX,
          event.clientY,
          event.pressure,
          canvas.getBoundingClientRect(),
        ),
      ],
      color: color.value,
      width: Number(width.value) / Math.max(1, Math.min(canvas.clientWidth, canvas.clientHeight)),
    };
    redraw();
  });
  canvas.addEventListener('pointermove', (event) => {
    if (event.pointerId !== pointerId || !current) return;
    const coalesced =
      typeof event.getCoalescedEvents === 'function' ? event.getCoalescedEvents() : [];
    const events = coalesced.length ? coalesced : [event];
    for (const point of events)
      current.points.push(
        annotationPoint(
          point.clientX,
          point.clientY,
          point.pressure,
          canvas.getBoundingClientRect(),
        ),
      );
    redraw();
  });
  canvas.addEventListener('pointerup', (event) => {
    finishStroke(event, true);
  });
  canvas.addEventListener('pointercancel', (event) => {
    finishStroke(event, false);
  });
  canvas.addEventListener('lostpointercapture', (event) => {
    finishStroke(event, false);
  });

  function finishStroke(event: PointerEvent, keep: boolean): void {
    if (event.pointerId !== pointerId) return;
    if (current && keep) {
      current.points.push(
        annotationPoint(
          event.clientX,
          event.clientY,
          event.pressure,
          canvas.getBoundingClientRect(),
        ),
      );
      strokes.push(current);
      revision++;
    }
    current = null;
    pointerId = null;
    if (canvas.hasPointerCapture(event.pointerId)) canvas.releasePointerCapture(event.pointerId);
    redraw();
  }

  async function exportImage(): Promise<void> {
    if (!loaded || saving || current || isClosed()) return;
    if (!annotationHasChanges(strokes)) return;
    saving = true;
    doneBtn.disabled = true;
    penBtn.disabled = true;
    undo.disabled = true;
    color.disabled = true;
    width.disabled = true;
    status.textContent = t('smartInput.richSaving');
    try {
      if (exported?.revision !== revision) {
        const blob = await new Promise<Blob>((resolve, reject) => {
          canvas.toBlob((value) => {
            if (value) resolve(value);
            else reject(new Error(t('smartInput.richImageFailed')));
          }, 'image/png');
        });
        controller.signal.throwIfAborted();
        exported = {
          revision,
          file: new File([blob], `annotated-${crypto.randomUUID()}.png`, { type: 'image/png' }),
        };
      }
      controller.signal.throwIfAborted();
      await options.save(exported.file, controller.signal);
      if (!isClosed()) close();
    } catch (error) {
      if (!isClosed())
        status.textContent =
          error instanceof Error ? error.message : t('smartInput.richImageFailed');
    } finally {
      saving = false;
      doneBtn.disabled = false;
      penBtn.disabled = false;
      color.disabled = false;
      width.disabled = false;
      redraw();
    }
  }
}
