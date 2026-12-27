import { expect, it, vi } from 'vitest';
import { showBurstCursor, scheduleBurstCursorShow } from './cursorVisibility';
vi.mock('../../stores', () => ({
  $currentSettings: { get: () => ({ preserveTerminalCursorControl: false }) },
}));
it('ends local burst suppression independently of remote or synchronized cursor visibility', () => {
  vi.useFakeTimers();
  vi.stubGlobal('window', globalThis);
  try {
    const state = {
      burstCursorHidden: true,
      remoteCursorVisible: false,
      syncOutputCursorHidden: true,
    };
    showBurstCursor(state as never);
    expect(state.burstCursorHidden).toBe(false);
    state.burstCursorHidden = true;
    scheduleBurstCursorShow(state as never);
    vi.advanceTimersByTime(700);
    expect(state).toMatchObject({
      burstCursorHidden: false,
      remoteCursorVisible: false,
      syncOutputCursorHidden: true,
    });
  } finally {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  }
});
