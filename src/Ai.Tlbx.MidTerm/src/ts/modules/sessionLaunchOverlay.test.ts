import { beforeEach, describe, expect, it } from 'vitest';
import {
  formatLaunchDuration,
  getLaunchBestMs,
  recordLaunchTimingMs,
  resetLaunchOverlayStateForTests,
} from './sessionLaunchOverlay';

describe('sessionLaunchOverlay', () => {
  beforeEach(() => {
    const store = new Map<string, string>();
    Object.defineProperty(globalThis, 'window', {
      configurable: true,
      value: {
        localStorage: {
          getItem: (key: string) => store.get(key) ?? null,
          setItem: (key: string, value: string) => {
            store.set(key, value);
          },
          clear: () => {
            store.clear();
          },
        },
      },
    });
    resetLaunchOverlayStateForTests();
  });

  it('formats sub-second durations in ms and >= 1s in seconds', () => {
    expect(formatLaunchDuration(0)).toBe('0 ms');
    expect(formatLaunchDuration(248.4)).toBe('248 ms');
    expect(formatLaunchDuration(1000)).toBe('1.00s');
    expect(formatLaunchDuration(1425)).toBe('1.43s');
  });

  it('tracks personal best launch timings per provider', () => {
    expect(getLaunchBestMs('codex:agent')).toBeNull();

    const first = recordLaunchTimingMs('codex:agent', 820);
    expect(first).toEqual({ bestMs: 820, isNewBest: false });
    expect(getLaunchBestMs('codex:agent')).toBe(820);

    const slower = recordLaunchTimingMs('codex:agent', 950);
    expect(slower).toEqual({ bestMs: 820, isNewBest: false });

    const faster = recordLaunchTimingMs('codex:agent', 540);
    expect(faster).toEqual({ bestMs: 540, isNewBest: true });
    expect(getLaunchBestMs('codex:agent')).toBe(540);
  });
});
