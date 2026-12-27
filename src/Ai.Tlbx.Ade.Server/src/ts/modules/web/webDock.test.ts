import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { suspendWebPreviewDock, toggleWebPreviewDock, setupWebPreviewDockResize } from './webDock';
import { $webPreviewDocked } from '../../stores';
import { clearWebPreviewTarget } from './webApi';
vi.mock('./webPanel', () => ({
  renderPreviewTabs: vi.fn(),
  showIframe: vi.fn(),
  restoreLastUrl: vi.fn(),
}));
vi.mock('./webDetach', () => ({}));
vi.mock('./webViewport', () => ({}));
vi.mock('./webApi', () => ({ clearWebPreviewTarget: vi.fn() }));
vi.mock('./webSessionState', () => ({ getActiveMode: () => 'docked', setActiveMode: vi.fn() }));
vi.mock('../terminal/scaling', () => ({ autoResizeAllTerminalsImmediate: vi.fn() }));
vi.mock('../sessionTabs', () => ({ setActionButtonActive: vi.fn() }));
it('resumes suspended targets and releases iframes when resize loses focus', () => {
  const classes = { add: vi.fn(), remove: vi.fn(), contains: () => false };
  const grip = Object.assign(new EventTarget(), { classList: classes });
  const frame = { style: { pointerEvents: '' } };
  const dock = {
    classList: classes,
    dataset: {},
    style: {},
    offsetWidth: 400,
    querySelector: () => grip,
    querySelectorAll: () => [frame],
  };
  const page = Object.assign(new EventTarget(), {
    body: { style: {} },
    getElementById: (id: string) => (id === 'web-preview-dock' ? dock : null),
    querySelectorAll: () => [],
    querySelector: () => null,
  });
  vi.stubGlobal('window', new EventTarget());
  vi.stubGlobal('document', page);
  vi.stubGlobal('localStorage', { getItem: () => null, setItem: vi.fn() });
  suspendWebPreviewDock();
  toggleWebPreviewDock();
  expect($webPreviewDocked.get()).toBe(true);
  expect(clearWebPreviewTarget).not.toHaveBeenCalled();
  setupWebPreviewDockResize();
  grip.dispatchEvent(new Event('mousedown'));
  expect(frame.style.pointerEvents).toBe('none');
  window.dispatchEvent(new Event('blur'));
  expect(frame.style.pointerEvents).toBe('');
});
