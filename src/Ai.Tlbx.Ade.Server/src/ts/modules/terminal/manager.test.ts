import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('./mobileTextInput', () => ({}));
vi.mock('../theming/themes', () => ({}));
vi.mock('./scaling', () => ({}));
vi.mock('./fileDrop', () => ({ setupFileDrop: vi.fn() }));
vi.mock('./scrollbarStyle', () => ({
  normalizeScrollbarStyle: vi.fn(),
  applyTerminalScrollbarStyleClass: vi.fn(),
}));
vi.mock('@xterm/xterm', () => ({
  Terminal: class {
    open = vi.fn();
    loadAddon = vi.fn();
    unicode = {};
  },
}));
vi.mock('./terminalOptions', () => ({ getTerminalOptions: () => ({}) }));
vi.mock('./guaranteedReplay', () => ({ runWithGuaranteedTerminalReplay: vi.fn() }));
import { sessionTerminals } from '../../state';
import { createTerminalForSession } from './manager';
it('ignores a replacement session before font readiness or between resize frames', async () => {
  vi.useFakeTimers();
  vi.stubGlobal('window', { setTimeout, clearTimeout });
  vi.stubGlobal('document', { createElement: () => ({}) });
  const frames: FrameRequestCallback[] = [];
  vi.stubGlobal('requestAnimationFrame', (fn: FrameRequestCallback) => frames.push(fn));
  const old = createTerminalForSession('old', undefined);
  sessionTerminals.set('old', { ...old });
  await Promise.resolve();
  expect(old.terminal.open).not.toHaveBeenCalled();
  sessionTerminals.delete('old');
  const session = createTerminalForSession('new', undefined);
  await Promise.resolve();
  expect(session.terminal.open).toHaveBeenCalledOnce();
  frames.shift()!(0);
  sessionTerminals.set('new', old);
  expect(() => frames.shift()!(0)).not.toThrow();
  sessionTerminals.delete('new');
});
vi.mock('../comms', () => ({}));
vi.mock('../badges', () => ({}));
vi.mock('@xterm/addon-image', () => ({}));
vi.mock('./kittyVirtualImages', () => ({}));
vi.mock('./search', () => ({}));
vi.mock('./interactionBindings', () => ({}));
vi.mock('./linkConfirmation', () => ({}));
vi.mock('./fileLinks', () => ({}));
vi.mock('../process', () => ({}));
vi.mock('../smartInput', () => ({}));
vi.mock('./rgbBackgroundTransparency', () => ({}));
vi.mock('./presentationRefresh', () => ({}));
vi.mock('../diagnostics/terminalKeyLog', () => ({}));
vi.mock('../history/terminalInputCapture', () => ({}));
vi.mock('./touchScrolling', () => ({}));
vi.mock('../diagnostics', () => ({}));
vi.mock('../sessionTabs', () => ({}));
vi.mock('../comms/muxChannel', () => ({}));
vi.mock('../web/webContext', () => ({}));
vi.mock('./ligatures', () => ({ detachTerminalLigatureState: vi.fn() }));
const loss = vi.hoisted(() => vi.fn());
vi.mock('@xterm/addon-webgl', () => ({
  WebglAddon: class {
    onContextLoss = loss;
    dispose = vi.fn();
  },
}));
import { syncTerminalWebglState } from './manager';
it('retires the WebGL retry immediately when the terminal is disabled', () => {
  vi.useFakeTimers();
  vi.stubGlobal('window', { setTimeout, clearTimeout });
  const state = {
    opened: true,
    terminal: { loadAddon: vi.fn() },
    container: { closest: () => null },
  };
  syncTerminalWebglState('s', state as never, true);
  loss.mock.calls[0]![0]();
  expect(vi.getTimerCount()).toBe(1);
  syncTerminalWebglState('s', state as never, false);
  expect(vi.getTimerCount()).toBe(0);
});
