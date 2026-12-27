import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { createImageView } from './imageView';
const layer = vi.hoisted(() => ({
  hudElements: [],
  canvas: {},
  isDrawingMode: () => true,
  startStroke: vi.fn(),
  endStroke: vi.fn(),
  syncOverlay: vi.fn(),
}));
vi.mock('../i18n', () => ({ t: String }));
vi.mock('../smartInput/imageAnnotation', () => ({
  loadAnnotationImageUrl: async () => 'blob:test',
}));
vi.mock('./imageControls', () => ({ addImageActions: vi.fn(), addImageNavigation: vi.fn() }));
vi.mock('./imageAnnotationLayer', () => ({
  createImageAnnotationLayer: () => layer,
  createHudIconButton: () => new EventTarget(),
}));
it('draws with one pointer and ends a stroke on lost capture or blur', () => {
  const make = () =>
    Object.assign(new EventTarget(), {
      style: {},
      classList: { toggle: vi.fn(), add: vi.fn(), remove: vi.fn() },
      setAttribute: vi.fn(),
      append: vi.fn(),
      getBoundingClientRect: () => ({ left: 0, top: 0, width: 500, height: 500 }),
      focus: vi.fn(),
      hasPointerCapture: () => false,
      setPointerCapture: vi.fn(),
    });
  const img = make();
  vi.stubGlobal('window', new EventTarget());
  vi.stubGlobal('document', { createElement: (tag: string) => (tag === 'img' ? img : make()) });
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe() {}
    },
  );
  const stage = createImageView('url', 'pic.png', new AbortController() as never, [], vi.fn());
  img.dispatchEvent(new Event('load'));
  const pointer = (type: string, id: number) =>
    stage.dispatchEvent(
      Object.assign(new Event(type), { pointerId: id, clientX: 10, clientY: 5, pressure: 1 }),
    );
  pointer('pointerdown', 1);
  pointer('pointerdown', 2);
  expect(stage.setPointerCapture).toHaveBeenCalledTimes(1);
  pointer('lostpointercapture', 1);
  pointer('pointerdown', 3);
  window.dispatchEvent(new Event('blur'));
  expect(layer.startStroke).toHaveBeenCalledTimes(2);
  expect(layer.endStroke).toHaveBeenCalledTimes(2);
});
