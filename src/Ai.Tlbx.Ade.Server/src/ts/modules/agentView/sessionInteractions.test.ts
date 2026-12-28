import { afterEach, describe, expect, it, vi } from 'vitest';
import { createUsageHistoryLoader } from './sessionTools';
import { openSessionAutomation } from './sessionAutomation';
import { dismissBtwCard, submitBtwQuestion, showBtwError } from './btwOverlay';
import { createHistoryFileReview } from './historyFileReview';
import {
  applyFetchedAppServerControlHistoryWindow,
  beginHiddenHistoryRefresh,
} from './historyWindowState';
import type { SessionAppServerControlViewState } from './types';

const api = vi.hoisted(() => ({
  getUsageHistory: vi.fn(),
  sessionAutomation: vi.fn(),
  askAgentSideQuestion: vi.fn(),
  listen: vi.fn(),
  readFileDocument: vi.fn(),
  viewer: vi.fn(),
}));
vi.mock('../../api/client', () => api);
vi.mock('../../stores', () => ({ getSession: () => ({}), $sessions: { listen: api.listen } }));
vi.mock('../navigation/backButtonGuard', () => ({ registerBackButtonLayer: () => () => {} }));
vi.mock('../i18n', () => ({ t: (key: string) => key }));
vi.mock('../terminal/fileDrop', () => ({
  showDropToast: (error: string) => {
    throw new Error(error);
  },
}));
vi.mock('./usageView', () => ({}));
vi.mock('../../utils/markdown', () => ({ renderMarkdownFragment: () => '' }));
vi.mock('../fileViewer/documentApi', () => ({ readFileDocument: api.readFileDocument }));
vi.mock('../fileViewer/rendering', () => ({ createLineNumberedViewer: api.viewer }));
vi.mock('../git/gitApi', () => ({ fetchGitRepoRoots: async () => [] }));
vi.mock('../git/gitDiffView', () => ({}));
vi.mock('../appServerControl/input', () => ({
  syncAppServerControlTurnExecutionState: vi.fn(),
}));
vi.mock('../appServerControl/goals', () => ({
  syncAppServerControlGoal: vi.fn(),
}));
vi.mock('../appServerControl/quickSettings', () => ({
  syncAppServerControlQuickSettingsFromHistory: vi.fn(),
}));
vi.mock('./historyProcessing', () => ({}));

class Control extends EventTarget {
  style = {};
  isConnected = true;
  value = '';
  textContent = '';
  className = '';
  children: Control[] = [];
  fields = new Map<string, Control>();
  classList = { add: vi.fn(), remove: vi.fn(), toggle: vi.fn() };
  setAttribute = vi.fn();
  setPointerCapture = vi.fn();
  hasPointerCapture = () => false;
  getBoundingClientRect = () => ({ left: 0, top: 0 });
  focus = vi.fn();
  remove = vi.fn();
  close = vi.fn();
  showModal = vi.fn();
  closest = () => null;
  querySelectorAll = () => [];
  querySelector(key: string) {
    if (key.includes(':invalid')) return null;
    if (!this.fields.has(key)) this.fields.set(key, new Control());
    return this.fields.get(key)!;
  }
  append(...nodes: Control[]) {
    this.children.push(...nodes);
  }
  replaceChildren(...nodes: Control[]) {
    this.children = nodes;
  }
  fire(type: string, fields = {}) {
    this.dispatchEvent(Object.assign(new Event(type), fields));
  }
}

function setup() {
  const nodes: Control[] = [];
  const document = {
    body: new Control(),
    createElement: () => {
      const el = new Control();
      nodes.push(el);
      return el;
    },
  };
  vi.stubGlobal('document', document);
  vi.stubGlobal('Element', Control);
  vi.stubGlobal('window', { document, addEventListener: vi.fn(), setTimeout, clearTimeout });
  return { nodes, body: document.body };
}

afterEach(() => {
  dismissBtwCard('s');
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

describe('session interactions', () => {
  it('lets only the last usage range publish rows, errors or completion', async () => {
    const old = Promise.withResolvers<unknown>();
    const newer = Promise.withResolvers<unknown>();
    api.getUsageHistory.mockReturnValueOnce(old.promise).mockReturnValueOnce(newer.promise);
    const render = vi.fn();
    const loader = createUsageHistoryLoader(render);
    const first = loader.load(30);
    const second = loader.load(90);
    expect(api.getUsageHistory.mock.calls).toEqual([[30], [90]]);
    old.resolve({ days: 30 });
    await first;
    expect(loader.state).toEqual({ phase: 'loading', days: 90 });
    newer.resolve({ days: 90 });
    await second;
    expect(loader.state).toEqual({ phase: 'ready', days: 90, data: { days: 90 } });
    const late = Promise.withResolvers<unknown>();
    api.getUsageHistory.mockReturnValueOnce(late.promise).mockResolvedValueOnce('latest');
    const obsolete = loader.load(30);
    await loader.load(90);
    late.reject(new Error('late'));
    await obsolete;
    expect(loader.state).toEqual({ phase: 'ready', days: 90, data: 'latest' });
  });

  it('keeps delete confirmation and the same preview request across session ticks', async () => {
    vi.useFakeTimers();
    const { body } = setup();
    api.listen.mockReturnValue(() => {});
    api.sessionAutomation
      .mockResolvedValueOnce({
        config: {
          prompt: 'test',
          schedule: 'interval',
          intervalMinutes: 30,
          cron: '',
          dailyTimes: [],
          jitterMinutes: 0,
          quietFrom: null,
          quietUntil: null,
          queueLimit: 1,
        },
        hostTime: '2026-01-01T10:00',
      })
      .mockReturnValueOnce(new Promise(() => {}))
      .mockResolvedValueOnce({});
    await openSessionAutomation('s');
    const dialog = body.children[0]!;
    dialog.querySelector('input[name="every"]')!.value = '45';
    dialog.querySelector('form')!.fire('input');
    vi.advanceTimersByTime(251);
    const remove = dialog.querySelector('.automation-remove')!;
    remove.fire('click');
    api.listen.mock.calls[0]![0]({ s: { automation: { runs: 2 } } });
    expect(remove.textContent).toBe('automation.confirm');
    expect(api.sessionAutomation.mock.calls[1]![2].aborted).toBe(false);
    vi.advanceTimersByTime(300);
    expect(api.sessionAutomation).toHaveBeenCalledTimes(2);
    remove.fire('click');
    expect(api.sessionAutomation).toHaveBeenLastCalledWith('s', { type: 'remove' });
    await Promise.resolve();
  });

  it('ends a lost drag, serializes side questions and discards late results after dismissal', async () => {
    const { body } = setup();
    const pending = Promise.withResolvers<unknown>();
    api.askAgentSideQuestion.mockReturnValueOnce(pending.promise);
    const first = submitBtwQuestion('s', 'one');
    await submitBtwQuestion('s', 'two');
    expect(api.askAgentSideQuestion).toHaveBeenCalledTimes(1);
    const root = body.children[0]!;
    const header = root.children[0]!;
    header.fire('pointerdown', { button: 0, pointerId: 1, clientX: 1, clientY: 2 });
    header.fire('lostpointercapture', { pointerId: 1 });
    expect(root.classList.remove).toHaveBeenCalledWith('is-dragging');
    expect(root.children[2]!.children[0]!.value).toBe('two');
    dismissBtwCard('s');
    pending.resolve({ answer: 'late' });
    await first;
    showBtwError('s', 'one', 'late');
    expect(root.remove).toHaveBeenCalledOnce();
    expect(body.children).toHaveLength(1);
  });

  it.each(['failed', 'superseded'])(
    'keeps the previous file page after a %s read',
    async (mode) => {
      const { nodes } = setup();
      const pending = Promise.withResolvers<unknown>();
      const page = { content: 'first', isTruncated: true, nextOffset: 50, size: 100 };
      api.readFileDocument.mockResolvedValueOnce(page).mockReturnValueOnce(pending.promise);
      api.viewer.mockReturnValue({ root: new Control() });
      createHistoryFileReview(
        's',
        'file',
        new Control() as unknown as HTMLElement,
        new AbortController().signal,
      );
      await Promise.resolve();
      nodes.find((node) => node.textContent === 'fileViewer.nextPage')!.fire('click');
      expect(api.readFileDocument.mock.calls[1]![4]).toBe(50);
      if (mode === 'failed') {
        pending.reject(new Error('failed'));
        await Promise.resolve();
      }
      nodes
        .find((node) => node.textContent === 'appServerControl.files.currentFile')!
        .fire('click');
      pending.resolve({ ...page, content: 'stale' });
      await Promise.resolve();
      expect(api.readFileDocument).toHaveBeenCalledTimes(2);
      expect(api.viewer.mock.calls.map((call) => call[0])).toEqual(['first', 'first']);
    },
  );

  it('reserves the revision for hidden compaction only when paging is idle', () => {
    const state = {
      snapshot: {},
      historyAutoScrollPinned: true,
      historyPendingViewportSnapshot: {},
    } as unknown as SessionAppServerControlViewState;
    expect(beginHiddenHistoryRefresh(state)).toBe(false);
    state.historyPendingViewportSnapshot = null;
    expect(beginHiddenHistoryRefresh(state)).toBe(true);
    expect(state.refreshInFlight).toBe(true);
    expect(beginHiddenHistoryRefresh(state)).toBe(false);
  });

  it('accepts a matching-revision older browse window during streaming while rejecting stale revisions', () => {
    const baseSnapshot = {
      sessionId: 's',
      provider: 'codex',
      generatedAt: '2026-12-27T18:00:00Z',
      latestSequence: 105,
      historyCount: 500,
      historyWindowStart: 420,
      historyWindowEnd: 500,
      hasOlderHistory: true,
      hasNewerHistory: false,
      session: { state: 'running', stateLabel: 'Running' },
      thread: { threadId: 't1', state: 'ready', stateLabel: 'Ready' },
      currentTurn: { turnId: 'turn-live', state: 'running', stateLabel: 'Running' },
      quickSettings: { planMode: 'off', permissionMode: 'full-access' },
      streams: {
        assistantText: 'streaming tail',
        reasoningText: '',
        reasoningSummaryText: '',
        planText: '',
        commandOutput: '',
        fileChangeOutput: '',
        unifiedDiff: '',
      },
      history: [],
      items: [],
      requests: [],
      notices: [],
    };
    const state = {
      snapshot: structuredClone(baseSnapshot),
      historyAutoScrollPinned: false,
      historyWindowRevision: 'rev-1',
      historyWindowStart: 420,
      historyWindowCount: 80,
      historyWindowTargetCount: 80,
      streamConnected: true,
      disconnectStream: null,
    } as unknown as SessionAppServerControlViewState;

    const olderWindow = {
      ...structuredClone(baseSnapshot),
      windowRevision: 'rev-1',
      latestSequence: 103,
      historyCount: 499,
      historyWindowStart: 300,
      historyWindowEnd: 420,
      hasOlderHistory: true,
      hasNewerHistory: true,
      currentTurn: { turnId: 'turn-live', state: 'starting', stateLabel: 'Starting' },
      streams: { ...baseSnapshot.streams, assistantText: 'older tail' },
    };

    expect(applyFetchedAppServerControlHistoryWindow('s', state, olderWindow)).toBe(true);
    expect(state.snapshot?.historyWindowStart).toBe(300);
    expect(state.snapshot?.historyWindowEnd).toBe(420);
    expect(state.snapshot?.latestSequence).toBe(105);
    expect(state.snapshot?.historyCount).toBe(500);
    expect(state.snapshot?.hasNewerHistory).toBe(true);
    expect(state.snapshot?.streams.assistantText).toBe('streaming tail');

    // A stale revision or stale pinned live-edge window must still be rejected.
    expect(
      applyFetchedAppServerControlHistoryWindow('s', state, {
        ...olderWindow,
        windowRevision: 'rev-stale',
      }),
    ).toBe(false);
    state.historyAutoScrollPinned = true;
    expect(
      applyFetchedAppServerControlHistoryWindow('s', state, {
        ...olderWindow,
        windowRevision: 'rev-1',
        latestSequence: 102,
      }),
    ).toBe(false);
  });
});
