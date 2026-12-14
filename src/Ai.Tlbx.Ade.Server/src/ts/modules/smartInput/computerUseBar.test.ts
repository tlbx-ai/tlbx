import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  getComputerUseSessionState,
  handleComputerUseWsMessage,
  initializeComputerUseBar,
  reconcileComputerUseSessions,
} from './computerUseBar';

interface FakeNode {
  tagName: string;
  className: string;
  textContent: string;
  title?: string;
  type?: string;
  value?: string;
  checked?: boolean;
  hidden: boolean;
  disabled?: boolean;
  dataset: Record<string, string>;
  parent?: FakeNode | null;
  children: FakeNode[];
  listeners: Record<string, Array<() => void>>;
  prepend: (node: FakeNode) => void;
  append: (...nodes: FakeNode[]) => void;
  remove: () => void;
  addEventListener: (event: string, listener: () => void) => void;
  setAttribute: (name: string, value: string) => void;
}

function makeFakeElement(tag: string): FakeNode {
  const node: FakeNode = {
    tagName: tag.toUpperCase(),
    className: '',
    textContent: '',
    value: '',
    checked: false,
    hidden: false,
    dataset: {},
    parent: null,
    children: [],
    listeners: {},
    prepend(child) {
      child.remove();
      child.parent = node;
      node.children.unshift(child);
    },
    append(...nodes) {
      for (const child of nodes) {
        child.remove();
        child.parent = node;
        node.children.push(child);
      }
    },
    remove() {
      if (!node.parent) return;
      const idx = node.parent.children.indexOf(node);
      if (idx >= 0) node.parent.children.splice(idx, 1);
      node.parent = null;
    },
    addEventListener(event, listener) {
      (node.listeners[event] ??= []).push(listener);
    },
    setAttribute() {},
  };
  return node;
}

function stubDom(): void {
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
  vi.stubGlobal(
    'CustomEvent',
    class {
      constructor(public type: string) {}
    },
  );
  vi.stubGlobal('document', {
    createElement: (tag: string) => makeFakeElement(tag),
  });
}

describe('computerUseBar', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('tracks pending approval, monitor preference, sensitive-window toggle, and kill-switch states', () => {
    stubDom();

    const host = makeFakeElement('div');
    const sync = initializeComputerUseBar({
      host: host as unknown as HTMLElement,
      activeSession: () => 'sess-1',
    });

    const stack = host.children[0]!;
    expect(stack.className).toBe('smart-input-computer-use-stack');
    const bar = stack.children[0]!;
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
    expect(stack.hidden).toBe(false);
    expect(bar.hidden).toBe(false);
    expect(bar.dataset.state).toBe('pending');
    expect(getComputerUseSessionState('sess-1').protectSensitiveWindows).toBe(true);

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: true,
      sessionId: 'sess-1',
      approvalState: 'approved',
      isExecuting: true,
      lastAction: 'step 1/2: click_mark',
      preferredMonitorIndex: 2,
      protectSensitiveWindows: true,
    });
    sync();
    expect(bar.hidden).toBe(false);
    expect(bar.dataset.state).toBe('approved');
    expect(bar.dataset.executing).toBe('true');
    const state = getComputerUseSessionState('sess-1');
    expect(state.preferredMonitorIndex).toBe(2);
    expect(state.protectSensitiveWindows).toBe(true);
    const label = bar.children[2]!;
    expect(label.textContent).toContain('Monitor 2');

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
    expect(stack.hidden).toBe(true);
  });

  it('stacks multiple local and swarm-wide remote peer bars even when local Computer Use is disabled', () => {
    stubDom();

    const host = makeFakeElement('div');
    const sync = initializeComputerUseBar({
      host: host as unknown as HTMLElement,
      activeSession: () => 'local-1',
    });

    handleComputerUseWsMessage({
      type: 'computer-use-snapshot',
      globalEnabled: false,
      items: [
        {
          sessionId: 'r1111111',
          remoteSessionId: 'mac-term-1',
          approvalState: 'pending',
          isExecuting: false,
          originPeerNodeId: 'peer-mac',
          originPeerName: 'jomacneo',
          originPeerPlatform: 'macOS 27.2',
          sessionLabel: 'Xcode Build',
        },
        {
          sessionId: 'r2222222',
          remoteSessionId: 'atr-term-2',
          approvalState: 'approved',
          isExecuting: true,
          lastAction: 'click_text',
          originPeerNodeId: 'peer-atr',
          originPeerName: 'ATR57',
          originPeerPlatform: 'Win11',
          sessionLabel: 'Deploy',
        },
      ],
    });
    sync();

    const stack = host.children[0]!;
    expect(stack.hidden).toBe(false);
    const visibleBars = stack.children.filter((c) => !c.hidden);
    expect(visibleBars.length).toBe(2);
    // Pending bar is ordered first
    expect(visibleBars[0]!.dataset.computerUseSession).toBe('r1111111');
    expect(visibleBars[0]!.dataset.originPeer).toBe('jomacneo');
    expect(visibleBars[0]!.children[1]!.textContent).toBe('jomacneo · macOS 27.2');
    expect(visibleBars[0]!.children[2]!.textContent).toContain('Xcode Build (mac-term-1)');
    expect(visibleBars[1]!.dataset.computerUseSession).toBe('r2222222');
    expect(visibleBars[1]!.children[1]!.textContent).toBe('ATR57 · Win11');

    // Local session reconciliation must not evict remote peer bars from collapsed peers
    reconcileComputerUseSessions(new Set(['local-1']), true);
    expect(getComputerUseSessionState('r1111111').approvalState).toBe('pending');
  });
});
