import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { scheduleForegroundResizeRecovery } from './scaling';
import { recoverTerminalRendererAfterForeground } from './manager';
vi.mock('./manager', () => ({ recoverTerminalRendererAfterForeground: vi.fn() }));
vi.mock('../comms', () => ({}));
vi.mock('../sessionTabs', () => ({}));
vi.mock('../smartInput/layout', () => ({}));
vi.mock('../i18n', () => ({}));
vi.mock('./sizeControlAutomation', () => ({}));
vi.mock('../../utils', () => ({ throttle: (fn: unknown) => fn }));
vi.mock('./presentationRefresh', () => ({ isTerminalVisible: () => true }));
vi.mock('../../state', () => ({ sessionTerminals: new Map([['s', { opened: true }]]) }));
it('settles when hidden without animation frames or DOM fallback', async () => {
  vi.useFakeTimers();
  const page = { hidden: false };
  vi.stubGlobal('document', page);
  vi.stubGlobal('requestAnimationFrame', vi.fn());
  const result = scheduleForegroundResizeRecovery();
  page.hidden = true;
  vi.advanceTimersByTime(6000);
  await result;
  expect(recoverTerminalRendererAfterForeground).not.toHaveBeenCalled();
  expect(vi.getTimerCount()).toBe(0);
});
