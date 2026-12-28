/**
 * File Viewer Image View
 *
 * Interactive pan/zoom surface for image previews in the file viewer modal
 * and dock. Mouse wheel and trackpad pinch zoom anchor on the cursor,
 * pointer drag pans, two touch pointers pinch-zoom around the gesture
 * midpoint, and double click/tap toggles between fit and pixel zoom.
 * The transform math is exported as pure helpers for tests.
 */

import { t } from '../i18n';
import { loadAnnotationImageUrl } from '../smartInput/imageAnnotation';
import { annotationPoint, type AnnotationPoint } from '../smartInput/imageAnnotationModel';
import {
  createImageAnnotationLayer,
  createHudIconButton as createHudButton,
} from './imageAnnotationLayer';
import { addImageActions, addImageNavigation } from './imageControls';
import type { FileViewLoad } from './loadState';

export interface ViewTransform {
  scale: number;
  tx: number;
  ty: number;
}

export interface ViewGeometry {
  viewWidth: number;
  viewHeight: number;
  imageWidth: number;
  imageHeight: number;
}

export const MAX_ZOOM_SCALE = 16;
export const ZOOM_STEP_FACTOR = 1.5;
const WHEEL_ZOOM_SENSITIVITY = 0.0022;
const PIXELATED_MIN_SCALE = 3;
const TAP_MAX_TRAVEL_PX = 12;
const DOUBLE_TAP_MAX_DELAY_MS = 350;
const DOUBLE_TAP_MAX_DISTANCE_PX = 24;

export function computeFitScale(geometry: ViewGeometry): number {
  if (
    geometry.viewWidth <= 0 ||
    geometry.viewHeight <= 0 ||
    geometry.imageWidth <= 0 ||
    geometry.imageHeight <= 0
  ) {
    return 1;
  }
  return Math.min(
    geometry.viewWidth / geometry.imageWidth,
    geometry.viewHeight / geometry.imageHeight,
    1,
  );
}

export function clampTransform(transform: ViewTransform, geometry: ViewGeometry): ViewTransform {
  const width = geometry.imageWidth * transform.scale;
  const height = geometry.imageHeight * transform.scale;
  const tx =
    width <= geometry.viewWidth
      ? (geometry.viewWidth - width) / 2
      : Math.min(0, Math.max(geometry.viewWidth - width, transform.tx));
  const ty =
    height <= geometry.viewHeight
      ? (geometry.viewHeight - height) / 2
      : Math.min(0, Math.max(geometry.viewHeight - height, transform.ty));
  return { scale: transform.scale, tx, ty };
}

export function fitTransform(geometry: ViewGeometry): ViewTransform {
  return clampTransform({ scale: computeFitScale(geometry), tx: 0, ty: 0 }, geometry);
}

export function zoomAtPoint(
  current: ViewTransform,
  targetScale: number,
  anchorX: number,
  anchorY: number,
  geometry: ViewGeometry,
): ViewTransform {
  const scale = Math.min(Math.max(targetScale, computeFitScale(geometry)), MAX_ZOOM_SCALE);
  const imageX = (anchorX - current.tx) / current.scale;
  const imageY = (anchorY - current.ty) / current.scale;
  return clampTransform(
    { scale, tx: anchorX - imageX * scale, ty: anchorY - imageY * scale },
    geometry,
  );
}

export function panBy(
  current: ViewTransform,
  dx: number,
  dy: number,
  geometry: ViewGeometry,
): ViewTransform {
  return clampTransform(
    { scale: current.scale, tx: current.tx + dx, ty: current.ty + dy },
    geometry,
  );
}

export interface PinchBaseline {
  view: ViewTransform;
  midX: number;
  midY: number;
  distance: number;
}

export function pinchTransform(
  baseline: PinchBaseline,
  midX: number,
  midY: number,
  distance: number,
  geometry: ViewGeometry,
): ViewTransform {
  if (baseline.distance <= 0) {
    return clampTransform(baseline.view, geometry);
  }
  const scale = Math.min(
    Math.max(baseline.view.scale * (distance / baseline.distance), computeFitScale(geometry)),
    MAX_ZOOM_SCALE,
  );
  const imageX = (baseline.midX - baseline.view.tx) / baseline.view.scale;
  const imageY = (baseline.midY - baseline.view.ty) / baseline.view.scale;
  return clampTransform({ scale, tx: midX - imageX * scale, ty: midY - imageY * scale }, geometry);
}

export function normalizeWheelDeltaY(deltaY: number, deltaMode: number): number {
  if (deltaMode === 1) {
    return deltaY * 16;
  }
  if (deltaMode === 2) {
    return deltaY * 800;
  }
  return deltaY;
}

export function wheelZoomScale(currentScale: number, normalizedDeltaY: number): number {
  return currentScale * Math.exp(-normalizedDeltaY * WHEEL_ZOOM_SENSITIVITY);
}

export function doubleTapTargetScale(currentScale: number, fitScale: number): number {
  const atFit = currentScale <= fitScale * 1.01;
  if (!atFit) {
    return fitScale;
  }
  return fitScale < 0.995 ? 1 : Math.min(2, MAX_ZOOM_SCALE);
}

interface TrackedPointer {
  x: number;
  y: number;
  startX: number;
  startY: number;
  pinched: boolean;
}

function createHudDivider(): HTMLSpanElement {
  const divider = document.createElement('span');
  divider.className = 'file-viewer-hud-divider';
  divider.setAttribute('aria-hidden', 'true');
  return divider;
}

function printLoadedImage(img: HTMLImageElement, viewUrl: string, rotation: number): void {
  let src = viewUrl;
  let cssRotation = rotation;
  if (rotation !== 0 && img.naturalWidth > 0 && img.naturalHeight > 0) {
    try {
      const canvas = document.createElement('canvas');
      const swapped = rotation % 180 !== 0;
      canvas.width = swapped ? img.naturalHeight : img.naturalWidth;
      canvas.height = swapped ? img.naturalWidth : img.naturalHeight;
      const ctx = canvas.getContext('2d');
      if (ctx) {
        ctx.translate(canvas.width / 2, canvas.height / 2);
        ctx.rotate((rotation * Math.PI) / 180);
        ctx.drawImage(img, -img.naturalWidth / 2, -img.naturalHeight / 2);
        src = canvas.toDataURL('image/png');
        cssRotation = 0;
      }
    } catch {
      // Fall back to direct URL with CSS rotation if canvas export is unavailable.
    }
  }

  const frame = document.createElement('iframe');
  frame.setAttribute('aria-hidden', 'true');
  frame.style.position = 'fixed';
  frame.style.width = '0';
  frame.style.height = '0';
  frame.style.border = '0';
  frame.style.visibility = 'hidden';
  document.body.appendChild(frame);

  const cleanup = (): void => {
    frame.remove();
  };
  const fallbackTimer = window.setTimeout(cleanup, 60000);
  const finish = (): void => {
    window.clearTimeout(fallbackTimer);
    cleanup();
  };

  const doc = frame.contentDocument;
  const win = frame.contentWindow;
  if (!doc || !win) {
    finish();
    return;
  }

  const style = doc.createElement('style');
  style.textContent = `@page{margin:0}html,body{margin:0;padding:0;width:100%;height:100%;display:flex;align-items:center;justify-content:center;background:#fff}img{max-width:100%;max-height:100%;object-fit:contain;display:block;${cssRotation ? `transform:rotate(${cssRotation}deg)` : ''}}`;
  doc.head.appendChild(style);

  const printImg = doc.createElement('img');
  printImg.alt = img.alt;
  printImg.addEventListener(
    'load',
    () => {
      win.addEventListener('afterprint', finish, { once: true });
      win.focus();
      win.print();
    },
    { once: true },
  );
  printImg.addEventListener('error', finish, { once: true });
  printImg.src = src;
  doc.body.appendChild(printImg);
}

function stageToImagePoint(
  point: { x: number; y: number },
  view: ViewTransform,
  geometry: ViewGeometry,
  rotation: number,
  naturalWidth: number,
  naturalHeight: number,
  pressure: number,
): AnnotationPoint {
  const cx = view.tx + (geometry.imageWidth * view.scale) / 2;
  const cy = view.ty + (geometry.imageHeight * view.scale) / 2;
  const rx = (point.x - cx) / view.scale;
  const ry = (point.y - cy) / view.scale;
  const rad = (-rotation * Math.PI) / 180;
  const cos = Math.cos(rad);
  const sin = Math.sin(rad);
  return annotationPoint(
    rx * cos - ry * sin + naturalWidth / 2,
    rx * sin + ry * cos + naturalHeight / 2,
    pressure,
    { left: 0, top: 0, width: naturalWidth, height: naturalHeight },
  );
}

export function createImageView(
  viewUrl: string,
  fileName: string,
  load: FileViewLoad,
  images: readonly string[] | Promise<readonly string[]>,
  open: (path: string, paths: readonly string[]) => void,
): HTMLElement {
  const stage = document.createElement('div');
  stage.className = 'file-viewer-image-stage';

  const img = document.createElement('img');
  img.className = 'file-viewer-image';
  img.alt = fileName;
  img.draggable = false;
  img.decoding = 'async';
  img.style.visibility = 'hidden';

  const annotationLayer = createImageAnnotationLayer(stage);
  stage.tabIndex = -1;

  const hud = document.createElement('div');
  hud.className = 'file-viewer-zoom-hud';
  hud.inert = true;
  const zoomOutBtn = createHudButton('<path d="M3.5 8h9" />', t('fileViewer.zoomOut'));
  const levelBtn = document.createElement('button');
  levelBtn.type = 'button';
  levelBtn.className = 'file-viewer-zoom-level';
  levelBtn.title = t('fileViewer.zoomReset');
  levelBtn.setAttribute('aria-label', t('fileViewer.zoomReset'));
  levelBtn.textContent = '—';
  const zoomInBtn = createHudButton('<path d="M8 3.5v9M3.5 8h9" />', t('fileViewer.zoomIn'));
  const rotateLeftBtn = createHudButton(
    '<path d="M4.5 6H1.5V3" /><path d="M2 6a6 6 0 1 1 .8 4.8" />',
    t('fileViewer.rotateLeft'),
  );
  const rotateRightBtn = createHudButton(
    '<path d="M11.5 6h3V3" /><path d="M14 6a6 6 0 1 0-.8 4.8" />',
    t('fileViewer.rotateRight'),
  );
  const printBtn = createHudButton(
    '<path d="M4.5 5.5V2.25h7V5.5" /><rect x="2" y="5.5" width="12" height="5.5" rx="1.2" /><path d="M4.5 9.5h7v4.25h-7z" />',
    t('fileViewer.print'),
  );
  hud.append(
    zoomOutBtn,
    levelBtn,
    zoomInBtn,
    createHudDivider(),
    rotateLeftBtn,
    rotateRightBtn,
    createHudDivider(),
    printBtn,
    ...annotationLayer.hudElements,
  );
  hud.addEventListener('pointerdown', (e) => {
    e.stopPropagation();
  });
  hud.addEventListener('dblclick', (e) => {
    e.stopPropagation();
  });

  const allowPixelated = !fileName.toLowerCase().endsWith('.svg');
  let naturalWidth = 0;
  let naturalHeight = 0;
  let rotation = 0;
  let geometry: ViewGeometry = { viewWidth: 0, viewHeight: 0, imageWidth: 0, imageHeight: 0 };
  let view: ViewTransform = { scale: 1, tx: 0, ty: 0 };
  let loaded = false;
  let followFit = true;

  const syncRotatedGeometry = (): void => {
    const swapped = rotation % 180 !== 0;
    geometry = {
      ...geometry,
      imageWidth: swapped ? naturalHeight : naturalWidth,
      imageHeight: swapped ? naturalWidth : naturalHeight,
    };
  };

  const applyView = (next: ViewTransform): void => {
    view = next;
    const cx = view.tx + (geometry.imageWidth * view.scale) / 2;
    const cy = view.ty + (geometry.imageHeight * view.scale) / 2;
    img.style.transform =
      rotation === 0
        ? `translate(${view.tx}px, ${view.ty}px) scale(${view.scale})`
        : `translate(${cx}px, ${cy}px) rotate(${rotation}deg) scale(${view.scale}) translate(${-naturalWidth / 2}px, ${-naturalHeight / 2}px)`;
    img.classList.toggle(
      'file-viewer-image-pixelated',
      allowPixelated && view.scale >= PIXELATED_MIN_SCALE,
    );
    levelBtn.textContent = `${Math.round(view.scale * 100)}%`;
    followFit = view.scale <= computeFitScale(geometry) * 1.001;
    annotationLayer.syncOverlay(
      naturalWidth,
      naturalHeight,
      img.style.transform,
      img.style.visibility,
    );
  };

  const refreshGeometry = (): void => {
    const rect = stage.getBoundingClientRect();
    geometry = {
      viewWidth: rect.width,
      viewHeight: rect.height,
      imageWidth: geometry.imageWidth,
      imageHeight: geometry.imageHeight,
    };
  };

  const fitWhenMeasurable = (attempt: number): void => {
    if (load.signal.aborted) return;
    refreshGeometry();
    if ((geometry.viewWidth > 0 && geometry.viewHeight > 0) || attempt >= 20) {
      img.style.visibility = 'visible';
      applyView(fitTransform(geometry));
      return;
    }
    // setTimeout instead of requestAnimationFrame: layout retries must also run in background tabs
    setTimeout(() => {
      fitWhenMeasurable(attempt + 1);
    }, 40);
  };

  const handleLoad = (): void => {
    if (loaded) {
      return;
    }
    loaded = true;
    hud.inert = false;
    naturalWidth = img.naturalWidth > 0 ? img.naturalWidth : 512;
    naturalHeight = img.naturalHeight > 0 ? img.naturalHeight : 512;
    syncRotatedGeometry();
    img.style.width = `${naturalWidth}px`;
    img.style.height = `${naturalHeight}px`;
    fitWhenMeasurable(0);
  };

  img.addEventListener('load', handleLoad, { signal: load.signal });
  const showError = (): void => {
    const error = document.createElement('div');
    error.className = 'file-viewer-error';
    error.textContent = t('fileViewer.failedToLoadFile');
    hud.remove();
    stage.appendChild(error);
  };
  img.addEventListener('error', showError, { signal: load.signal });
  let objectUrl: string | null = null;

  const observer = new ResizeObserver(() => {
    if (!loaded) {
      return;
    }
    const keepFit = followFit;
    refreshGeometry();
    applyView(keepFit ? fitTransform(geometry) : clampTransform(view, geometry));
  });
  observer.observe(stage);
  load.signal.addEventListener(
    'abort',
    () => {
      observer.disconnect();
      img.removeAttribute('src');
      if (objectUrl) URL.revokeObjectURL(objectUrl);
      annotationLayer.canvas.width = annotationLayer.canvas.height = 0;
      stage.remove();
    },
    { once: true },
  );

  const localPoint = (e: { clientX: number; clientY: number }): { x: number; y: number } => {
    const rect = stage.getBoundingClientRect();
    return { x: e.clientX - rect.left, y: e.clientY - rect.top };
  };

  stage.addEventListener(
    'wheel',
    (e) => {
      if (!loaded) {
        return;
      }
      e.preventDefault();
      const point = localPoint(e);
      const target = wheelZoomScale(view.scale, normalizeWheelDeltaY(e.deltaY, e.deltaMode));
      applyView(zoomAtPoint(view, target, point.x, point.y, geometry));
    },
    { passive: false },
  );

  const pointers = new Map<number, TrackedPointer>();
  let pinchBaseline: PinchBaseline | null = null;
  let lastTapTime = 0;
  let lastTapX = 0;
  let lastTapY = 0;
  let suppressDblclickUntil = 0;

  const armPinch = (): void => {
    const values = [...pointers.values()];
    const a = values[0];
    const b = values[1];
    if (a === undefined || b === undefined) {
      return;
    }
    pinchBaseline = {
      view,
      midX: (a.x + b.x) / 2,
      midY: (a.y + b.y) / 2,
      distance: Math.hypot(a.x - b.x, a.y - b.y),
    };
    for (const pointer of pointers.values()) {
      pointer.pinched = true;
    }
  };

  const toggleZoom = (x: number, y: number): void => {
    const target = doubleTapTargetScale(view.scale, computeFitScale(geometry));
    applyView(zoomAtPoint(view, target, x, y, geometry));
  };

  let drawingPointerId: number | null = null;

  stage.addEventListener('pointerdown', (e) => {
    if (drawingPointerId !== null || !loaded || (e.pointerType === 'mouse' && e.button !== 0)) {
      return;
    }
    e.preventDefault();
    stage.focus({ preventScroll: true });
    try {
      stage.setPointerCapture(e.pointerId);
    } catch {
      // pointer already released before capture; pan still works while it hovers the stage
    }
    const point = localPoint(e);
    if (annotationLayer.isDrawingMode() && pointers.size === 0) {
      drawingPointerId = e.pointerId;
      annotationLayer.startStroke(
        stageToImagePoint(point, view, geometry, rotation, naturalWidth, naturalHeight, e.pressure),
      );
      return;
    }
    pointers.set(e.pointerId, {
      x: point.x,
      y: point.y,
      startX: point.x,
      startY: point.y,
      pinched: false,
    });
    if (pointers.size === 2) {
      armPinch();
    } else {
      pinchBaseline = null;
    }
    if (pointers.size === 1) {
      stage.classList.add('is-panning');
    }
  });

  stage.addEventListener('pointermove', (e) => {
    if (drawingPointerId === e.pointerId) {
      annotationLayer.extendStroke(
        stageToImagePoint(
          localPoint(e),
          view,
          geometry,
          rotation,
          naturalWidth,
          naturalHeight,
          e.pressure,
        ),
      );
      return;
    }
    const tracked = pointers.get(e.pointerId);
    if (!tracked) {
      return;
    }
    const point = localPoint(e);
    if (pointers.size === 2 && pinchBaseline) {
      tracked.x = point.x;
      tracked.y = point.y;
      const values = [...pointers.values()];
      const a = values[0];
      const b = values[1];
      if (a === undefined || b === undefined) {
        return;
      }
      applyView(
        pinchTransform(
          pinchBaseline,
          (a.x + b.x) / 2,
          (a.y + b.y) / 2,
          Math.hypot(a.x - b.x, a.y - b.y),
          geometry,
        ),
      );
    } else if (pointers.size === 1) {
      const dx = point.x - tracked.x;
      const dy = point.y - tracked.y;
      tracked.x = point.x;
      tracked.y = point.y;
      applyView(panBy(view, dx, dy, geometry));
    }
  });

  const finishDrawingPointer = (e: PointerEvent): boolean => {
    if (drawingPointerId !== e.pointerId) return false;
    drawingPointerId = null;
    if (stage.hasPointerCapture(e.pointerId)) stage.releasePointerCapture(e.pointerId);
    annotationLayer.endStroke();
    return true;
  };

  const releasePointer = (e: PointerEvent): void => {
    if (finishDrawingPointer(e)) return;
    const tracked = pointers.get(e.pointerId);
    if (!tracked) {
      return;
    }
    pointers.delete(e.pointerId);
    if (stage.hasPointerCapture(e.pointerId)) {
      stage.releasePointerCapture(e.pointerId);
    }
    if (pointers.size === 2) {
      armPinch();
    } else if (pointers.size < 2) {
      pinchBaseline = null;
    }
    if (pointers.size === 0) {
      stage.classList.remove('is-panning');
    }

    const point = localPoint(e);
    const isTap =
      e.type === 'pointerup' &&
      e.pointerType === 'touch' &&
      !tracked.pinched &&
      pointers.size === 0 &&
      Math.hypot(point.x - tracked.startX, point.y - tracked.startY) <= TAP_MAX_TRAVEL_PX;
    if (!isTap) {
      return;
    }

    const now = performance.now();
    const isDoubleTap =
      now - lastTapTime <= DOUBLE_TAP_MAX_DELAY_MS &&
      Math.hypot(point.x - lastTapX, point.y - lastTapY) <= DOUBLE_TAP_MAX_DISTANCE_PX;
    if (isDoubleTap) {
      lastTapTime = 0;
      suppressDblclickUntil = now + 700;
      toggleZoom(point.x, point.y);
    } else {
      lastTapTime = now;
      lastTapX = point.x;
      lastTapY = point.y;
    }
  };

  stage.addEventListener('pointerup', releasePointer);
  stage.addEventListener('pointercancel', releasePointer);
  stage.addEventListener('lostpointercapture', releasePointer);
  window.addEventListener(
    'blur',
    () => {
      const captured = [...pointers.keys()];
      if (drawingPointerId !== null) {
        captured.push(drawingPointerId);
        drawingPointerId = null;
        annotationLayer.endStroke();
      }
      pointers.clear();
      pinchBaseline = null;
      stage.classList.remove('is-panning');
      for (const id of captured) if (stage.hasPointerCapture(id)) stage.releasePointerCapture(id);
    },
    { signal: load.signal },
  );

  stage.addEventListener('dblclick', (e) => {
    if (!loaded || annotationLayer.isDrawingMode() || performance.now() < suppressDblclickUntil) {
      return;
    }
    e.preventDefault();
    const point = localPoint(e);
    toggleZoom(point.x, point.y);
  });

  const zoomFromCenter = (factor: number): void => {
    applyView(
      zoomAtPoint(
        view,
        view.scale * factor,
        geometry.viewWidth / 2,
        geometry.viewHeight / 2,
        geometry,
      ),
    );
  };

  zoomInBtn.addEventListener('click', () => {
    zoomFromCenter(ZOOM_STEP_FACTOR);
  });
  zoomOutBtn.addEventListener('click', () => {
    zoomFromCenter(1 / ZOOM_STEP_FACTOR);
  });
  levelBtn.addEventListener('click', () => {
    applyView(fitTransform(geometry));
  });

  const rotateBy = (delta: number): void => {
    if (!loaded) {
      return;
    }
    rotation = (rotation + delta + 360) % 360;
    syncRotatedGeometry();
    refreshGeometry();
    applyView(fitTransform(geometry));
  };

  rotateLeftBtn.addEventListener('click', () => {
    rotateBy(-90);
  });
  rotateRightBtn.addEventListener('click', () => {
    rotateBy(90);
  });
  printBtn.addEventListener('click', () => {
    if (!loaded) {
      return;
    }
    if (annotationLayer.hasStrokes()) {
      const composite = annotationLayer.renderComposite(img, rotation);
      if (composite) {
        printLoadedImage(img, composite.toDataURL('image/png'), 0);
        return;
      }
    }
    printLoadedImage(img, viewUrl, rotation);
  });

  addImageActions(hud, load, fileName, () => annotationLayer.renderComposite(img, rotation));
  stage.append(img, annotationLayer.canvas, hud);
  addImageNavigation(stage, load, images, open, annotationLayer);
  // Abort in-flight transfers on fast key repeats, including before the image has decoded.
  void loadAnnotationImageUrl(viewUrl, load.signal).then(
    (url) => {
      if (load.signal.aborted) URL.revokeObjectURL(url);
      else {
        objectUrl = url;
        img.src = url;
      }
    },
    () => {
      if (!load.signal.aborted) showError();
    },
  );
  return stage;
}
