import { afterEach, expect, it, vi } from 'vitest';
import { createAgentHistoryRender } from './historyRender';
import type { SessionAppServerControlViewState } from './types';

vi.mock('../i18n', () => ({ t: (key: string) => key }));
vi.mock('./historyDom', () => ({
  isProposedPlanActionDisabled: vi.fn(),
  resolveToolCallOutputLineLimit: vi.fn(),
}));
vi.mock('./activationHelpers', () => ({ resolveHistoryBadgeLabel: vi.fn() }));

const ROW_HEIGHT = 100;
const VIEWPORT_HEIGHT = 700;

afterEach(() => vi.unstubAllGlobals());

const entriesBetween = (first: number, last: number) =>
  Array.from({ length: last - first + 1 }, (_, index) => ({
    id: `row-${first + index}`,
    order: first + index,
    kind: 'user',
    tone: 'neutral',
    title: '',
    body: 'text',
    meta: '',
    estimatedHeightPx: ROW_HEIGHT,
  })) as unknown as SessionAppServerControlViewState['historyEntries'];

it('fills the viewport at once when a refreshed window of another length replaces a pinned one', () => {
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe = vi.fn();
      unobserve = vi.fn();
      disconnect = vi.fn();
    },
  );
  vi.stubGlobal('window', { getSelection: () => null });
  vi.stubGlobal('getComputedStyle', () => ({ paddingTop: '0px', paddingBottom: '0px' }));

  const mounted: HTMLElement[] = [];
  const linkRows = () =>
    mounted.forEach((item, index) =>
      Object.assign(item, { parentElement: canvas, nextSibling: mounted[index + 1] ?? null }),
    );
  const canvas = {
    isConnected: true,
    parentElement: null as unknown,
    style: { height: '' },
    clientWidth: 864,
    childNodes: mounted,
    get firstChild() {
      return mounted[0] ?? null;
    },
    get lastChild() {
      return mounted.at(-1) ?? null;
    },
    insertBefore(node: HTMLElement, before: HTMLElement | null) {
      if (mounted.includes(node)) mounted.splice(mounted.indexOf(node), 1);
      mounted.splice(before ? mounted.indexOf(before) : mounted.length, 0, node);
      linkRows();
      return node;
    },
    removeChild(node: HTMLElement) {
      mounted.splice(mounted.indexOf(node), 1);
      linkRows();
      return node;
    },
  };
  const viewport = {
    clientWidth: 1000,
    clientHeight: VIEWPORT_HEIGHT,
    scrollTop: 0,
    get scrollHeight() {
      return Number.parseFloat(canvas.style.height) || 0;
    },
    ownerDocument: { createElement: () => canvas },
    replaceChildren() {
      canvas.parentElement = viewport;
    },
    scrollTo({ top }: { top: number }) {
      this.scrollTop = Math.max(0, Math.min(top, this.scrollHeight - this.clientHeight));
    },
    getBoundingClientRect: () => ({ top: 0, bottom: VIEWPORT_HEIGHT }),
  };
  const panel = {
    querySelector: (selector: string) =>
      selector === '[data-agent-field="history"]' ? viewport : null,
  } as unknown as HTMLDivElement;
  const state = {
    panel,
    historyViewport: viewport,
    historyCanvas: null,
    historyViewportSize: { width: 1000, height: VIEWPORT_HEIGHT },
    historyReaderAnchor: null,
    historyReaderResizeMeasurementPending: false,
    historyAutoScrollPinned: true,
    historyScrollMode: 'follow',
    historyPendingJumpTargetIndex: null,
    pendingHistoryPrependAnchor: null,
    pendingHistoryLayoutAnchor: null,
    historyEntries: [],
    historyRenderedNodes: new Map(),
    historyLeadingPlaceholders: [],
    historyTrailingPlaceholders: [],
    historyMeasuredWidthBucket: 0,
    historyLastVirtualWindowKey: null,
    historyNavigatorMode: 'follow-live',
    requestBusyIds: new Set(),
    requestQuestionIndexById: {},
    snapshot: null,
  } as unknown as SessionAppServerControlViewState;
  const render = createAgentHistoryRender({
    getState: () => state,
    scheduleHistoryRender: vi.fn(),
    syncAgentViewPresentation: vi.fn(),
    createHistoryEntry: (entry) => {
      const node = {
        dataset: { appServerControlEntryId: entry.id },
        style: { top: '', bottom: '' },
        isConnected: true,
        getBoundingClientRect: () => ({
          height: ROW_HEIGHT,
          top: Number.parseFloat(node.style.top) - viewport.scrollTop,
          bottom: Number.parseFloat(node.style.top) - viewport.scrollTop + ROW_HEIGHT,
        }),
      };
      return node as unknown as HTMLElement;
    },
    createHistoryPlaceholderBlock: () =>
      ({ className: '', dataset: {}, style: {}, setAttribute: vi.fn() }) as unknown as HTMLElement,
    createRequestActionBlock: vi.fn(),
    pruneHistoryMarkdownCache: vi.fn(),
    renderRuntimeStats: vi.fn(),
  });
  const visibleRows = () =>
    mounted
      .filter((node) => node.dataset.appServerControlEntryId)
      .filter((node) => {
        const { top, bottom } = node.getBoundingClientRect();
        return bottom > 0 && top < VIEWPORT_HEIGHT;
      })
      .map((node) => node.dataset.appServerControlEntryId);
  const lastSeven = ['row-194', 'row-195', 'row-196', 'row-197', 'row-198', 'row-199', 'row-200'];

  render.renderHistory(panel, entriesBetween(121, 200), 'session');
  render.renderHistory(panel, entriesBetween(121, 200), 'session');
  expect(visibleRows()).toEqual(lastSeven);

  render.renderHistory(panel, entriesBetween(1, 200), 'session');
  expect(visibleRows()).toEqual(lastSeven);

  render.renderHistory(panel, entriesBetween(161, 200), 'session');
  expect(visibleRows()).toEqual(lastSeven);
});
