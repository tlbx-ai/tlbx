import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  getComputerUseSessionState,
  handleComputerUseWsMessage,
  initializeComputerUseBar,
} from './computerUseBar';

interface FakeNode {
  tagName: string;
  className: string;
  textContent: string;
  hidden: boolean;
  disabled?: boolean;
  dataset: Record<string, string>;
  children: FakeNode[];
  prepend: (node: FakeNode) => void;
  append: (...nodes: FakeNode[]) => void;
  addEventListener: (event: string, listener: () => void) => void;
  setAttribute: (name: string, value: string) => void;
}

function makeFakeElement(tag: string): FakeNode {
  return {
    tagName: tag.toUpperCase(),
    className: '',
    textContent: '',
    hidden: false,
    dataset: {},
    children: [],
    prepend(node) {
      this.children.unshift(node);
    },
    append(...nodes) {
      this.children.push(...nodes);
    },
    addEventListener() {},
    setAttribute() {},
  };
}

describe('computerUseBar', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('tracks pending approval and active kill-switch states per session', () => {
    const listeners = new Map<string, Array<() => void>>();
    vi.stubGlobal('window', {
      addEventListener: (name: string, fn: () => void) => {
        (listeners.get(name) ?? listeners.set(name, []).get(name)!).push(fn);
      },
      dispatchEvent: (ev: { type: string }) => {
        for (const fn of listeners.get(ev.type) ?? []) fn();
        return true;
      },
    });
    vi.stubGlobal('CustomEvent', class {
      constructor(public type: string) {}
    });
    vi.stubGlobal('document', {
      createElement: (tag: string) => makeFakeElement(tag),
    });

    const host = makeFakeElement('div');
    const sync = initializeComputerUseBar({
      host: host as unknown as HTMLElement,
      activeSession: () => 'sess-1',
    });

    const bar = host.children[0]!;
    expect(bar.hidden).toBe(true);

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: true,
      sessionId: 'sess-1',
      approvalState: 'pending',
      isExecuting: false,
      lastAction: 'Awaiting user approval',
    });
    sync();
    expect(bar.hidden).toBe(false);
    expect(bar.dataset.state).toBe('pending');
    expect(getComputerUseSessionState('sess-1').approvalState).toBe('pending');

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: true,
      sessionId: 'sess-1',
      approvalState: 'approved',
      isExecuting: true,
      lastAction: 'step 1/2: click',
    });
    sync();
    expect(bar.hidden).toBe(false);
    expect(bar.dataset.state).toBe('approved');
    expect(bar.dataset.executing).toBe('true');

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: false,
      sessionId: '',
      approvalState: 'disabled',
      isExecuting: false,
      lastAction: null,
    });
    sync();
    expect(bar.hidden).toBe(true);
  });
});
