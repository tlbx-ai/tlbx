import { t } from '../i18n';
import {
  annotationHasChanges,
  drawAnnotationStroke,
  undoAnnotationStroke,
  type AnnotationPoint,
  type AnnotationStroke,
} from '../smartInput/imageAnnotationModel';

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
  undo: () => void;
}

export function createHudIconButton(svgInner: string, label: string): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'file-viewer-zoom-btn';
  button.title = label;
  button.setAttribute('aria-label', label);
  button.innerHTML = `<svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${svgInner}</svg>`;
  return button;
}

function defaultStrokeWidth(naturalWidth: number, naturalHeight: number): number {
  const minSide = Math.min(naturalWidth, naturalHeight);
  return Math.max(4, Math.min(16, Math.round(minSide * 0.007)));
}

export function createImageAnnotationLayer(stage: HTMLElement): ImageAnnotationLayer {
  const canvas = document.createElement('canvas');
  canvas.className = 'file-viewer-annotation-canvas';
  canvas.style.visibility = 'hidden';

  const divider = document.createElement('span');
  divider.className = 'file-viewer-hud-divider';
  divider.setAttribute('aria-hidden', 'true');

  const penBtn = createHudIconButton(
    '<path d="M11.6 2.4a1.6 1.6 0 0 1 2.2 2.2L5.6 12.8l-3.1.8.8-3.1z" />',
    t('smartInput.richAnnotate'),
  );
  penBtn.setAttribute('aria-pressed', 'false');

  const colorSwatch = document.createElement('label');
  colorSwatch.className = 'file-viewer-draw-color-swatch';
  colorSwatch.title = t('smartInput.richPenColor');
  colorSwatch.hidden = true;
  const colorInput = document.createElement('input');
  colorInput.type = 'color';
  colorInput.value = '#ef4444';
  colorInput.setAttribute('aria-label', t('smartInput.richPenColor'));
  colorSwatch.appendChild(colorInput);

  const undoBtn = createHudIconButton(
    '<path d="M4.5 6.5H1.8V3.8" /><path d="M2 6.5a5.5 5.5 0 1 1 .8 4.4" />',
    t('smartInput.richUndo'),
  );
  undoBtn.disabled = true;
  undoBtn.hidden = true;

  let drawMode = false;
  let naturalWidth = 0;
  let naturalHeight = 0;
  let strokes: AnnotationStroke[] = [];
  let activeStroke: AnnotationStroke | null = null;

  const redraw = (): void => {
    if (canvas.width !== naturalWidth || canvas.height !== naturalHeight) {
      canvas.width = naturalWidth;
      canvas.height = naturalHeight;
    }
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    for (const stroke of strokes) drawAnnotationStroke(ctx, stroke);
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
    strokes = undoAnnotationStroke(strokes);
    activeStroke = null;
    redraw();
    syncControls();
  };

  penBtn.addEventListener('click', () => {
    drawMode = !drawMode;
    syncControls();
  });

  undoBtn.addEventListener('click', undo);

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
    if (strokes.length)
      ctx.drawImage(canvas, -naturalWidth / 2, -naturalHeight / 2, naturalWidth, naturalHeight);
    ctx.restore();
    return output;
  };

  return {
    canvas,
    hudElements: [divider, penBtn, colorSwatch, undoBtn],
    isDrawingMode: () => drawMode,
    hasStrokes: () => annotationHasChanges(strokes),
    syncOverlay: (w, h, transform, visibility) => {
      if (w > 0 && h > 0 && (naturalWidth !== w || naturalHeight !== h)) {
        naturalWidth = w;
        naturalHeight = h;
        canvas.style.width = `${w}px`;
        canvas.style.height = `${h}px`;
        if (strokes.length) redraw();
      }
      canvas.style.transform = transform;
      canvas.style.visibility = visibility;
    },
    startStroke: (point) => {
      if (naturalWidth <= 0 || naturalHeight <= 0) return;
      activeStroke = {
        color: colorInput.value,
        width:
          defaultStrokeWidth(naturalWidth, naturalHeight) / Math.min(naturalWidth, naturalHeight),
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
    undo,
  };
}
