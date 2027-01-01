import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  getComputerUseSessionState,
  handleComputerUseWsMessage,
  initializeComputerUseSidebar,
  reconcileComputerUseSessions,
} from './computerUse';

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
  replaceChildren: (...nodes: FakeNode[]) => void;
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
    replaceChildren(...nodes) {
      for (const existing of node.children) existing.parent = null;
      node.children = [];
      node.append(...nodes);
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

describe('computerUse', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('tracks pending approval, monitor preference, sensitive-window toggle, and kill-switch states', () => {
    stubDom();

    const host = makeFakeElement('div');
    const session = makeFakeElement('div');
    const sync = initializeComputerUseSidebar({
      fallback: host as unknown as HTMLElement,
      sessionHost: () => session as unknown as HTMLElement,
    });

    expect(host.hidden).toBe(true);
    expect(session.children).toHaveLength(0);

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: true,
      sessionId: 'sess-1',
      approvalState: 'pending',
      isExecuting: false,
      lastAction: 'Awaiting user approval',
      requestText: 'Check the current page',
    });
    sync();
    const bar = session.children[0]!;
    expect(host.hidden).toBe(true);
    expect(bar.children[3]!.textContent).toContain('Check the current page');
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
      actionCount: 123,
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
    expect(label.title).toContain('Monitor 2');
    expect(bar.children[4]!.textContent).toBe('123');

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: false,
      sessionId: '',
      approvalState: 'disabled',
      isExecuting: false,
      lastAction: null,
    });
    sync();
    expect(session.children).toHaveLength(0);
    expect(host.hidden).toBe(true);
  });

  it('keeps collapsed remote peer controls accessible even when local Computer Use is disabled', () => {
    stubDom();

    const host = makeFakeElement('div');
    const sync = initializeComputerUseSidebar({
      fallback: host as unknown as HTMLElement,
      sessionHost: () => null,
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

    const stack = host;
    expect(stack.hidden).toBe(false);
    const visibleBars = stack.children.filter((c) => !c.hidden);
    expect(visibleBars.length).toBe(2);
    expect(visibleBars[0]!.dataset.computerUseSession).toBe('r1111111');
    expect(visibleBars[0]!.dataset.originPeer).toBe('jomacneo');
    expect(visibleBars[0]!.children[1]!.textContent).toBe('jomacneo · macOS 27.2');
    expect(visibleBars[0]!.children[3]!.textContent).toContain('Xcode Build (mac-term-1)');
    expect(visibleBars[1]!.dataset.computerUseSession).toBe('r2222222');
    expect(visibleBars[1]!.children[1]!.textContent).toBe('ATR57 · Win11');

    // Local session reconciliation must not evict remote peer bars from collapsed peers
    reconcileComputerUseSessions(new Set(['local-1']), true);
    expect(getComputerUseSessionState('r1111111').approvalState).toBe('pending');
  });

  it('renders inline remote VNC/RDP credential inputs and submits credentials while clearing password', async () => {
    stubDom();

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        type: 'computer-use-state',
        globalEnabled: true,
        sessionId: 'sess-vnc',
        approvalState: 'approved',
        isExecuting: false,
        lastAction: 'VNC connected (192.168.1.50:5900)',
        remoteConnected: true,
        remoteTarget: {
          protocol: 'vnc',
          host: '192.168.1.50',
          port: 5900,
          displayTarget: '192.168.1.50:5900',
        },
      }),
    });
    vi.stubGlobal('fetch', fetchMock);

    handleComputerUseWsMessage({
      type: 'computer-use-snapshot',
      globalEnabled: true,
      items: [],
    });

    const host = makeFakeElement('div');
    const session = makeFakeElement('div');
    const sync = initializeComputerUseSidebar({
      fallback: host as unknown as HTMLElement,
      sessionHost: (id) => (id === 'sess-vnc' ? (session as unknown as HTMLElement) : null),
    });

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: true,
      sessionId: 'sess-vnc',
      approvalState: 'pending',
      isExecuting: false,
      requestText: 'Inspect staging desktop',
      remoteTarget: {
        protocol: 'vnc',
        host: '192.168.1.50',
        port: 5900,
        suggestedUsername: 'ops',
        displayTarget: '192.168.1.50:5900',
      },
    });
    sync();

    const bar = session.children[0]!;
    expect(bar.dataset.remoteProtocol).toBe('vnc');
    expect(bar.children[2]!.textContent).toBe('VNC · 192.168.1.50:5900');

    const actions = bar.children[5]!;
    const monitorSelect = actions.children[0]!;
    const protectLabel = actions.children[1]!;
    const remoteCreds = actions.children[2]!;
    const allowBtn = actions.children[3]!;
    expect(monitorSelect.hidden).toBe(true);
    expect(protectLabel.hidden).toBe(true);
    expect(remoteCreds.hidden).toBe(false);

    const secretSelect = remoteCreds.children[0]!;
    const userInput = remoteCreds.children[1]!;
    const passInput = remoteCreds.children[2]!;
    expect(secretSelect.hidden).toBe(true);
    expect(userInput.value).toBe('ops');

    passInput.value = 'top-secret-pw';
    for (const fn of allowBtn.listeners.click ?? []) fn();
    await Promise.resolve();
    await Promise.resolve();

    // Password input must be cleared immediately on submit
    expect(passInput.value).toBe('');
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toBe('/api/computer/sessions/sess-vnc/approve');
    expect(JSON.parse(String(init.body))).toEqual({
      approved: true,
      remoteCredentials: { username: 'ops', password: 'top-secret-pw' },
      saveToVault: false,
    });
    expect(getComputerUseSessionState('sess-vnc').approvalState).toBe('approved');
    expect(getComputerUseSessionState('sess-vnc').remoteConnected).toBe(true);
  });

  it('pre-selects matching Vault secret for VNC and supports pending secret typing approval', async () => {
    stubDom();

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        type: 'computer-use-state',
        globalEnabled: true,
        sessionId: 'sess-vault',
        approvalState: 'approved',
        isExecuting: false,
        remoteConnected: true,
        remoteTarget: {
          protocol: 'vnc',
          peer: 'jomacneo',
          peerName: 'jomacneo',
          displayTarget: 'peer:jomacneo',
          suggestedSecretName: 'VNC/abc/account',
          availableSecrets: ['VNC/abc/account', 'jomacneo-desktop'],
        },
      }),
    });
    vi.stubGlobal('fetch', fetchMock);

    handleComputerUseWsMessage({
      type: 'computer-use-snapshot',
      globalEnabled: true,
      items: [],
    });

    const host = makeFakeElement('div');
    const session = makeFakeElement('div');
    const sync = initializeComputerUseSidebar({
      fallback: host as unknown as HTMLElement,
      sessionHost: (id) => (id === 'sess-vault' ? (session as unknown as HTMLElement) : null),
    });

    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: true,
      sessionId: 'sess-vault',
      approvalState: 'pending',
      isExecuting: false,
      requestText: 'Connect to jomacneo',
      remoteTarget: {
        protocol: 'vnc',
        peer: 'jomacneo',
        peerName: 'jomacneo',
        displayTarget: 'peer:jomacneo',
        suggestedSecretName: 'VNC/abc/account',
        availableSecrets: ['VNC/abc/account', 'jomacneo-desktop'],
      },
    });
    sync();

    const bar = session.children[0]!;
    const actions = bar.children[5]!;
    const remoteCreds = actions.children[2]!;
    const allowBtn = actions.children[3]!;
    const allowSecretBtn = actions.children[5]!;
    const secretSelect = remoteCreds.children[0]!;
    const userInput = remoteCreds.children[1]!;
    const passInput = remoteCreds.children[2]!;

    expect(secretSelect.hidden).toBe(false);
    expect(secretSelect.value).toBe('VNC/abc/account');
    expect(userInput.hidden).toBe(true);
    expect(passInput.hidden).toBe(true);

    for (const fn of allowBtn.listeners.click ?? []) fn();
    await Promise.resolve();
    await Promise.resolve();

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [, firstInit] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(JSON.parse(String(firstInit.body))).toEqual({
      approved: true,
      secretName: 'VNC/abc/account',
    });

    // Now simulate a pending secret typing request on the active session
    handleComputerUseWsMessage({
      type: 'computer-use-state',
      globalEnabled: true,
      sessionId: 'sess-vault',
      approvalState: 'approved',
      isExecuting: false,
      remoteConnected: true,
      pendingSecretRequest: {
        secretName: 'sudo-login',
        field: 'password',
        reason: 'Unlock sudo',
      },
    });
    sync();

    expect(bar.dataset.secretPending).toBe('true');
    expect(allowSecretBtn.hidden).toBe(false);

    for (const fn of allowSecretBtn.listeners.click ?? []) fn();
    await Promise.resolve();
    await Promise.resolve();

    expect(fetchMock).toHaveBeenCalledTimes(2);
    const [, secondInit] = fetchMock.mock.calls[1] as [string, RequestInit];
    expect(JSON.parse(String(secondInit.body))).toEqual({
      approved: true,
      approveSecretName: 'sudo-login',
    });
  });
});
