import {
  anchorDisclosureToggleInViewport,
  setHistoryScrollMode,
  resolveHistoryScrollMode,
} from './historyViewport';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  measureHistoryNavigatorRange,
  measureHistoryNavigatorAnchor,
  resolveCanonicalHistoryCount,
  resolveHistoryNavigatorGeometry,
  resolveHistoryNavigatorPointerIndex,
  shouldRefreshHistoryNavigatorFromScroll,
} from './historyNavigator';
import {
  createAgentHistoryRender,
  resolveHistoryNavigatorTarget,
  resolveHistoryRetainedWindowDescriptor,
  resolveMeasurementBrowseAnchorIndex,
  readHistoryNavigatorMapping,
  confirmHistoryReaderAnchor,
  prepareHistoryReaderResize,
  prepareHistoryViewportResize,
  recordHistoryReaderScroll,
  restorePendingHistoryAnchor,
  completeHistoryReaderMeasurements,
  syncHistoryMeasurementObserver,
} from './historyRender';
import type { SessionAppServerControlViewState } from './types';

vi.mock('../i18n', () => ({ t: (key: string) => key }));
vi.mock('./historyDom', () => ({
  isProposedPlanActionDisabled: vi.fn(),
  resolveToolCallOutputLineLimit: vi.fn(),
}));
vi.mock('./activationHelpers', () => ({ resolveHistoryBadgeLabel: vi.fn() }));

describe('confirmed reader anchors across post-reflow viewport notifications', () => {
  afterEach(() => vi.unstubAllGlobals());
  function readerFixture() {
    const viewport = {
      clientWidth: 1280,
      clientHeight: 671,
      scrollTop: 6904,
      scrollHeight: 8175,
      getBoundingClientRect: () => ({ top: 0, bottom: 671 }),
      scrollTo({ top }: { top: number }) {
        this.scrollTop = Math.min(top, this.scrollHeight - this.clientHeight);
      },
    };
    let rowTop = 6904 - 76.65625;
    let rowHeight = 900;
    const node = {
      isConnected: true,
      getBoundingClientRect: () => ({
        top: rowTop - viewport.scrollTop,
        bottom: rowTop - viewport.scrollTop + rowHeight,
      }),
    };
    const state = {
      historyViewport: viewport,
      historyViewportSize: { width: 1280, height: 671 },
      historyReaderAnchor: null,
      historyReaderResizeMeasurementPending: false,
      historyAutoScrollPinned: false,
      historyScrollMode: 'browse',
      historyPendingJumpTargetIndex: null,
      pendingHistoryPrependAnchor: null,
      pendingHistoryLayoutAnchor: null,
      historyEntries: [{ id: 'reader', order: 901 }],
      historyRenderedNodes: new Map([['reader', { node }]]),
      snapshot: { historyCount: 1345, historyWindowStart: 880, historyWindowEnd: 960 },
      historyNavigatorAnchorIndex: 901,
      historyLastUserScrollIntentAt: 0,
      historyLastUserScrollDirection: 0,
      panel: { querySelector: () => null },
    } as unknown as SessionAppServerControlViewState;
    const reflow = (width: number) => {
      viewport.clientWidth = width;
      viewport.scrollHeight = width === 1000 ? 8474 : 8175;
      rowTop = width === 1000 ? 6904 + 202.46875 : 6904 - 76.65625;
    };
    const restore = (
      key:
        'pendingHistoryPrependAnchor' | 'pendingHistoryLayoutAnchor' = 'pendingHistoryLayoutAnchor',
    ) => restorePendingHistoryAnchor(viewport as unknown as HTMLDivElement, state, key);
    confirmHistoryReaderAnchor(state);
    return {
      state,
      viewport,
      node,
      reflow,
      restore,
      offset: () => node.getBoundingClientRect().top,
      growRow: () => {
        rowHeight = 1800;
      },
      shiftRow: (delta: number) => {
        rowTop += delta;
      },
    };
  }

  it('disclosure browsing survives passive reflow at the live edge', () => {
    const { state } = readerFixture();
    setHistoryScrollMode(state, 'follow');
    const details = { closest: () => null } as unknown as HTMLDetailsElement;
    anchorDisclosureToggleInViewport(details, {} as HTMLElement, state, () => {
      expect(state.historyScrollMode).toBe('browse');
    });
    expect(state.historyAutoScrollPinned).toBe(false);
    expect(state.historyNavigatorMode).toBe('browse');
    expect(
      resolveHistoryScrollMode({
        previousMode: state.historyScrollMode,
        previous: null,
        current: { scrollTop: 90, scrollHeight: 100, clientHeight: 10 },
        userInitiated: false,
        pendingAnchorRestore: false,
      }),
    ).toBe('browse');
  });

  it('ends a placeholder-only measurement without confirming placeholder geometry', () => {
    const { state, reflow } = readerFixture();
    reflow(1000);
    prepareHistoryViewportResize(state);
    const previous = state.historyReaderAnchor;
    expect(state.historyReaderResizeMeasurementPending).toBe(true);
    completeHistoryReaderMeasurements(state, false);
    expect(state.historyReaderResizeMeasurementPending).toBe(false);
    expect(state.historyReaderAnchor).toBe(previous);
  });

  it('releases pending paging and measurements at zero height and retries at the same size', () => {
    const { state, viewport } = readerFixture();
    state.historyPendingViewportSnapshot = state.snapshot;
    state.historyReaderResizeMeasurementPending = true;
    viewport.clientHeight = 0;
    expect(prepareHistoryViewportResize(state)).toBe(false);
    expect(state.historyPendingViewportSnapshot).toBeNull();
    expect(state.historyViewportSyncPending).toBe(true);
    expect(state.historyReaderResizeMeasurementPending).toBe(false);
    viewport.clientHeight = 671;
    expect(prepareHistoryViewportResize(state)).toBe(true);
  });

  it('uses the confirmed partial row when the actual viewport RO planner sees shifted DOM', () => {
    const { state, viewport, reflow, restore, offset } = readerFixture();
    expect(state.historyReaderAnchor?.absoluteIndex).toBe(900); // canonical order, not array position
    reflow(1000);
    expect(offset()).toBe(202.46875);
    expect(prepareHistoryViewportResize(state)).toBe(true);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
    expect(offset()).toBe(-76.65625); // Synchronous RO correction, before another frame.
    expect(
      resolveMeasurementBrowseAnchorIndex(state, viewport as unknown as HTMLDivElement),
    ).toBeNull();
    expect(restore()).toBe(false); // Already consumed; do not correct twice.
    expect(viewport.scrollTop).toBe(7183.125);
    expect(offset()).toBe(-76.65625);
    expect(state.historyReaderAnchor?.width).toBe(1000);
    expect(prepareHistoryViewportResize(state)).toBe(false);
  });

  it('refreshes the confirmed reader after restoration for repeated narrow/wide reflows', () => {
    const { state, viewport, node, reflow, restore, offset } = readerFixture();
    for (const width of [1000, 1280, 1000, 1280]) {
      reflow(width);
      expect(prepareHistoryViewportResize(state)).toBe(true);
      restore();
      expect(offset()).toBe(-76.65625);
      expect(state.historyReaderAnchor?.width).toBe(width);
      expect(state.historyRenderedNodes.get('reader')?.node).toBe(node);
    }
    expect(viewport.scrollTop).toBe(6904);
  });

  it('does not let an already queued scroll overwrite the pre-reflow reader', () => {
    const { state, reflow, restore, offset } = readerFixture();
    reflow(1000);
    expect(recordHistoryReaderScroll(state, false)).toBe(true);
    expect(state.historyReaderAnchor?.topOffsetPx).toBe(-76.65625);
    prepareHistoryViewportResize(state);
    restore();
    expect(offset()).toBe(-76.65625);
    recordHistoryReaderScroll(state, false);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
  });

  it.each(['before-ro', 'after-ro', 'new-wheel-after-ro'])(
    'preserves real scroll movement during resize/grace: %s',
    (phase) => {
      const { state, viewport, reflow, restore, offset } = readerFixture();
      state.historyLastUserScrollIntentAt = Date.now();
      state.historyLastUserScrollDirection = -1;
      reflow(1000);
      if (phase !== 'before-ro') prepareHistoryViewportResize(state);
      // A new wheel clears pending restores in the existing input handler;
      // momentum does not. Both must retain the actual -120px user movement.
      if (phase === 'new-wheel-after-ro') state.pendingHistoryLayoutAnchor = null;
      viewport.scrollTop -= 120;
      recordHistoryReaderScroll(state, true);
      prepareHistoryViewportResize(state);
      expect(state.historyReaderAnchor?.topOffsetPx).toBe(43.34375);
      restore();
      expect(viewport.scrollTop).toBe(7063.125);
      expect(offset()).toBe(43.34375);
      expect(state.historyLastUserScrollDirection).toBe(-1);
    },
  );

  it('gives prepend priority and never follows it with a stale resize restore', () => {
    const { state, reflow, restore, offset } = readerFixture();
    const prepend = { entryId: 'reader', absoluteIndex: 900, topOffsetPx: -40 };
    state.pendingHistoryPrependAnchor = prepend;
    reflow(1000);
    prepareHistoryViewportResize(state);
    expect(state.pendingHistoryPrependAnchor).toBe(prepend);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
    // A pre-existing layout restore also yields to the prepend restoration.
    state.pendingHistoryLayoutAnchor = { ...prepend, topOffsetPx: -76.65625 };
    restore('pendingHistoryPrependAnchor');
    expect(offset()).toBe(-40);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
    expect(state.historyReaderAnchor?.topOffsetPx).toBe(-40);
  });

  it('does not mistake browser clamping during reflow for recent user momentum', () => {
    const { state, viewport, reflow, restore, offset } = readerFixture();
    reflow(1000);
    prepareHistoryViewportResize(state);
    restore();
    viewport.scrollTop = 7700;
    recordHistoryReaderScroll(state, true);
    const expected = offset();
    reflow(1280);
    viewport.scrollTop = viewport.scrollHeight - viewport.clientHeight; // native clamp
    recordHistoryReaderScroll(state, true); // recent intent, but no actual new input
    prepareHistoryViewportResize(state);
    expect(state.historyReaderAnchor?.topOffsetPx).toBe(expected);
    restore();
    expect(offset()).toBe(expected);
  });

  it('keeps explicit jumps authoritative and follow-live pinned to the resized end', () => {
    const { state, viewport, reflow } = readerFixture();
    state.historyPendingJumpTargetIndex = 1200;
    reflow(1000);
    prepareHistoryViewportResize(state);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
    expect(state.historyPendingJumpTargetIndex).toBe(1200);
    const render = createAgentHistoryRender({ getState: () => state } as Parameters<
      typeof createAgentHistoryRender
    >[0]);
    render.scrollHistoryToBottom('session');
    expect(viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop).toBe(0);
    expect(state.historyReaderAnchor).toBeNull();
    expect(state.historyAutoScrollPinned).toBe(true);
    reflow(1280);
    expect(prepareHistoryReaderResize(state)).toBe(false);
    render.scrollHistoryToBottom('session');
    expect(viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop).toBe(0);
  });

  it('anchors a tall row by its top, and invents no reader when none was confirmed', () => {
    const { state, reflow, restore, growRow, offset } = readerFixture();
    reflow(1000);
    growRow();
    prepareHistoryViewportResize(state);
    restore();
    expect(offset()).toBe(-76.65625);
    state.historyReaderAnchor = null;
    reflow(1280);
    prepareHistoryViewportResize(state);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
  });

  it('keeps unchanged rows observed without emitting fresh initial measurements', () => {
    const { state } = readerFixture();
    const first = state.historyRenderedNodes.values().next().value!.node;
    const second = {} as HTMLElement;
    const observe = vi.fn();
    const unobserve = vi.fn();
    const disconnect = vi.fn();
    class Observer {
      observe = observe;
      unobserve = unobserve;
      disconnect = disconnect;
    }
    vi.stubGlobal('ResizeObserver', Observer);
    const key = state.historyRenderedNodes.keys().next().value!;
    const sync = (keys: string[]) =>
      syncHistoryMeasurementObserver({
        sessionId: 'session',
        state,
        visibleEntries: keys.map((key) => ({ key })) as Parameters<
          typeof syncHistoryMeasurementObserver
        >[0]['visibleEntries'],
        getState: () => state,
        scheduleHistoryRender: vi.fn(),
      });
    sync([key]);
    sync([key]);
    expect(observe).toHaveBeenCalledTimes(1);
    expect(disconnect).not.toHaveBeenCalled();
    state.historyRenderedNodes.set('next', {
      node: second,
    } as SessionAppServerControlViewState['historyRenderedNodes'] extends Map<string, infer V>
      ? V
      : never);
    sync(['next']);
    expect(observe).toHaveBeenLastCalledWith(second, { box: 'border-box' });
    expect(unobserve).toHaveBeenCalledExactlyOnceWith(first);
    sync([]);
    expect(unobserve).toHaveBeenLastCalledWith(second);
    expect(state.historyObservedNodes?.size).toBe(0);
  });

  it.each(['viewport-first', 'row-first'])(
    'restores before paint and never compensates old measurements twice: %s',
    (order) => {
      const { state, reflow, offset, shiftRow } = readerFixture();
      const before = {
        isConnected: true,
        dataset: { appServerControlEntryId: 'before' },
        getBoundingClientRect: () => ({ top: -600, bottom: -400 }),
      };
      const beforeEntry = {
        id: 'before',
        order: 900,
        estimatedHeightPx: 100,
      } as SessionAppServerControlViewState['historyEntries'][number];
      state.historyEntries.unshift(beforeEntry);
      state.historyRenderedNodes.set('before', {
        node: before,
        entry: beforeEntry,
      } as unknown as SessionAppServerControlViewState['historyRenderedNodes'] extends Map<
        string,
        infer V
      >
        ? V
        : never);
      let notify!: (records: ResizeObserverEntry[]) => void;
      class Observer {
        constructor(callback: ResizeObserverCallback) {
          notify = (records) => callback(records, this as unknown as ResizeObserver);
        }
        observe() {}
        disconnect() {}
        unobserve() {}
      }
      vi.stubGlobal('ResizeObserver', Observer);
      syncHistoryMeasurementObserver({
        sessionId: 'session',
        state,
        visibleEntries: [],
        getState: () => state,
        scheduleHistoryRender: vi.fn(),
      });
      const rowResize = (height: number) =>
        notify([
          {
            target: before,
            borderBoxSize: [{ blockSize: height, inlineSize: 1000 }],
          } as unknown as ResizeObserverEntry,
        ]);
      reflow(1000);
      if (order === 'row-first') rowResize(400);
      else prepareHistoryViewportResize(state);
      expect(offset()).toBe(-76.65625); // First observer has already fixed the pre-paint position.
      if (order === 'row-first') prepareHistoryViewportResize(state);
      else rowResize(400);
      expect(offset()).toBe(-76.65625);
      expect(state.historyReaderResizeMeasurementPending).toBe(true);
      expect(resolveMeasurementBrowseAnchorIndex(state, state.historyViewport!)).toBeNull();
      rowResize(400);
      expect(offset()).toBe(-76.65625);
      // New content can grow above the reader before the queued render too.
      // Keep the pixel anchor authoritative until the baseline is complete.
      shiftRow(50);
      rowResize(450);
      expect(offset()).toBe(-76.65625);
      // The real render finalizer releases the guard after all mounted rows were measured.
      completeHistoryReaderMeasurements(state);
      expect(state.historyReaderResizeMeasurementPending).toBe(false);
      shiftRow(30);
      rowResize(480); // A later real height change still compensates normally.
      expect(offset()).toBe(-76.65625);
    },
  );

  it('retains an unmounted anchor through window shift, then consumes it after remount', () => {
    const { state, reflow, restore, offset } = readerFixture();
    const rendered = state.historyRenderedNodes.get('reader')!;
    state.historyRenderedNodes.delete('reader');
    reflow(1000);
    prepareHistoryViewportResize(state);
    const pending = state.pendingHistoryLayoutAnchor;
    expect(pending?.topOffsetPx).toBe(-76.65625);
    expect(restore()).toBe(false);
    confirmHistoryReaderAnchor(state);
    expect(state.pendingHistoryLayoutAnchor).toBe(pending);
    expect(state.historyReaderAnchor?.width).toBe(1280);
    state.historyRenderedNodes.set('reader', rendered);
    expect(restore()).toBe(true);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
    expect(offset()).toBe(-76.65625);
  });

  it('consumes mounted anchors even when already aligned or physically clamped', () => {
    const { state, viewport, restore, offset } = readerFixture();
    state.pendingHistoryLayoutAnchor = {
      entryId: 'reader',
      absoluteIndex: 900,
      topOffsetPx: offset(),
    };
    expect(restore()).toBe(false);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
    viewport.scrollTop = viewport.scrollHeight - viewport.clientHeight;
    state.pendingHistoryLayoutAnchor = {
      entryId: 'reader',
      absoluteIndex: 900,
      topOffsetPx: -100000,
    };
    expect(restore()).toBe(false);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
  });
});

describe('canonical scrollbar geometry', () => {
  it('chooses a visible central row across sparse canonical gaps', () => {
    expect(
      measureHistoryNavigatorAnchor(40, 680, [
        { absoluteIndex: 122, top: 100, bottom: 200 },
        { absoluteIndex: 125, top: 261.984375, bottom: 497.765625 },
        { absoluteIndex: 128, top: 900, bottom: 1000 },
      ]),
    ).toBe(125);
    expect(
      measureHistoryNavigatorAnchor(0, 100, [
        { absoluteIndex: 122, top: 0, bottom: 30 },
        { absoluteIndex: 128, top: 60, bottom: 100 },
      ]),
    ).toBe(128); // The center lies in a gap; 125 is not a rendered row.
    expect(measureHistoryNavigatorAnchor(0, 100, [])).toBeNull();
  });
  it('keeps the seek grip stable across row density and bounded by the actual track', () => {
    const geometry = (visibleCount: number, trackHeightPx = 400) =>
      resolveHistoryNavigatorGeometry({
        trackHeightPx,
        historyCount: 100,
        visibleCount,
        anchorIndex: 0,
      });
    expect(geometry(25).thumbHeightPx).toBe(32);
    expect(geometry(50).thumbHeightPx).toBe(32);
    expect(geometry(0.1).thumbHeightPx).toBe(32);
    expect(geometry(100).thumbHeightPx).toBe(400);
    expect(geometry(0.1, 10).thumbHeightPx).toBe(10);
    expect(geometry(0.1, 0).travelPx).toBe(0);
  });

  it.each([0, 1, 499, 998, 999])(
    'roundtrips canonical index %i at any grab offset',
    (anchorIndex) => {
      const geometry = resolveHistoryNavigatorGeometry({
        trackHeightPx: 400,
        historyCount: 1000,
        visibleCount: 100,
        anchorIndex,
      });
      for (const grabOffset of [0, geometry.thumbHeightPx / 2, geometry.thumbHeightPx]) {
        expect(
          resolveHistoryNavigatorPointerIndex(geometry, geometry.topPx + grabOffset, grabOffset),
        ).toBe(anchorIndex);
      }
      expect(resolveHistoryNavigatorPointerIndex(geometry, -100)).toBe(0);
      expect(resolveHistoryNavigatorPointerIndex(geometry, 500)).toBe(999);
    },
  );

  it('does not seek when all history fits on the track', () => {
    const geometry = resolveHistoryNavigatorGeometry({
      trackHeightPx: 400,
      historyCount: 4,
      visibleCount: 4,
      anchorIndex: 2,
    });
    expect(resolveHistoryNavigatorPointerIndex(geometry, 400)).toBe(2);
  });

  it('measures only intersecting canonical rows, including fractions of tall rows', () => {
    expect(
      measureHistoryNavigatorRange(0, 100, [
        { absoluteIndex: 90, top: -300, bottom: -200 },
        { absoluteIndex: 100, top: -50, bottom: 150 },
        { absoluteIndex: 101, top: 150, bottom: 250 },
      ]),
    ).toEqual({ start: 100.25, end: 100.75 });
    expect(
      measureHistoryNavigatorRange(0, 100, [
        { absoluteIndex: 100, top: -50, bottom: 50 },
        { absoluteIndex: 104, top: 50, bottom: 150 },
      ]),
    ).toEqual({ start: 100.5, end: 104.5 });
    expect(measureHistoryNavigatorRange(0, 100, [])).toBeNull();
  });
});

describe('user movement versus programmatic scroll corrections', () => {
  const corrected = { scrollTop: 300, scrollHeight: 1000, clientHeight: 100 };
  const args = {
    now: 1100,
    lastUserIntentAt: 1000,
    intentWindowMs: 900,
    previous: corrected,
    current: corrected,
  };

  it('does not treat the correction scroll event as input even inside a recent intent window', () => {
    expect(shouldRefreshHistoryNavigatorFromScroll(args)).toBe(false);
    expect(
      shouldRefreshHistoryNavigatorFromScroll({
        ...args,
        current: { ...corrected, scrollHeight: 1200 },
      }),
    ).toBe(false);
  });

  it('accepts subsequent real movement immediately, including touch momentum after correction', () => {
    expect(
      shouldRefreshHistoryNavigatorFromScroll({
        ...args,
        current: { ...corrected, scrollTop: 301 },
      }),
    ).toBe(true);
    expect(
      shouldRefreshHistoryNavigatorFromScroll({
        ...args,
        now: 2000,
        current: { ...corrected, scrollTop: 301 },
      }),
    ).toBe(false);
  });
});

describe('navigator rendering across passive layout and hydration', () => {
  function fixture() {
    const attributes = new Map<string, string>();
    const rowRect = vi.fn(() => ({ top: -50, bottom: 150 }));
    const host = {
      clientHeight: 412,
      dataset: {},
      removeAttribute: vi.fn(),
      setAttribute: (key: string, value: string) => attributes.set(key, value),
      getAttribute: (key: string) => attributes.get(key) ?? null,
      getBoundingClientRect: () => ({ top: 0, height: 412 }),
    };
    const thumb = {
      style: { top: '', height: '', translate: '' },
      getBoundingClientRect: (): { height: number } => ({
        height: Number.parseFloat(thumb.style.height) || 0,
      }),
    };
    const state = {
      snapshot: {
        historyCount: 1000,
        historyWindowStart: 100,
        historyWindowEnd: 110,
        history: [{ entryId: 'row', order: 101 }],
      },
      historyEntries: [{ id: 'row', order: 101, estimatedHeightPx: 200 }],
      historyCanvas: { clientWidth: 600 },
      historyProgressNav: host,
      historyProgressThumb: thumb,
      historyViewport: {
        clientWidth: 600,
        clientHeight: 100,
        scrollHeight: 1000,
        scrollTop: 50,
        getBoundingClientRect: () => ({ top: 0 }),
      },
      historyRenderedNodes: new Map([['row', { node: { getBoundingClientRect: rowRect } }]]),
      historyAutoScrollPinned: false,
      historyNavigatorMode: 'browse',
      historyNavigatorDragTargetIndex: null,
      historyNavigatorAnchorIndex: 500,
      historyNavigatorVisibleCount: 100,
    } as unknown as SessionAppServerControlViewState;
    const render = createAgentHistoryRender({ getState: () => state } as Parameters<
      typeof createAgentHistoryRender
    >[0]);
    return { state, render, rowRect, thumb, attributes };
  }

  it('compensates resize against the stored reader, not the row that grew into view', () => {
    const { state } = fixture();
    state.pendingHistoryPrependAnchor = null;
    state.pendingHistoryLayoutAnchor = null;
    const viewport = state.historyViewport!;
    viewport.getBoundingClientRect = vi.fn(() => {
      throw new Error('Already-reflowed geometry is not the reader anchor');
    });
    expect(resolveMeasurementBrowseAnchorIndex(state, viewport)).toBe(100);
    state.pendingHistoryLayoutAnchor = { key: 'row', absoluteIndex: 100, offsetPx: 10 };
    expect(resolveMeasurementBrowseAnchorIndex(state, viewport)).toBeNull();
    state.pendingHistoryLayoutAnchor = null;
    state.historyAutoScrollPinned = true;
    expect(resolveMeasurementBrowseAnchorIndex(state, viewport)).toBeNull();
  });
  it('redraws the stored anchor and span without remeasuring passive layout changes', () => {
    const { state, render, rowRect, thumb, attributes } = fixture();
    render.syncViewportOffset('session');
    const before = { ...thumb.style };
    rowRect.mockReturnValue({ top: -2000, bottom: 2000 });
    state.snapshot!.historyWindowStart = 90;
    state.snapshot!.historyWindowEnd = 150;
    render.syncViewportOffset('session');

    expect(state.historyNavigatorAnchorIndex).toBe(500);
    expect(attributes.get('aria-valuenow')).toBe('501');
    expect(thumb.style).toEqual(before);
    expect(rowRect).not.toHaveBeenCalled();
  });

  it('remeasures the visible fraction on viewport resize without moving the canonical anchor', () => {
    const { state, render, rowRect, attributes } = fixture();
    render.syncViewportOffset('session', { refreshVisibleRange: true });
    expect(state.historyNavigatorVisibleCount).toBe(0.5);
    expect(state.historyNavigatorAnchorIndex).toBe(500);
    expect(attributes.get('aria-valuenow')).toBe('501');
    state.historyViewport!.clientHeight = 200;
    state.historyViewport!.scrollTop = 0;
    rowRect.mockReturnValue({ top: 0, bottom: 200 });
    render.syncViewportOffset('session', { refreshVisibleRange: true });
    expect(state.historyNavigatorVisibleCount).toBe(1);
    expect(state.historyNavigatorAnchorIndex).toBe(500);
    state.historyViewport!.clientHeight = 50;
    render.syncViewportOffset('session', { refreshVisibleRange: true });
    expect(state.historyNavigatorVisibleCount).toBe(0.25);
    expect(state.historyNavigatorAnchorIndex).toBe(500);
  });
  it('updates the measured span and anchor only on explicit viewport movement', () => {
    const { state, render, thumb } = fixture();
    render.syncViewportOffset('session', { refreshAnchorFromViewport: true });
    expect(state.historyNavigatorAnchorIndex).toBe(100);
    expect(state.historyNavigatorVisibleCount).toBe(0.5);
    expect(thumb.style.height).toBe('32px');
    const top =
      Number.parseFloat(thumb.style.top) +
      Number.parseFloat(thumb.style.translate.split(' ')[1] ?? '0');
    expect(
      resolveHistoryNavigatorTarget({ state, clientY: top + 7, thumbDragOffsetPx: 7 })?.targetIndex,
    ).toBe(100);
  });

  it('labels the actual centered canonical assistant and ignores a synthetic row at the center', () => {
    const { state, render, attributes } = fixture();
    const snapshot = state.snapshot!;
    snapshot.historyCount = 698;
    snapshot.historyWindowStart = 88;
    snapshot.historyWindowEnd = 159;
    const base = snapshot.history[0]!;
    snapshot.history = [
      { ...base, entryId: 'tool', order: 123 },
      { ...base, entryId: 'reasoning-124', order: 124 },
      { ...base, entryId: 'reasoning-125', order: 125 },
      { ...base, entryId: 'assistant', order: 126 },
      { ...base, entryId: 'tool-127', order: 127 },
      { ...base, entryId: 'reasoning-128', order: 128 },
      { ...base, entryId: 'tool-129', order: 129 },
    ];
    state.historyEntries = [
      { id: 'tool', order: 123, estimatedHeightPx: 905 },
      { id: 'assistant', order: 126, estimatedHeightPx: 480 },
      { id: 'busy', order: 126.5, busyIndicator: true, estimatedHeightPx: 52 },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];
    state.historyViewport!.clientHeight = 680;
    state.historyViewport!.scrollHeight = 3802;
    state.historyViewport!.scrollTop = 805;
    state.historyViewport!.getBoundingClientRect = () => ({ top: 40 }) as DOMRect;
    state.historyRenderedNodes = new Map([
      ['tool', { node: { getBoundingClientRect: () => ({ top: 100, bottom: 200 }) } }],
      [
        'assistant',
        { node: { getBoundingClientRect: () => ({ top: 261.984375, bottom: 497.765625 }) } },
      ],
      ['busy', { node: { getBoundingClientRect: () => ({ top: 300, bottom: 450 }) } }],
    ]) as unknown as SessionAppServerControlViewState['historyRenderedNodes'];
    render.syncViewportOffset('session', { refreshAnchorFromViewport: true });
    expect(state.historyNavigatorAnchorIndex).toBe(125);
    expect(attributes.get('aria-valuenow')).toBe('126');
  });

  it('maps Roots painted geometry consistently while hidden rendering lags a growing count', () => {
    const { state, render, attributes } = fixture();
    attributes.set('aria-valuemax', '698');
    state.snapshot!.historyCount = 704; // New model state; the rail still displays the earlier count.
    state.historyProgressNav!.clientHeight = 680;
    state.historyProgressNav!.getBoundingClientRect = () => ({ top: 40 }) as DOMRect;
    state.historyProgressThumb!.getBoundingClientRect = () => ({ height: 36.359375 }) as DOMRect;
    state.historyNavigatorDragMapping = readHistoryNavigatorMapping(state);
    const args = { state, clientY: 177.45813531205164, thumbDragOffsetPx: 36.359375 / 2 };
    expect(resolveHistoryNavigatorTarget(args)?.targetIndex).toBe(125);
    expect(resolveHistoryNavigatorTarget({ ...args, clientY: 175.6328125 })?.targetIndex).toBe(123);
    state.historyNavigatorMode = 'drag-preview';
    state.historyNavigatorDragTargetIndex = 125;
    state.snapshot!.historyCount = 1000;
    render.syncViewportOffset('session');
    expect(attributes.get('aria-valuemax')).toBe('698');
    expect(resolveHistoryNavigatorTarget(args)?.targetIndex).toBe(125);
    state.historyNavigatorDragMapping = null;
    state.historyNavigatorMode = 'browse';
    state.historyNavigatorDragTargetIndex = null;
    render.syncViewportOffset('session');
    expect(attributes.get('aria-valuemax')).toBe('1000');
  });

  it('requests older rows for the measured quiet end instead of counting hidden tools or the busy indicator', () => {
    const { state, render } = fixture();
    const snapshot = state.snapshot!;
    const base = snapshot.history[0]!;
    snapshot.historyCount = 438;
    snapshot.historyWindowStart = 433;
    snapshot.historyWindowEnd = 438;
    snapshot.history = [
      { ...base, entryId: 'user', order: 434 },
      { ...base, entryId: 'hidden-tool-435', order: 435 },
      { ...base, entryId: 'hidden-reasoning-436', order: 436 },
      { ...base, entryId: 'hidden-tool-437', order: 437 },
      { ...base, entryId: 'assistant', order: 438 },
    ];
    state.historyEntries = [
      { id: 'tool', order: 123, estimatedHeightPx: 905 },
      { id: 'assistant', order: 126, estimatedHeightPx: 480 },
      { id: 'busy', order: 126.5, busyIndicator: true, estimatedHeightPx: 52 },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];
    state.historyViewport!.clientHeight = 680;
    state.historyRenderedNodes = new Map([
      ['user', { node: { getBoundingClientRect: () => ({ top: 50, bottom: 230 }) } }],
      ['assistant', { node: { getBoundingClientRect: () => ({ top: 230, bottom: 317.97 }) } }],
      ['busy', { node: { getBoundingClientRect: () => ({ top: 0, bottom: 100000 }) } }],
    ]) as unknown as SessionAppServerControlViewState['historyRenderedNodes'];
    expect(render.getUnderfilledHistoryWindowRequest(state)).toEqual({
      startIndex: 358,
      count: 80,
    });
    state.historyNavigatorMode = 'drag-preview';
    expect(render.getUnderfilledHistoryWindowRequest(state)).toBeNull();
  });

  it('keeps the drag target and geometry through preview hydration and clamps explicit edges', () => {
    const { state, render, thumb } = fixture();
    state.historyNavigatorMode = 'drag-preview';
    state.historyNavigatorDragTargetIndex = 750;
    render.syncViewportOffset('session', { refreshAnchorFromViewport: true });
    expect(state.historyNavigatorAnchorIndex).toBe(750);
    expect(state.historyNavigatorVisibleCount).toBe(100);
    expect(thumb.style.height).toBe('32px');
    state.historyNavigatorMode = 'browse';
    state.historyNavigatorDragTargetIndex = null;
    render.syncViewportOffset('session');
    expect(state.historyNavigatorAnchorIndex).toBe(750);
    state.snapshot!.historyWindowStart = 0;
    state.historyViewport!.scrollTop = 0;
    render.syncViewportOffset('session', { refreshAnchorFromViewport: true });
    expect(thumb.style.top).toBe('6px');
    state.historyAutoScrollPinned = true;
    render.syncViewportOffset('session');
    expect(state.historyNavigatorAnchorIndex).toBe(999);
  });

  it('keeps Root SourceClaude95f6235a two-entry history canonical despite a duration note', () => {
    // Root observed this after a real 4s turn: 2 canonical rows, 3 visual rows, aria max 3.
    const { state, render, thumb, attributes } = fixture();
    const snapshot = state.snapshot!;
    snapshot.historyCount = 2;
    snapshot.historyWindowStart = 0;
    snapshot.historyWindowEnd = 2;
    snapshot.history = [
      { ...snapshot.history[0]!, entryId: 'user', order: 1 },
      { ...snapshot.history[0]!, entryId: 'assistant', order: 2 },
    ];
    const base = state.historyEntries[0]!;
    state.historyEntries = [
      { ...base, id: 'user', order: 1, estimatedHeightPx: 30 },
      { ...base, id: 'assistant', order: 2, estimatedHeightPx: 40 },
      {
        ...base,
        id: 'turn-duration:turn',
        order: 2.01,
        turnDurationNote: true,
        estimatedHeightPx: 30,
      },
    ];
    const syntheticRect = vi.fn(() => ({ top: 70, bottom: 100 }));
    state.historyRenderedNodes = new Map([
      ['user', { node: { getBoundingClientRect: () => ({ top: 0, bottom: 30 }) } }],
      ['assistant', { node: { getBoundingClientRect: () => ({ top: 30, bottom: 70 }) } }],
      ['turn-duration:turn', { node: { getBoundingClientRect: syntheticRect } }],
    ]) as unknown as SessionAppServerControlViewState['historyRenderedNodes'];
    state.historyViewport!.scrollTop = 0;
    state.historyViewport!.scrollHeight = 100;
    state.historyNavigatorVisibleCount = null;
    render.syncViewportOffset('session', { refreshAnchorFromViewport: true });

    expect(attributes.get('aria-valuemax')).toBe('2');
    expect(attributes.get('aria-valuenow')).toBe('2');
    expect(state.historyNavigatorAnchorIndex).toBe(1);
    expect(state.historyNavigatorVisibleCount).toBe(2);
    expect(thumb.style.height).toBe('400px');
    expect(syntheticRect).not.toHaveBeenCalled();
    expect(resolveHistoryNavigatorTarget({ state, clientY: 412 })).toEqual({
      targetIndex: 1,
      atLiveEdge: true,
    });
    expect(resolveHistoryRetainedWindowDescriptor(state.historyEntries, state)).toEqual({
      windowStart: 0,
      windowEnd: 2,
      totalCount: 2,
    });
  });

  it.each([0, 1, 2])(
    'keeps count %i authoritative with empty or entirely filtered visual rows',
    (count) => {
      const { state, render, attributes } = fixture();
      state.snapshot!.historyCount = count;
      state.snapshot!.historyWindowStart = 0;
      state.snapshot!.historyWindowEnd = count;
      state.historyEntries = [];
      render.syncViewportOffset('session');
      expect(attributes.get('aria-valuemax')).toBe(String(count));
      expect(resolveCanonicalHistoryCount(state.snapshot)).toBe(count);
      expect(resolveHistoryRetainedWindowDescriptor([], state)).toEqual({
        windowStart: 0,
        windowEnd: count,
        totalCount: count,
      });
      const target = resolveHistoryNavigatorTarget({ state, clientY: 412 });
      if (count === 0) {
        expect(target).toBeNull();
        expect(state.historyNavigatorAnchorIndex).toBeNull();
      } else {
        expect(target!.targetIndex).toBeLessThan(count);
      }
    },
  );

  it('never expands canonical metadata from synthetic or filtered visual orders', () => {
    const { state, render, attributes } = fixture();
    state.snapshot!.historyCount = 2;
    state.snapshot!.historyWindowStart = 0;
    state.snapshot!.historyWindowEnd = 2;
    const entries = [{ ...state.historyEntries[0]!, id: 'synthetic', order: 999 }];
    expect(resolveHistoryRetainedWindowDescriptor(entries, state)).toEqual({
      windowStart: 0,
      windowEnd: 2,
      totalCount: 2,
    });
    expect(resolveHistoryRetainedWindowDescriptor(entries, undefined).totalCount).toBe(0);
    state.historyEntries = entries;
    state.snapshot!.historyCount = 0;
    state.snapshot!.historyWindowEnd = 0;
    render.syncViewportOffset('session');
    expect(attributes.get('aria-valuemax')).toBe('0');
    expect(resolveHistoryNavigatorTarget({ state, clientY: 412 })).toBeNull();
  });

  it('prevents row overlap after a single maximize jump when canvas stays capped or resizes', () => {
    const heightsByWidth = (width: number) => ({
      'user-1': 60,
      'assistant-1': width < 700 ? 740 : 520,
      'user-2': 60,
    });
    let currentCanvasWidth = 864;
    const createdNodes = new Map<string, HTMLElement>();
    const makeNode = (id: string) => {
      const node = {
        dataset: { appServerControlEntryId: id },
        style: { top: '', bottom: '' },
        isConnected: true,
        parentElement: null as unknown,
        nextSibling: null as unknown,
        getBoundingClientRect: () => ({
          height: heightsByWidth(currentCanvasWidth)[id as 'user-1' | 'assistant-1' | 'user-2'],
          top: Number.parseFloat(node.style.top) || 0,
          bottom:
            (Number.parseFloat(node.style.top) || 0) +
            heightsByWidth(currentCanvasWidth)[id as 'user-1' | 'assistant-1' | 'user-2'],
        }),
      } as unknown as HTMLElement;
      createdNodes.set(id, node);
      return node;
    };

    const children: HTMLElement[] = [];
    const canvas = {
      className: 'agent-history-canvas',
      isConnected: true,
      parentElement: null as unknown,
      style: { height: '' },
      get clientWidth() {
        return currentCanvasWidth;
      },
      get firstChild() {
        return children[0] ?? null;
      },
      get lastChild() {
        return children[children.length - 1] ?? null;
      },
      get childNodes() {
        return children;
      },
      insertBefore(node: HTMLElement, ref: HTMLElement | null) {
        const existingIndex = children.indexOf(node);
        if (existingIndex >= 0) children.splice(existingIndex, 1);
        const targetIndex = ref ? children.indexOf(ref) : -1;
        if (targetIndex >= 0) children.splice(targetIndex, 0, node);
        else children.push(node);
        for (let i = 0; i < children.length; i += 1) {
          const item = children[i] as unknown as { nextSibling: unknown; parentElement: unknown };
          item.parentElement = canvas;
          item.nextSibling = children[i + 1] ?? null;
        }
        return node;
      },
      removeChild(node: HTMLElement) {
        const idx = children.indexOf(node);
        if (idx >= 0) children.splice(idx, 1);
        return node;
      },
    } as unknown as HTMLDivElement;

    const viewport = {
      clientWidth: 1000,
      clientHeight: 700,
      scrollTop: 0,
      get scrollHeight() {
        return Number.parseFloat(canvas.style.height) || 0;
      },
      ownerDocument: { createElement: () => canvas },
      replaceChildren(next: HTMLElement) {
        (next as unknown as { parentElement: unknown }).parentElement = viewport;
      },
      scrollTo({ top }: { top: number }) {
        this.scrollTop = Math.max(0, Math.min(top, this.scrollHeight - this.clientHeight));
      },
      getBoundingClientRect: () => ({ top: 0, bottom: 700 }),
    } as unknown as HTMLDivElement;

    const panel = {
      querySelector: (selector: string) =>
        selector === '[data-agent-field="history"]' ? viewport : null,
    } as unknown as HTMLDivElement;

    const entries = [
      {
        id: 'user-1',
        order: 1,
        kind: 'user',
        tone: 'neutral',
        title: '',
        body: 'was war im neusten tlbx update?',
        meta: '',
        estimatedHeightPx: 60,
      },
      {
        id: 'assistant-1',
        order: 2,
        kind: 'assistant',
        tone: 'neutral',
        title: '',
        body: 'long markdown answer',
        meta: '',
        estimatedHeightPx: 180,
      },
      {
        id: 'user-2',
        order: 3,
        kind: 'user',
        tone: 'neutral',
        title: '',
        body: 'follow-up',
        meta: '',
        estimatedHeightPx: 60,
      },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];

    class MockResizeObserver {
      observe = vi.fn();
      unobserve = vi.fn();
      disconnect = vi.fn();
    }
    vi.stubGlobal('ResizeObserver', MockResizeObserver);
    vi.stubGlobal('window', { getSelection: () => null });
    vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));

    const state = {
      panel,
      historyViewport: viewport,
      historyCanvas: null,
      historyViewportSize: { width: 1000, height: 700 },
      historyReaderAnchor: null,
      historyReaderResizeMeasurementPending: false,
      historyAutoScrollPinned: true,
      historyScrollMode: 'follow',
      historyPendingJumpTargetIndex: null,
      pendingHistoryPrependAnchor: null,
      pendingHistoryLayoutAnchor: null,
      historyEntries: entries,
      historyRenderedNodes: new Map(),
      historyLeadingPlaceholders: [],
      historyTrailingPlaceholders: [],
      historyObservedHeights: new Map(),
      historyMeasuredHeights: new Map(),
      historyMeasuredHeightsByBucket: new Map(),
      historyObservedHeightsByBucket: new Map(),
      historyObservedHeightSamplesByBucket: new Map(),
      historyMeasuredWidthBucket: 0,
      historyLastVirtualWindowKey: null,
      historyProgressNav: null,
      historyProgressThumb: null,
      historyNavigatorMode: 'follow-live',
      historyNavigatorDragTargetIndex: null,
      historyNavigatorDragMapping: null,
      historyNavigatorAnchorIndex: null,
      historyNavigatorVisibleCount: null,
      requestBusyIds: new Set(),
      requestQuestionIndexById: {},
      snapshot: null,
    } as unknown as SessionAppServerControlViewState;

    const render = createAgentHistoryRender({
      getState: () => state,
      scheduleHistoryRender: vi.fn(),
      syncAgentViewPresentation: vi.fn(),
      createHistoryEntry: (entry) => makeNode(entry.id),
      createRequestActionBlock: vi.fn(),
      pruneHistoryMarkdownCache: vi.fn(),
      renderRuntimeStats: vi.fn(),
    });

    // Initial full mount at 1000px viewport / 864px capped reading column.
    render.renderHistory(panel, entries, 'session', false);
    expect(createdNodes.get('user-2')?.style.top).toBe('580px');
    expect(canvas.style.height).toBe('640px');
    expect(state.historyMeasuredWidthBucket).toBe(880);

    // Case A: Single Maximize jump 1000px -> 1920px while canvas stays capped at 864px.
    (viewport as unknown as { clientWidth: number }).clientWidth = 1920;
    render.renderHistory(panel, entries, 'session', true);
    expect(state.historyMeasuredWidthBucket).toBe(880);
    expect(createdNodes.get('user-2')?.style.top).toBe('580px');
    expect(canvas.style.height).toBe('640px');

    // Case B: Single Unmaximize jump 1920px -> 600px where canvas narrows 864px -> 564px
    // and assistant-1 grows to 740px, rendered via viewportOnly=true before any row RO callback.
    (viewport as unknown as { clientWidth: number }).clientWidth = 600;
    currentCanvasWidth = 564;
    render.renderHistory(panel, entries, 'session', true);
    expect(state.historyMeasuredWidthBucket).toBe(560);
    expect(createdNodes.get('user-2')?.style.top).toBe('800px');
    expect(canvas.style.height).toBe('860px');

    vi.unstubAllGlobals();
  });

  it('clears orphaned pending layout anchors when a window swap drops the anchored entry', () => {
    const { state } = fixture();
    const viewport = state.historyViewport!;
    state.historyAutoScrollPinned = false;
    state.historyScrollMode = 'restore-anchor';
    state.historyEntries = [
      { id: 'entry-500', order: 501 },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];
    state.historyRenderedNodes = new Map();
    state.pendingHistoryLayoutAnchor = {
      entryId: 'entry-100',
      topOffsetPx: 24,
      absoluteIndex: 100,
    };

    expect(restorePendingHistoryAnchor(viewport, state, 'pendingHistoryLayoutAnchor')).toBe(false);
    expect(state.pendingHistoryLayoutAnchor).toBeNull();
    expect(state.historyScrollMode).toBe('browse');
  });

  it('ignores carried wheel motion when a pending viewport snapshot was not committed', () => {
    const { state } = fixture();
    const viewport = state.historyViewport!;
    const canvas = {
      style: { height: '0px' },
      className: 'agent-history-canvas',
      isConnected: true,
      clientWidth: 800,
      firstChild: null,
      childNodes: [],
      parentElement: viewport,
      insertBefore: (node: HTMLElement) => node,
      removeChild: (node: HTMLElement) => node,
    } as unknown as HTMLDivElement;
    state.historyCanvas = canvas;
    state.panel = {
      querySelector: (selector: string) =>
        selector === '[data-agent-field="history"]' ? viewport : null,
    } as unknown as HTMLDivElement;
    state.historyEntries = [
      {
        id: 'row',
        order: 101,
        kind: 'assistant',
        tone: 'neutral',
        title: '',
        body: 'hello',
        meta: '',
        estimatedHeightPx: 100,
      },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];
    state.snapshot = {
      ...state.snapshot!,
      session: { state: 'running', stateLabel: 'Running' },
      currentTurn: { turnId: null, state: 'completed', stateLabel: 'Completed' },
      quickSettings: { planMode: 'off', permissionMode: 'full-access' },
      requests: [],
    } as SessionAppServerControlViewState['snapshot'];
    state.historyAutoScrollPinned = false;
    state.historyScrollMode = 'browse';
    state.historyPendingJumpTargetIndex = null;
    state.historyPendingWheelDeltaPx = -240;
    state.historyPendingViewportSnapshot = state.snapshot;
    state.historyViewportCommitPending = false;
    state.pendingHistoryLayoutAnchor = {
      entryId: 'row',
      topOffsetPx: 12,
      absoluteIndex: 100,
    };
    state.historyRenderedNodes = new Map();
    state.historyLeadingPlaceholders = [];
    state.historyTrailingPlaceholders = [];
    state.historyObservedHeights = new Map();
    state.historyMeasuredHeights = new Map();
    state.historyMeasuredHeightsByBucket = new Map();
    state.historyObservedHeightsByBucket = new Map();
    state.historyObservedHeightSamplesByBucket = new Map();
    state.historyMeasuredWidthBucket = 0;
    state.requestBusyIds = new Set();
    state.requestQuestionIndexById = {};
    state.requestDraftAnswersById = {};

    vi.stubGlobal('window', { getSelection: () => null });
    vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));

    const render = createAgentHistoryRender({
      getState: () => state,
      scheduleHistoryRender: vi.fn(),
      syncAgentViewPresentation: vi.fn(),
      createHistoryEntry: () =>
        ({
          style: {},
          dataset: {},
          isConnected: true,
          getBoundingClientRect: () => ({ top: 0, bottom: 100, height: 100 }),
        }) as unknown as HTMLElement,
      createRequestActionBlock: vi.fn(),
      pruneHistoryMarkdownCache: vi.fn(),
      renderRuntimeStats: vi.fn(),
    });

    try {
      render.renderHistory(state.panel, state.historyEntries, 'session', false);

      // Wheel motion must remain unconsumed because the pending snapshot was not committed.
      expect(state.historyPendingWheelDeltaPx).toBe(-240);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('re-observes mutated image rows and repositions following assistant output when async images settle', () => {
    const canvasListeners = new Map<string, Array<(event: Event) => void>>();
    const observedCalls: Array<{ action: 'observe' | 'unobserve'; target: Element }> = [];
    class FakeResizeObserver {
      observe(target: Element): void {
        observedCalls.push({ action: 'observe', target });
      }
      unobserve(target: Element): void {
        observedCalls.push({ action: 'unobserve', target });
      }
      disconnect(): void {}
    }

    let userHeight = 290;
    const assistantHeight = 110;
    const createdNodes = new Map<string, HTMLElement>();
    const makeRowNode = (entryId: string): HTMLElement => {
      const node = {
        style: { top: '' },
        dataset: {} as Record<string, string>,
        isConnected: true,
        getBoundingClientRect: () => ({
          top: 0,
          bottom: entryId === 'user:1' ? userHeight : assistantHeight,
          height: entryId === 'user:1' ? userHeight : assistantHeight,
        }),
      } as unknown as HTMLElement;
      createdNodes.set(entryId, node);
      return node;
    };

    const children: Node[] = [];
    const canvas = {
      className: '',
      style: { height: '' },
      clientWidth: 1000,
      isConnected: true,
      parentElement: null as unknown,
      childNodes: children,
      get firstChild() {
        return children[0] ?? null;
      },
      insertBefore(node: Node, before: Node | null) {
        const idx = before ? children.indexOf(before) : -1;
        if (idx >= 0) children.splice(idx, 0, node);
        else children.push(node);
        return node;
      },
      removeChild(node: Node) {
        const idx = children.indexOf(node);
        if (idx >= 0) children.splice(idx, 1);
        return node;
      },
      addEventListener(type: string, listener: (event: Event) => void) {
        const list = canvasListeners.get(type) ?? [];
        list.push(listener);
        canvasListeners.set(type, list);
      },
    };
    const viewport = {
      clientWidth: 1000,
      clientHeight: 700,
      scrollTop: 0,
      scrollHeight: 700,
      ownerDocument: {
        createElement: () => canvas,
      },
      replaceChildren(node: unknown) {
        if (node === canvas) canvas.parentElement = viewport;
      },
      scrollTo({ top }: { top: number }) {
        this.scrollTop = Math.max(0, top);
      },
      getBoundingClientRect: () => ({ top: 0, bottom: 700, height: 700, width: 1000 }),
    } as unknown as HTMLDivElement;

    const panel = {
      querySelector: (selector: string) =>
        selector === '[data-agent-field="history"]' ? viewport : null,
    } as unknown as HTMLDivElement;

    const userEntry = (pending: boolean) => ({
      id: 'user:1',
      order: 1,
      kind: 'user',
      tone: 'neutral',
      title: '',
      body: 'prompt before image\n[Image 1]\nprompt after image',
      meta: pending ? '' : '10:17:20 PM',
      pending,
      estimatedHeightPx: 140,
      attachments: [{ kind: 'image', path: 'Q:\\tmp\\image_486.png', mimeType: 'image/png' }],
    });
    const assistantEntry = {
      id: 'assistant:1',
      order: 2,
      kind: 'assistant',
      tone: 'neutral',
      title: '',
      body: 'Codex reply',
      meta: '10:17:25 PM',
      pending: false,
      estimatedHeightPx: 110,
    };

    const state = {
      panel,
      historyViewport: viewport,
      historyCanvas: null,
      historyEntries: [userEntry(true), assistantEntry],
      historyAutoScrollPinned: true,
      historyScrollMode: 'follow',
      historyPendingJumpTargetIndex: null,
      pendingHistoryPrependAnchor: null,
      pendingHistoryLayoutAnchor: null,
      historyReaderAnchor: null,
      historyReaderResizeMeasurementPending: false,
      historyRenderedNodes: new Map(),
      historyLeadingPlaceholders: [],
      historyTrailingPlaceholders: [],
      historyObservedHeights: new Map(),
      historyMeasuredHeights: new Map(),
      historyMeasuredHeightsByBucket: new Map(),
      historyObservedHeightsByBucket: new Map(),
      historyObservedHeightSamplesByBucket: new Map(),
      historyMeasuredWidthBucket: 0,
      requestBusyIds: new Set(),
      requestQuestionIndexById: {},
      requestDraftAnswersById: {},
      snapshot: {
        sessionId: 'session',
        historyCount: 2,
        historyWindowStart: 0,
        historyWindowEnd: 2,
        session: { state: 'running', stateLabel: 'Running' },
        currentTurn: { turnId: 't1', state: 'running', stateLabel: 'Working' },
        quickSettings: { planMode: 'off', permissionMode: 'full-access' },
        requests: [],
      },
    } as unknown as SessionAppServerControlViewState;

    vi.stubGlobal('ResizeObserver', FakeResizeObserver);
    vi.stubGlobal('window', { getSelection: () => null });
    vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));

    const render = createAgentHistoryRender({
      getState: () => state,
      scheduleHistoryRender: vi.fn(),
      syncAgentViewPresentation: vi.fn(),
      createHistoryEntry: (entry) => makeRowNode(entry.id),
      syncHistoryEntry: () => {
        // Simulate replacing the inline <img> with an unloaded placeholder during sync.
        userHeight = 155;
      },
      createRequestActionBlock: vi.fn(),
      pruneHistoryMarkdownCache: vi.fn(),
      renderRuntimeStats: vi.fn(),
    });

    try {
      // 1. Initial optimistic render with loaded image (290px).
      render.renderHistory(panel, state.historyEntries, 'session', false);
      const userNode = createdNodes.get('user:1')!;
      const assistantNode = createdNodes.get('assistant:1')!;
      expect(assistantNode.style.top).toBe('290px');
      observedCalls.length = 0;

      // 2. Canonical confirmation mutates user row in place while image momentarily collapses (155px).
      state.historyEntries = [
        userEntry(false) as unknown as SessionAppServerControlViewState['historyEntries'][number],
        assistantEntry as unknown as SessionAppServerControlViewState['historyEntries'][number],
      ];
      render.renderHistory(panel, state.historyEntries, 'session', false);
      // Mutated row must be unobserved and freshly re-observed so ResizeObserver resets lastReportedSize.
      expect(observedCalls).toContainEqual({ action: 'unobserve', target: userNode });
      expect(observedCalls).toContainEqual({ action: 'observe', target: userNode });
      expect(assistantNode.style.top).toBe('155px');

      // 3. Inline image finishes loading back to 290px -> capture-phase load event repositions assistant row.
      userHeight = 290;
      const fakeImg = {
        tagName: 'IMG',
        closest: (selector: string) =>
          selector === '[data-app-server-control-entry-id]' ? userNode : null,
      };
      for (const listener of canvasListeners.get('load') ?? []) {
        listener({ target: fakeImg } as unknown as Event);
      }
      expect(assistantNode.style.top).toBe('290px');
      expect(canvas.style.height).toBe('400px');
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('compensates newly measured tall rows entering from the top during upward wheel scrolling', () => {
    let observerCallback: ResizeObserverCallback | null = null;
    class CapturingResizeObserver {
      constructor(cb: ResizeObserverCallback) {
        observerCallback = cb;
      }
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
    }

    const rowHeights: Record<string, number> = {
      'row-0': 160,
      'row-1': 740,
      'row-2': 400,
    };
    const createdNodes = new Map<string, HTMLElement>();
    const makeRowNode = (entryId: string): HTMLElement => {
      const node = {
        style: { top: '' },
        dataset: { appServerControlEntryId: entryId } as Record<string, string>,
        isConnected: true,
        getBoundingClientRect: () => ({
          top: 0,
          bottom: rowHeights[entryId] ?? 100,
          height: rowHeights[entryId] ?? 100,
        }),
      } as unknown as HTMLElement;
      createdNodes.set(entryId, node);
      return node;
    };

    const children: Node[] = [];
    const canvas = {
      className: 'agent-history-canvas',
      style: { height: '700px' },
      clientWidth: 864,
      isConnected: true,
      parentElement: null as unknown,
      childNodes: children,
      get firstChild() {
        return children[0] ?? null;
      },
      insertBefore(node: Node, before: Node | null) {
        const idx = before ? children.indexOf(before) : -1;
        if (idx >= 0) children.splice(idx, 0, node);
        else children.push(node);
        return node;
      },
      removeChild(node: Node) {
        const idx = children.indexOf(node);
        if (idx >= 0) children.splice(idx, 1);
        return node;
      },
    };
    const viewport = {
      clientWidth: 1000,
      clientHeight: 500,
      scrollTop: 200,
      get scrollHeight() {
        return Math.max(500, Number.parseFloat(canvas.style.height) || 0);
      },
      ownerDocument: { createElement: () => canvas },
      replaceChildren(node: unknown) {
        if (node === canvas) canvas.parentElement = viewport;
      },
      getBoundingClientRect: () => ({ top: 0, bottom: 500 }),
    } as unknown as HTMLDivElement;
    canvas.parentElement = viewport;

    const entries = [
      { id: 'row-0', order: 1, kind: 'assistant', body: '', estimatedHeightPx: 160 },
      { id: 'row-1', order: 2, kind: 'assistant', body: '', estimatedHeightPx: 140 },
      { id: 'row-2', order: 3, kind: 'assistant', body: '', estimatedHeightPx: 400 },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];

    const measuredHeights = new Map<string, number>([['row-2', 400]]);
    const observedHeights = new Map<string, number>([['row-2', 400]]);
    const row0Node = makeRowNode('row-0');
    const row1Node = makeRowNode('row-1');
    const row2Node = makeRowNode('row-2');
    row0Node.style.top = '0px';
    row1Node.style.top = '160px';
    row2Node.style.top = '300px';

    const state = {
      panel: {
        querySelector: (selector: string) =>
          selector === '[data-agent-field="history"]' ? viewport : null,
      },
      historyViewport: viewport,
      historyCanvas: canvas,
      historyEntries: entries,
      historyViewportSize: { width: 1000, height: 500 },
      historyAutoScrollPinned: false,
      historyScrollMode: 'browse',
      historyLastUserScrollDirection: -1,
      historyPendingJumpTargetIndex: null,
      pendingHistoryPrependAnchor: null,
      pendingHistoryLayoutAnchor: null,
      historyReaderAnchor: null,
      historyReaderResizeMeasurementPending: false,
      historyRenderedNodes: new Map([
        ['row-0', { node: row0Node, entry: entries[0], signature: '0', lastMeasuredWidthBucket: null }],
        ['row-1', { node: row1Node, entry: entries[1], signature: '1', lastMeasuredWidthBucket: null }],
        ['row-2', { node: row2Node, entry: entries[2], signature: '2', lastMeasuredWidthBucket: 880 }],
      ]),
      historyLeadingPlaceholders: [],
      historyTrailingPlaceholders: [],
      historyMeasuredHeights: measuredHeights,
      historyObservedHeights: observedHeights,
      historyMeasuredHeightsByBucket: new Map([[880, measuredHeights]]),
      historyObservedHeightsByBucket: new Map([[880, observedHeights]]),
      historyObservedHeightSamplesByBucket: new Map([[880, new Map([['row-2', [400]]])]]),
      historyMeasuredWidthBucket: 880,
      historyLastVirtualWindowKey: null,
      snapshot: {
        sessionId: 'session',
        historyCount: 3,
        historyWindowStart: 0,
        historyWindowEnd: 3,
        history: [
          { entryId: 'row-0', order: 1 },
          { entryId: 'row-1', order: 2 },
          { entryId: 'row-2', order: 3 },
        ],
      },
    } as unknown as SessionAppServerControlViewState;

    vi.stubGlobal('ResizeObserver', CapturingResizeObserver);
    vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));

    try {
      syncHistoryMeasurementObserver({
        sessionId: 'session',
        state,
        visibleEntries: [
          { key: 'row-0', offsetTopPx: 0, entry: entries[0]!, cluster: null, showAssistantBadge: false, signature: '0' },
          { key: 'row-1', offsetTopPx: 160, entry: entries[1]!, cluster: null, showAssistantBadge: false, signature: '1' },
          { key: 'row-2', offsetTopPx: 300, entry: entries[2]!, cluster: null, showAssistantBadge: false, signature: '2' },
        ],
        getState: () => state,
        scheduleHistoryRender: vi.fn(),
      });

      // Before measurement, user scrolled up -100px from scrollTop=300 to 200:
      // row-1 (estimated 140px) sits at [-40..+100], row-2 (measured) sits at +100px.
      const row2VisualBefore = Number.parseFloat(row2Node.style.top) - viewport.scrollTop;
      expect(row2VisualBefore).toBe(100);

      // ResizeObserver delivers row-1's real height (740px, +600px above estimate).
      observerCallback?.(
        [
          {
            target: row1Node,
            borderBoxSize: [{ blockSize: 740, inlineSize: 864 }],
            contentRect: { height: 740, width: 864 },
          } as unknown as ResizeObserverEntry,
        ],
        state.historyMeasurementObserver!,
      );

      // row-1 expanded by +600px, so scrollTop must advance by +600px (200 -> 800)
      // to keep row-2 visually stationary at +100px (0px jump on that wheel click).
      expect(viewport.scrollTop).toBe(800);
      expect(Number.parseFloat(row2Node.style.top)).toBe(900);
      expect(Number.parseFloat(row2Node.style.top) - viewport.scrollTop).toBe(100);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('does not shift scrollTop when scrolling downward reveals a tall unmeasured row at the bottom', () => {
    let observerCallback: ResizeObserverCallback | null = null;
    class CapturingResizeObserver {
      constructor(cb: ResizeObserverCallback) {
        observerCallback = cb;
      }
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
    }

    const row0Node = {
      style: { top: '0px' },
      dataset: { appServerControlEntryId: 'row-0' },
      isConnected: true,
      getBoundingClientRect: () => ({ top: 0, bottom: 300, height: 300 }),
    } as unknown as HTMLElement;
    const row1Node = {
      style: { top: '300px' },
      dataset: { appServerControlEntryId: 'row-1' },
      isConnected: true,
      getBoundingClientRect: () => ({ top: 300, bottom: 1100, height: 800 }),
    } as unknown as HTMLElement;
    const canvas = {
      className: 'agent-history-canvas',
      style: { height: '500px' },
      clientWidth: 864,
      isConnected: true,
      parentElement: null as unknown,
    };
    const viewport = {
      clientWidth: 1000,
      clientHeight: 500,
      scrollTop: 100,
      get scrollHeight() {
        return Math.max(500, Number.parseFloat(canvas.style.height) || 0);
      },
      getBoundingClientRect: () => ({ top: 0, bottom: 500 }),
    } as unknown as HTMLDivElement;
    canvas.parentElement = viewport;

    const entries = [
      { id: 'row-0', order: 1, kind: 'assistant', body: '', estimatedHeightPx: 300 },
      { id: 'row-1', order: 2, kind: 'assistant', body: '', estimatedHeightPx: 200 },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];
    const measuredHeights = new Map<string, number>([['row-0', 300]]);
    const observedHeights = new Map<string, number>([['row-0', 300]]);

    const state = {
      historyViewport: viewport,
      historyCanvas: canvas,
      historyEntries: entries,
      historyViewportSize: { width: 1000, height: 500 },
      historyAutoScrollPinned: false,
      historyScrollMode: 'browse',
      historyLastUserScrollDirection: 1,
      historyPendingJumpTargetIndex: null,
      pendingHistoryPrependAnchor: null,
      pendingHistoryLayoutAnchor: null,
      historyReaderAnchor: null,
      historyReaderResizeMeasurementPending: false,
      historyRenderedNodes: new Map([
        ['row-0', { node: row0Node, entry: entries[0], signature: '0', lastMeasuredWidthBucket: 880 }],
        ['row-1', { node: row1Node, entry: entries[1], signature: '1', lastMeasuredWidthBucket: null }],
      ]),
      historyLeadingPlaceholders: [],
      historyTrailingPlaceholders: [],
      historyMeasuredHeights: measuredHeights,
      historyObservedHeights: observedHeights,
      historyMeasuredHeightsByBucket: new Map([[880, measuredHeights]]),
      historyObservedHeightsByBucket: new Map([[880, observedHeights]]),
      historyObservedHeightSamplesByBucket: new Map([[880, new Map([['row-0', [300]]])]]),
      historyMeasuredWidthBucket: 880,
      snapshot: {
        sessionId: 'session',
        historyCount: 2,
        historyWindowStart: 0,
        historyWindowEnd: 2,
        history: [
          { entryId: 'row-0', order: 1 },
          { entryId: 'row-1', order: 2 },
        ],
      },
    } as unknown as SessionAppServerControlViewState;

    vi.stubGlobal('ResizeObserver', CapturingResizeObserver);
    vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));

    try {
      syncHistoryMeasurementObserver({
        sessionId: 'session',
        state,
        visibleEntries: [
          { key: 'row-0', offsetTopPx: 0, entry: entries[0]!, cluster: null, showAssistantBadge: false, signature: '0' },
          { key: 'row-1', offsetTopPx: 300, entry: entries[1]!, cluster: null, showAssistantBadge: false, signature: '1' },
        ],
        getState: () => state,
        scheduleHistoryRender: vi.fn(),
      });

      observerCallback?.(
        [
          {
            target: row1Node,
            borderBoxSize: [{ blockSize: 800, inlineSize: 864 }],
            contentRect: { height: 800, width: 864 },
          } as unknown as ResizeObserverEntry,
        ],
        state.historyMeasurementObserver!,
      );

      expect(viewport.scrollTop).toBe(100);
      expect(canvas.style.height).toBe('1100px');
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('compensates synchronous measurement reflow when scrolling upward into unmeasured rows', () => {
    const rowHeights: Record<string, number> = {
      'row-0': 160,
      'row-1': 680,
      'row-2': 400,
    };
    const createdNodes = new Map<string, HTMLElement>();
    const makeRowNode = (entryId: string): HTMLElement => {
      const node = {
        style: { top: '' },
        dataset: { appServerControlEntryId: entryId } as Record<string, string>,
        isConnected: true,
        getBoundingClientRect: () => ({
          top: 0,
          bottom: rowHeights[entryId] ?? 100,
          height: rowHeights[entryId] ?? 100,
        }),
      } as unknown as HTMLElement;
      createdNodes.set(entryId, node);
      return node;
    };

    const children: Node[] = [];
    const canvas = {
      className: 'agent-history-canvas',
      style: { height: '700px' },
      clientWidth: 864,
      isConnected: true,
      parentElement: null as unknown,
      childNodes: children,
      get firstChild() {
        return children[0] ?? null;
      },
      insertBefore(node: Node, before: Node | null) {
        const idx = before ? children.indexOf(before) : -1;
        if (idx >= 0) children.splice(idx, 0, node);
        else children.push(node);
        return node;
      },
      removeChild(node: Node) {
        const idx = children.indexOf(node);
        if (idx >= 0) children.splice(idx, 1);
        return node;
      },
    };
    const viewport = {
      clientWidth: 1000,
      clientHeight: 500,
      scrollTop: 200,
      get scrollHeight() {
        return Math.max(500, Number.parseFloat(canvas.style.height) || 0);
      },
      ownerDocument: { createElement: () => canvas },
      replaceChildren(node: unknown) {
        if (node === canvas) canvas.parentElement = viewport;
      },
      getBoundingClientRect: () => ({ top: 0, bottom: 500 }),
    } as unknown as HTMLDivElement;
    canvas.parentElement = viewport;

    const entries = [
      { id: 'row-0', order: 1, kind: 'assistant', tone: 'neutral', title: '', body: '', meta: '', estimatedHeightPx: 160 },
      { id: 'row-1', order: 2, kind: 'assistant', tone: 'neutral', title: '', body: '', meta: '', estimatedHeightPx: 140 },
      { id: 'row-2', order: 3, kind: 'assistant', tone: 'neutral', title: '', body: '', meta: '', estimatedHeightPx: 400 },
    ] as unknown as SessionAppServerControlViewState['historyEntries'];

    const row0Node = makeRowNode('row-0');
    const row1Node = makeRowNode('row-1');
    const row2Node = makeRowNode('row-2');
    const measuredHeights = new Map<string, number>([['row-2', 400]]);
    const observedHeights = new Map<string, number>([['row-2', 400]]);
    const panel = {
      querySelector: (selector: string) =>
        selector === '[data-agent-field="history"]' ? viewport : null,
    } as unknown as HTMLDivElement;

    const state = {
      panel,
      historyViewport: viewport,
      historyCanvas: canvas,
      historyEntries: entries,
      historyViewportSize: { width: 1000, height: 500 },
      historyAutoScrollPinned: false,
      historyScrollMode: 'browse',
      historyLastUserScrollDirection: -1,
      historyPendingJumpTargetIndex: null,
      pendingHistoryPrependAnchor: null,
      pendingHistoryLayoutAnchor: null,
      historyReaderAnchor: null,
      historyReaderResizeMeasurementPending: false,
      historyRenderedNodes: new Map([
        ['row-0', { node: row0Node, entry: entries[0], signature: '0', lastMeasuredWidthBucket: null }],
        ['row-1', { node: row1Node, entry: entries[1], signature: '1', lastMeasuredWidthBucket: null }],
        ['row-2', { node: row2Node, entry: entries[2], signature: '2', lastMeasuredWidthBucket: 880 }],
      ]),
      // Mark row-1 as observed-but-stale so viewportOnly render measures synchronously.
      historyObservedNodes: new Set([row1Node, row2Node]),
      historyLeadingPlaceholders: [],
      historyTrailingPlaceholders: [],
      historyMeasuredHeights: measuredHeights,
      historyObservedHeights: observedHeights,
      historyMeasuredHeightsByBucket: new Map([[880, measuredHeights]]),
      historyObservedHeightsByBucket: new Map([[880, observedHeights]]),
      historyObservedHeightSamplesByBucket: new Map([[880, new Map([['row-2', [400]]])]]),
      historyMeasuredWidthBucket: 880,
      historyLastVirtualWindowKey: null,
      requestBusyIds: new Set(),
      requestQuestionIndexById: {},
      requestDraftAnswersById: {},
      snapshot: {
        sessionId: 'session',
        historyCount: 3,
        historyWindowStart: 0,
        historyWindowEnd: 3,
        history: [
          { entryId: 'row-0', order: 1 },
          { entryId: 'row-1', order: 2 },
          { entryId: 'row-2', order: 3 },
        ],
        session: { state: 'running', stateLabel: 'Running' },
        currentTurn: { turnId: null, state: 'completed', stateLabel: 'Completed' },
        quickSettings: { planMode: 'off', permissionMode: 'full-access' },
        requests: [],
      },
    } as unknown as SessionAppServerControlViewState;

    vi.stubGlobal('window', { getSelection: () => null });
    vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));
    vi.stubGlobal('ResizeObserver', undefined);

    const render = createAgentHistoryRender({
      getState: () => state,
      scheduleHistoryRender: vi.fn(),
      syncAgentViewPresentation: vi.fn(),
      createHistoryEntry: (entry) => createdNodes.get(entry.id) ?? makeRowNode(entry.id),
      createRequestActionBlock: vi.fn(),
      pruneHistoryMarkdownCache: vi.fn(),
      renderRuntimeStats: vi.fn(),
    });

    try {
      render.renderHistory(panel, entries, 'session', true);

      // row-1 grew from 140 -> 680 (+540px); row-2 must remain at +100px visually.
      expect(viewport.scrollTop).toBe(740);
      expect(Number.parseFloat(row2Node.style.top)).toBe(840);
      expect(Number.parseFloat(row2Node.style.top) - viewport.scrollTop).toBe(100);
    } finally {
      vi.unstubAllGlobals();
    }
  });
});
