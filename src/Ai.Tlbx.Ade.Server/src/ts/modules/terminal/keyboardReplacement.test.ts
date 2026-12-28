import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import {
  openKeyboardReplacement,
  returnToNativeKeyboard,
  getKeyboardReplacementHeight,
} from './keyboardReplacement';
it('expires a failed native keyboard handoff without closing a later replacement', () => {
  vi.useFakeTimers();
  vi.stubGlobal('document', {
    body: { classList: { contains: () => false, add: vi.fn(), remove: vi.fn() } },
  });
  vi.stubGlobal(
    'window',
    Object.assign(new EventTarget(), {
      innerHeight: 800,
      innerWidth: 400,
      setTimeout,
      clearTimeout,
    }),
  );
  openKeyboardReplacement();
  returnToNativeKeyboard();
  vi.advanceTimersByTime(1100);
  expect(getKeyboardReplacementHeight(800, 400)).toBeNull();
  openKeyboardReplacement();
  returnToNativeKeyboard();
  openKeyboardReplacement();
  vi.advanceTimersByTime(1100);
  expect(getKeyboardReplacementHeight(800, 400)).toBe(480);
});
