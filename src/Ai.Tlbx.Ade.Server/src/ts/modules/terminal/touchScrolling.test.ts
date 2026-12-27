import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { initTouchScrolling, isTouchSelecting, teardownTouchScrolling } from './touchScrolling';
vi.mock('../touchController/detection', () => ({
  isTouchDevice: () => true,
  hasPrecisePointer: () => false,
}));
vi.mock('../comms/muxChannel', () => ({}));
it('cancels a long press on multi-touch and restores selection capture on blur', () => {
  vi.useFakeTimers();
  const overlay = Object.assign(new EventTarget(), {
    style: { pointerEvents: '' },
    remove: vi.fn(),
  });
  vi.stubGlobal('window', Object.assign(new EventTarget(), { setTimeout, clearTimeout }));
  vi.stubGlobal('document', Object.assign(new EventTarget(), { createElement: () => overlay }));
  vi.stubGlobal('MouseEvent', Event);
  vi.stubGlobal('navigator', {});
  initTouchScrolling(
    's',
    { rows: 10 } as never,
    { querySelector: () => new EventTarget(), appendChild: vi.fn() } as never,
  );
  const start = (touches: unknown[]) =>
    overlay.dispatchEvent(Object.assign(new Event('touchstart'), { touches }));
  start([{}]);
  start([{}, {}]);
  vi.advanceTimersByTime(600);
  expect(isTouchSelecting('s')).toBe(false);
  start([{}]);
  vi.advanceTimersByTime(600);
  expect(isTouchSelecting('s')).toBe(true);
  window.dispatchEvent(new Event('blur'));
  expect(isTouchSelecting('s')).toBe(false);
  expect(overlay.style.pointerEvents).toBe('');
  teardownTouchScrolling('s');
});
