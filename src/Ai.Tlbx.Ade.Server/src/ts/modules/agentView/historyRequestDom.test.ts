import { afterEach, describe, expect, it, vi } from 'vitest';
import { createRequestActionBlock, syncRequestInteractionState } from './historyRequestDom';
import type { AppServerControlHistoryRequestSummary } from '../../api/client';
import type { SessionAppServerControlViewState } from './types';

interface FakeNode {
  tagName: string;
  className: string;
  textContent: string;
  dataset: Record<string, string>;
  type?: string;
  name?: string;
  value?: string;
  checked?: boolean;
  disabled?: boolean;
  children: FakeNode[];
  listeners: Record<string, Array<(event: unknown) => void>>;
  appendChild: (child: FakeNode) => FakeNode;
  append: (...nodes: FakeNode[]) => void;
  addEventListener: (event: string, listener: (event: unknown) => void) => void;
  setAttribute: (name: string, value: string) => void;
  querySelector: (selector: string) => FakeNode | null;
  querySelectorAll: (selector: string) => FakeNode[];
}

function createFakeElement(tag: string): FakeNode {
  const node: FakeNode = {
    tagName: tag.toUpperCase(),
    className: '',
    textContent: '',
    dataset: {},
    children: [],
    listeners: {},
    appendChild(child) {
      this.children.push(child);
      return child;
    },
    append(...nodes) {
      this.children.push(...nodes);
    },
    addEventListener(event, listener) {
      (this.listeners[event] ??= []).push(listener);
    },
    setAttribute() {},
    querySelector(selector) {
      return this.querySelectorAll(selector)[0] ?? null;
    },
    querySelectorAll(selector) {
      const results: FakeNode[] = [];
      const visit = (current: FakeNode): void => {
        for (const child of current.children) {
          if (
            (selector === 'button[type="submit"]' &&
              child.tagName === 'BUTTON' &&
              child.type === 'submit') ||
            (selector === '.agent-request-field-label' &&
              child.className.split(' ').includes('agent-request-field-label'))
          ) {
            results.push(child);
          }
          visit(child);
        }
      };
      visit(this);
      return results;
    },
  };
  return node;
}

function createState(): SessionAppServerControlViewState {
  return {
    requestBusyIds: new Set<string>(),
    requestDraftAnswersById: {},
    requestQuestionIndexById: {},
    snapshot: null,
  } as unknown as SessionAppServerControlViewState;
}

describe('historyRequestDom interview form', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('releases closed and removed requests while preserving open actions', () => {
    const state = createState();
    state.requestBusyIds = new Set(['open', 'closed', 'gone']);
    syncRequestInteractionState(state, [
      { requestId: 'open', state: 'open' },
      { requestId: 'closed', state: 'resolved' },
    ] as AppServerControlHistoryRequestSummary[]);
    expect([...state.requestBusyIds]).toEqual(['open']);
  });

  it('allows advancing past optional questions without an answer while gating required ones', () => {
    vi.stubGlobal('document', {
      createElement: (tag: string) => createFakeElement(tag),
    });

    const state = createState();
    const deps = {
      getState: () => state,
      refreshAppServerControlSnapshot: vi.fn(async () => {}),
      renderCurrentAgentView: vi.fn(),
      logWarn: vi.fn(),
    };
    const request: AppServerControlHistoryRequestSummary = {
      requestId: 'acp-elicitation:test-1',
      turnId: 'turn-1',
      kind: 'interview',
      kindLabel: 'Interview',
      state: 'open',
      detail: null,
      decision: null,
      questions: [
        {
          id: 'q1',
          header: '',
          question: 'Required question?',
          multiSelect: false,
          allowCustomAnswer: true,
          isSecret: false,
          optional: false,
          options: [
            { value: '1', label: 'Option A', description: '' },
            { value: '2', label: 'Option B', description: '' },
          ],
        },
        {
          id: 'q2',
          header: 'Extra notes',
          question: 'Optional notes?',
          multiSelect: false,
          allowCustomAnswer: true,
          isSecret: false,
          optional: true,
          options: [],
        },
      ],
      answers: [],
      updatedAt: '2026-12-09T21:00:00Z',
    };

    const firstStep = createRequestActionBlock({
      busy: false,
      deps,
      appServerControlFormat: (_key, fallback) => fallback,
      appServerControlText: (_key, fallback) => fallback,
      request,
      sessionId: 'sess-1',
      surface: 'history',
      state,
    }) as unknown as FakeNode;
    const firstSubmit = firstStep.querySelector('button[type="submit"]');
    expect(firstSubmit?.disabled).toBe(true);
    expect(
      firstStep.querySelectorAll('.agent-request-field-label').map((n) => n.textContent),
    ).toContain('1 / 2');

    state.requestQuestionIndexById[request.requestId] = 1;
    const secondStep = createRequestActionBlock({
      busy: false,
      deps,
      appServerControlFormat: (_key, fallback) => fallback,
      appServerControlText: (_key, fallback) => fallback,
      request,
      sessionId: 'sess-1',
      surface: 'history',
      state,
    }) as unknown as FakeNode;
    const secondSubmit = secondStep.querySelector('button[type="submit"]');
    expect(secondSubmit?.disabled).toBe(false);
    expect(
      secondStep.querySelectorAll('.agent-request-field-label').map((n) => n.textContent),
    ).toContain('2 / 2');
  });
});
