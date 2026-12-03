import { t } from '../i18n';

export interface ImageAnnotationLifecycle {
  commitIfEdited: () => Promise<void>;
  dispose: () => void;
}

export interface ImageAnnotationOptions {
  save: (file: File, signal: AbortSignal) => Promise<void>;
  closed?: () => void;
  signal?: AbortSignal;
  registerLifecycle?: (lifecycle: ImageAnnotationLifecycle) => void;
}

interface AnnotationPoint {
  x: number;
  y: number;
}

interface AnnotationStroke {
  color: string;
  width: number;
  points: AnnotationPoint[];
}

export interface ImageAnnotationLayer {
  canvas: HTMLCanvasElement;
  hudElements: HTMLElement[];
  isDrawingMode: () => boolean;
  hasStrokes: () => boolean;
  syncOverlay: (
    naturalWidth: number,
    naturalHeight: number,
    transform: string,
    visibility: string,
  ) => void;
  startStroke: (point: AnnotationPoint) => void;
  extendStroke: (point: AnnotationPoint) => void;
  endStroke: () => void;
  renderComposite: (img: HTMLImageElement, rotation: number) => HTMLCanvasElement | null;
  commitIfEdited: (img: HTMLImageElement, fileName: string, rotation: number) => Promise<void>;
  dispose: () => void;
}

function pngFileName(name: string): string {
  const base = name.replace(/\.[^.]+$/, '') || 'image';
  return `${base}.png`;
}

function createHudIconButton(svgInner: string, label: string): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'file-viewer-zoom-btn';
  button.title = label;
  button.setAttribute('aria-label', label);
  button.innerHTML = `<svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${svgInner}</svg>`;
  return button;
}

function drawStrokes(ctx: CanvasRenderingContext2D, strokes: readonly AnnotationStroke[]): void {
  ctx.clearRect(0, 0, ctx.canvas.width, ctx.canvas.height);
  for (const stroke of strokes) {
    const first = stroke.points[0];
    if (!first) continue;
    ctx.strokeStyle = stroke.color;
    ctx.fillStyle = stroke.color;
    ctx.lineWidth = stroke.width;
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';
    if (stroke.points.length === 1) {
      ctx.beginPath();
      ctx.arc(first.x, first.y, stroke.width / 2, 0, Math.PI * 2);
      ctx.fill();
      continue;
    }
    ctx.beginPath();
    ctx.moveTo(first.x, first.y);
    for (const point of stroke.points.slice(1)) {
      ctx.lineTo(point.x, point.y);
    }
    ctx.stroke();
  }
}

function defaultStrokeWidth(naturalWidth: number, naturalHeight: number): number {
  const minSide = Math.min(naturalWidth, naturalHeight);
  return Math.max(4, Math.min(16, Math.round(minSide * 0.007)));
}

export function createImageAnnotationLayer(
  stage: HTMLElement,
  options: ImageAnnotationOptions,
): ImageAnnotationLayer {
  const canvas = document.createElement('canvas');
  canvas.className = 'file-viewer-annotation-canvas';
  canvas.style.visibility = 'hidden';

  const divider = document.createElement('span');
  divider.className = 'file-viewer-hud-divider';
  divider.setAttribute('aria-hidden', 'true');

  const penBtn = createHudIconButton(
    '<path d="M11.6 2.4a1.6 1.6 0 0 1 2.2 2.2L5.6 12.8l-3.1.8.8-3.1z" />',
    t('smartInput.annotateImage'),
  );
  penBtn.setAttribute('aria-pressed', 'false');

  const colorSwatch = document.createElement('label');
  colorSwatch.className = 'file-viewer-draw-color-swatch';
  colorSwatch.title = t('smartInput.annotationColor');
  colorSwatch.hidden = true;
  const colorInput = document.createElement('input');
  colorInput.type = 'color';
  colorInput.value = '#ef4444';
  colorInput.setAttribute('aria-label', t('smartInput.annotationColor'));
  colorSwatch.appendChild(colorInput);

  const undoBtn = createHudIconButton(
    '<path d="M4.5 6.5H1.8V3.8" /><path d="M2 6.5a5.5 5.5 0 1 1 .8 4.4" />',
    t('smartInput.annotationUndo'),
  );
  undoBtn.disabled = true;
  undoBtn.hidden = true;

  let drawMode = false;
  let naturalWidth = 0;
  let naturalHeight = 0;
  let strokes: AnnotationStroke[] = [];
  let activeStroke: AnnotationStroke | null = null;
  let committed = false;
  let disposed = false;

  const redraw = (): void => {
    const ctx = canvas.getContext('2d');
    if (ctx) drawStrokes(ctx, strokes);
  };

  const syncControls = (): void => {
    penBtn.classList.toggle('is-active', drawMode);
    penBtn.setAttribute('aria-pressed', drawMode ? 'true' : 'false');
    stage.classList.toggle('is-drawing', drawMode);
    colorSwatch.hidden = !drawMode;
    undoBtn.hidden = !drawMode && strokes.length === 0;
    undoBtn.disabled = strokes.length === 0;
  };

  const undo = (): void => {
    if (strokes.length === 0) return;
    strokes = strokes.slice(0, -1);
    activeStroke = null;
    redraw();
    syncControls();
  };

  penBtn.addEventListener('click', () => {
    drawMode = !drawMode;
    syncControls();
  });

  undoBtn.addEventListener('click', undo);

  const onKeyDown = (event: KeyboardEvent): void => {
    if (disposed || strokes.length === 0) return;
    if ((event.ctrlKey || event.metaKey) && !event.shiftKey && event.key.toLowerCase() === 'z') {
      event.preventDefault();
      undo();
    }
  };
  document.addEventListener('keydown', onKeyDown);

  const renderComposite = (img: HTMLImageElement, rotation: number): HTMLCanvasElement | null => {
    if (naturalWidth <= 0 || naturalHeight <= 0) return null;
    const output = document.createElement('canvas');
    const swapped = rotation % 180 !== 0;
    output.width = swapped ? naturalHeight : naturalWidth;
    output.height = swapped ? naturalWidth : naturalHeight;
    const ctx = output.getContext('2d');
    if (!ctx) return null;
    ctx.save();
    ctx.translate(output.width / 2, output.height / 2);
    if (rotation !== 0) {
      ctx.rotate((rotation * Math.PI) / 180);
    }
    ctx.drawImage(img, -naturalWidth / 2, -naturalHeight / 2, naturalWidth, naturalHeight);
    ctx.drawImage(canvas, -naturalWidth / 2, -naturalHeight / 2, naturalWidth, naturalHeight);
    ctx.restore();
    return output;
  };

  const commitIfEdited = async (
    img: HTMLImageElement,
    fileName: string,
    rotation: number,
  ): Promise<void> => {
    if (committed || strokes.length === 0) return;
    const composite = renderComposite(img, rotation);
    if (!composite) return;
    committed = true;
    const blob = await new Promise<Blob | null>((resolve) => {
      composite.toBlob(resolve, 'image/png');
    });
    if (!blob) return;
    const file = new File([blob], pngFileName(fileName), { type: 'image/png' });
    const signal = options.signal ?? new AbortController().signal;
    await options.save(file, signal);
  };

  const dispose = (): void => {
    if (disposed) return;
    disposed = true;
    document.removeEventListener('keydown', onKeyDown);
    options.closed?.();
  };

  return {
    canvas,
    hudElements: [divider, penBtn, colorSwatch, undoBtn],
    isDrawingMode: () => drawMode,
    hasStrokes: () => strokes.length > 0,
    syncOverlay: (w, h, transform, visibility) => {
      if (w > 0 && h > 0 && (naturalWidth !== w || naturalHeight !== h)) {
        naturalWidth = w;
        naturalHeight = h;
        canvas.width = w;
        canvas.height = h;
        canvas.style.width = `${w}px`;
        canvas.style.height = `${h}px`;
        redraw();
      }
      canvas.style.transform = transform;
      canvas.style.visibility = visibility;
    },
    startStroke: (point) => {
      if (naturalWidth <= 0 || naturalHeight <= 0) return;
      activeStroke = {
        color: colorInput.value,
        width: defaultStrokeWidth(naturalWidth, naturalHeight),
        points: [point],
      };
      strokes = [...strokes, activeStroke];
      redraw();
      syncControls();
    },
    extendStroke: (point) => {
      if (!activeStroke) return;
      activeStroke.points.push(point);
      redraw();
    },
    endStroke: () => {
      activeStroke = null;
      syncControls();
    },
    renderComposite,
    commitIfEdited,
    dispose,
  };
}
