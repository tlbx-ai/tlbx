import { describe, expect, it, vi } from 'vitest';
import {
  applyHistoryWheelStep,
  classifyHistoryWheelInput,
  computeHistoryWheelFrameStep,
  HISTORY_DISCRETE_WHEEL_LINE_PX,
  queueDiscreteHistoryWheelDelta,
  resolveDiscreteHistoryWheelDeltaPx,
  resolveHistoryWheelMotion,
} from './historyWheel';
import { createAgentHistoryRender } from './historyRender';
import type { AppServerControlHistoryEntry, SessionAppServerControlViewState } from './types';

describe('history wheel carry across kernel replacement', () => {
  it('keeps only the gesture that the new kernel cannot consume', () => {
    const first = resolveHistoryWheelMotion({
      scrollTop: 400,
      scrollHeight: 1000,
      clientHeight: 500,
      deltaY: 700,
      hasMore: true,
    });
    expect(first).toEqual({ scrollTop: 500, remainingDeltaPx: 600 });
    expect(
      resolveHistoryWheelMotion({
        scrollTop: 1000,
        scrollHeight: 3000,
        clientHeight: 500,
        deltaY: first.remainingDeltaPx,
        hasMore: true,
      }),
    ).toEqual({ scrollTop: 1600, remainingDeltaPx: 0 });
  });
  it('consumes upward motion in the new prefix coordinates before rows mount', () => {
    expect(
      resolveHistoryWheelMotion({
        scrollTop: 2500,
        scrollHeight: 5000,
        clientHeight: 700,
        deltaY: -1800,
        hasMore: true,
      }),
    ).toEqual({ scrollTop: 700, remainingDeltaPx: 0 });
  });
  it('ends a gesture at the canonical boundary and handles a short kernel', () => {
    expect(
      resolveHistoryWheelMotion({
        scrollTop: 0,
        scrollHeight: 200,
        clientHeight: 700,
        deltaY: -1800,
        hasMore: false,
      }),
    ).toEqual({ scrollTop: 0, remainingDeltaPx: 0 });
  });
  it('does not count automatic resize clamping as wheel consumption', () => {
    expect(
      resolveHistoryWheelMotion({
        scrollTop: 4000,
        scrollHeight: 1000,
        clientHeight: 500,
        deltaY: -100,
        hasMore: true,
      }),
    ).toEqual({ scrollTop: 400, remainingDeltaPx: 0 });
  });
});

describe('discrete pixel-based mouse wheel controller', () => {
  const baseEvent = {
    isTrusted: true,
    ctrlKey: false,
    metaKey: false,
    altKey: false,
    shiftKey: false,
    defaultPrevented: false,
    deltaX: 0,
    deltaY: -100,
    deltaMode: 0,
  };

  it('classifies discrete desktop mouse wheels separately from trackpad and synthetic events', () => {
    expect(classifyHistoryWheelInput(baseEvent, 1000, 0).mode).toBe('discrete');
    expect(
      classifyHistoryWheelInput({ ...baseEvent, deltaY: -3, deltaMode: 1 }, 1000, 0).mode,
    ).toBe('discrete');
    expect(
      classifyHistoryWheelInput({ ...baseEvent, deltaY: -1, deltaMode: 2 }, 1000, 0).mode,
    ).toBe('discrete');

    // Fine touchpad / trackpad scroll stays native and holds native mode across fast flicks
    const trackpadStart = classifyHistoryWheelInput({ ...baseEvent, deltaY: -12 }, 1000, 0);
    expect(trackpadStart.mode).toBe('native');
    expect(trackpadStart.nextLastTrackpadAtMs).toBe(1000);
    const fastTrackpadFlick = classifyHistoryWheelInput(
      { ...baseEvent, deltaY: -90 },
      1150,
      trackpadStart.nextLastTrackpadAtMs,
    );
    expect(fastTrackpadFlick.mode).toBe('native');

    // After the trackpad hold window expires, discrete mouse wheel clicks engage again
    expect(
      classifyHistoryWheelInput(
        { ...baseEvent, deltaY: -100 },
        2000,
        fastTrackpadFlick.nextLastTrackpadAtMs,
      ).mode,
    ).toBe('discrete');

    // 2D horizontal pan, modifiers, and synthetic probe events stay native
    expect(classifyHistoryWheelInput({ ...baseEvent, deltaX: 2 }, 5000, 0).mode).toBe('native');
    expect(classifyHistoryWheelInput({ ...baseEvent, shiftKey: true }, 5000, 0).mode).toBe(
      'native',
    );
    expect(classifyHistoryWheelInput({ ...baseEvent, ctrlKey: true }, 5000, 0).mode).toBe('native');
    expect(classifyHistoryWheelInput({ ...baseEvent, isTrusted: false }, 5000, 0).mode).toBe(
      'native',
    );
  });

  it('normalizes wheel deltas strictly in CSS pixels and reverses direction immediately', () => {
    expect(resolveDiscreteHistoryWheelDeltaPx({ deltaY: -100, deltaMode: 0 }, 800)).toBe(-100);
    expect(resolveDiscreteHistoryWheelDeltaPx({ deltaY: -3, deltaMode: 1 }, 800)).toBe(
      -3 * HISTORY_DISCRETE_WHEEL_LINE_PX,
    );
    expect(resolveDiscreteHistoryWheelDeltaPx({ deltaY: -1, deltaMode: 2 }, 800)).toBe(-680);

    expect(queueDiscreteHistoryWheelDelta(-80, -100, 800)).toBe(-180);
    expect(queueDiscreteHistoryWheelDelta(-180, 100, 800)).toBe(100);
  });

  it('hands off unspent edge delta to kernel carry without double-accounting', () => {
    const viewport = { scrollTop: 25, scrollHeight: 2000, clientHeight: 800 };
    const step = applyHistoryWheelStep({
      viewport,
      remainingPx: -100,
      dtMs: 16.67,
      reducedMotion: true,
      hasOlderHistory: true,
      hasNewerHistory: false,
    });
    expect(viewport.scrollTop).toBe(0);
    expect(step.appliedPx).toBe(-25);
    expect(step.nextRemainingPx).toBe(0);
    expect(step.overflowDeltaPx).toBe(-75);
    expect(step.done).toBe(true);
  });

  it('settles smooth animation steps to the exact pixel budget', () => {
    let remaining = -100;
    let totalApplied = 0;
    for (let frame = 0; frame < 60 && remaining !== 0; frame++) {
      const { stepPx, nextRemainingPx } = computeHistoryWheelFrameStep(remaining, 16.67, false);
      totalApplied += stepPx;
      remaining = nextRemainingPx;
    }
    expect(remaining).toBe(0);
    expect(totalApplied).toBeCloseTo(-100, 6);
  });

  it('scrolls the exact same visual pixels per wheel notch across short and long unmeasured messages', () => {
    const measureWheelDistance = (
      entries: AppServerControlHistoryEntry[],
      actualHeights: Record<string, number>,
    ) => {
      let observerCb: ResizeObserverCallback | null = null;
      const pendingObserve: HTMLElement[] = [];
      class FakeRO {
        constructor(cb: ResizeObserverCallback) {
          observerCb = cb;
        }
        observe(el: HTMLElement) {
          pendingObserve.push(el);
        }
        unobserve() {}
        disconnect() {
          pendingObserve.length = 0;
        }
      }

      const children: HTMLElement[] = [];
      const canvas = {
        className: 'agent-history-canvas',
        style: { height: '0px' },
        clientWidth: 864,
        offsetHeight: 0,
        isConnected: true,
        parentElement: null as unknown,
        childNodes: children,
        get firstChild() {
          return children[0] ?? null;
        },
        insertBefore(node: HTMLElement, before: HTMLElement | null) {
          const idx = before ? children.indexOf(before) : -1;
          if (idx >= 0) children.splice(idx, 0, node);
          else children.push(node);
          return node;
        },
        removeChild(node: HTMLElement) {
          const idx = children.indexOf(node);
          if (idx >= 0) children.splice(idx, 1);
          return node;
        },
        addEventListener() {},
      };

      let scrollTopVal = 0;
      const viewport = {
        clientWidth: 1000,
        clientHeight: 800,
        get scrollTop() {
          return scrollTopVal;
        },
        set scrollTop(v: number) {
          scrollTopVal = v;
        },
        get scrollHeight() {
          return Math.max(800, Number.parseFloat(canvas.style.height) || 0);
        },
        ownerDocument: {
          createElement: (tag: string) =>
            tag === 'div' ? canvas : { style: {}, dataset: {}, className: '' },
        },
        replaceChildren(node: unknown) {
          if (node === canvas) canvas.parentElement = viewport;
        },
        getBoundingClientRect: () => ({ top: 0, bottom: 800, height: 800 }),
        scrollTo({ top }: { top: number }) {
          scrollTopVal = Math.max(0, Math.min(top, viewport.scrollHeight - 800));
        },
      } as unknown as HTMLDivElement;

      const panel = {
        dataset: {},
        querySelector: (sel: string) => (sel === '[data-agent-field="history"]' ? viewport : null),
      } as unknown as HTMLDivElement;

      const state = {
        panel,
        historyViewport: viewport,
        historyCanvas: null,
        historyEntries: entries,
        historyViewportSize: { width: 1000, height: 800 },
        historyAutoScrollPinned: true,
        historyScrollMode: 'follow',
        historyNavigatorMode: 'follow-live',
        historyLastUserScrollDirection: 0,
        historyLastUserScrollIntentAt: 0,
        historyPendingJumpTargetIndex: null,
        historyPendingJumpAlign: null,
        historyJumpTargetEntryId: null,
        pendingHistoryPrependAnchor: null,
        pendingHistoryLayoutAnchor: null,
        historyReaderAnchor: null,
        historyReaderResizeMeasurementPending: false,
        historyRenderedNodes: new Map(),
        historyRetainedNodes: new Map(),
        historyLeadingPlaceholders: [],
        historyTrailingPlaceholders: [],
        historyMeasuredHeights: new Map(),
        historyObservedHeights: new Map(),
        historyMeasuredHeightsByBucket: new Map(),
        historyObservedHeightsByBucket: new Map(),
        historyObservedHeightSamplesByBucket: new Map(),
        historyMeasuredWidthBucket: 0,
        historyLastVirtualWindowKey: null,
        historyPendingWheelDeltaPx: 0,
        historyLastScrollMetrics: null,
        historyViewportSyncSuppressUntil: 0,
        historyLastVoidSyncScrollTop: null,
        historyNavigatorAnchorIndex: null,
        historyNavigatorVisibleCount: null,
        historyNavigatorDragMapping: null,
        historyNavigatorDragTargetIndex: null,
        historyProgressNav: null,
        historyProgressThumb: null,
        snapshot: {
          sessionId: 's1',
          historyCount: entries.length,
          historyWindowStart: 0,
          historyWindowEnd: entries.length,
          hasOlderHistory: false,
          hasNewerHistory: false,
          history: entries.map((e, i) => ({ entryId: e.id, order: i + 1 })),
          requests: [],
          session: { agentName: 'Codex' },
          currentTurn: { state: 'idle' },
          quickSettings: { model: 'gpt-6-astra' },
        },
      } as unknown as SessionAppServerControlViewState;

      let scheduledRender = false;
      const render = createAgentHistoryRender({
        getState: () => state,
        scheduleHistoryRender: () => {
          scheduledRender = true;
        },
        syncAgentViewPresentation: () => {},
        createHistoryEntry: (entry) => {
          const node = {
            style: { top: '', bottom: '' },
            dataset: { appServerControlEntryId: entry.id } as Record<string, string>,
            isConnected: true,
            get parentElement() {
              return canvas;
            },
            getBoundingClientRect: () => {
              const top = (Number.parseFloat(node.style.top) || 0) - scrollTopVal;
              const h = actualHeights[entry.id] ?? 100;
              return { top, bottom: top + h, height: h };
            },
          } as unknown as HTMLElement;
          return node;
        },
        createRequestActionBlock: () => ({}) as HTMLElement,
        pruneHistoryMarkdownCache: () => {},
        renderRuntimeStats: () => {},
      });

      const flushRO = () => {
        let guard = 0;
        while (pendingObserve.length > 0 && guard++ < 10) {
          const batch = pendingObserve.splice(0);
          observerCb?.(
            batch.map((el) => {
              const id = el.dataset.appServerControlEntryId!;
              const h = actualHeights[id] ?? 100;
              return {
                target: el,
                borderBoxSize: [{ blockSize: h, inlineSize: 864 }],
                contentRect: { height: h, width: 864 },
              } as unknown as ResizeObserverEntry;
            }),
            state.historyMeasurementObserver!,
          );
          if (scheduledRender) {
            scheduledRender = false;
            render.renderHistory(panel, entries, 's1', true);
          }
        }
      };

      vi.stubGlobal('ResizeObserver', FakeRO);
      vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));
      vi.stubGlobal('document', {
        createElement: () => ({ style: {}, dataset: {}, className: '' }),
      });
      vi.stubGlobal('window', { getSelection: () => null, innerWidth: 1000 });

      try {
        render.renderHistory(panel, entries, 's1', false);
        flushRO();
        state.historyAutoScrollPinned = false;
        state.historyScrollMode = 'browse';
        state.historyLastUserScrollDirection = -1;
        state.historyLastUserScrollIntentAt = Date.now();

        const moves: number[] = [];
        for (let click = 0; click < 15; click++) {
          let anchor: { id: string; top: number } | null = null;
          for (const [id, r] of state.historyRenderedNodes) {
            const rect = r.node.getBoundingClientRect();
            if (rect.bottom > 10 && rect.top < 790) {
              const dist = Math.abs((rect.top + rect.bottom) / 2 - 400);
              if (!anchor || dist < Math.abs(anchor.top - 400)) anchor = { id, top: rect.top };
            }
          }
          expect(anchor).not.toBeNull();
          const beforeTop = anchor!.top;
          let remaining = queueDiscreteHistoryWheelDelta(0, -100, viewport.clientHeight);
          for (let frame = 0; frame < 40 && remaining !== 0; frame++) {
            const step = applyHistoryWheelStep({
              viewport,
              remainingPx: remaining,
              dtMs: 16.67,
              reducedMotion: false,
              hasOlderHistory: false,
              hasNewerHistory: false,
            });
            remaining = step.nextRemainingPx;
            if (render.shouldRenderForViewportScroll(state)) {
              render.renderHistory(panel, entries, 's1', true);
            }
            flushRO();
          }
          const afterTop = state.historyRenderedNodes
            .get(anchor!.id)!
            .node.getBoundingClientRect().top;
          moves.push(afterTop - beforeTop);
        }
        return moves;
      } finally {
        vi.unstubAllGlobals();
      }
    };

    const shortEntries: AppServerControlHistoryEntry[] = [];
    const shortHeights: Record<string, number> = {};
    for (let i = 0; i < 200; i++) {
      const id = `short-${i}`;
      shortEntries.push({
        id,
        order: i + 1,
        kind: 'assistant',
        tone: 'neutral',
        label: 'Agent',
        title: '',
        body: 'Done.',
        meta: '',
        estimatedHeightPx: 70,
      } as AppServerControlHistoryEntry);
      shortHeights[id] = 38;
    }

    const longEntries: AppServerControlHistoryEntry[] = [];
    const longHeights: Record<string, number> = {};
    const longBody = Array.from(
      { length: 35 },
      (_, k) => `Line ${k + 1}: Explaining the architecture and implementation details thoroughly.`,
    ).join('\n');
    for (let i = 0; i < 200; i++) {
      const id = `long-${i}`;
      longEntries.push({
        id,
        order: i + 1,
        kind: 'assistant',
        tone: 'neutral',
        label: 'Agent',
        title: '',
        body: longBody,
        meta: '',
        estimatedHeightPx: 472,
      } as AppServerControlHistoryEntry);
      longHeights[id] = 750;
    }

    const shortMoves = measureWheelDistance(shortEntries, shortHeights);
    const longMoves = measureWheelDistance(longEntries, longHeights);
    for (const move of shortMoves) {
      expect(move).toBeCloseTo(100, 1);
    }
    for (const move of longMoves) {
      expect(move).toBeCloseTo(100, 1);
    }
  });
});
