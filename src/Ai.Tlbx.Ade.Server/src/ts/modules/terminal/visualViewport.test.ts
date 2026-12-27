import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { setupVisualViewport } from './visualViewport';
vi.mock('./scaling', () => ({ autoResizeAllTerminalsImmediate: vi.fn() }));
vi.mock('../theming/backgroundVisibility', () => ({ isMobilePresentationContext: () => true }));
vi.mock('./mobileVerticalStability', () => ({
  rememberCurrentMobileViewportSnapshot: vi.fn(),
  setMobileVerticalStability: vi.fn(),
  observeMobileVerticalViewportChange: () => false,
}));
it('drops the portrait keyboard baseline on rotation', () => {
  const vv = Object.assign(new EventTarget(), { height: 800, width: 400, offsetTop: 0 });
  const page = Object.assign(new EventTarget(), { innerHeight: 800, visualViewport: vv });
  vi.stubGlobal('window', page);
  let visible = false;
  const style = { setProperty: vi.fn(), removeProperty: vi.fn() };
  vi.stubGlobal('document', {
    documentElement: { style },
    querySelector: () => null,
    body: {
      style,
      classList: {
        contains: () => visible,
        toggle: (_: string, on: boolean) => {
          visible = on;
        },
      },
    },
  });
  setupVisualViewport();
  vv.height = 400;
  vv.dispatchEvent(new Event('resize'));
  expect(visible).toBe(true);
  page.innerHeight = 400;
  vv.width = 800;
  vv.dispatchEvent(new Event('resize'));
  expect(visible).toBe(false);
});
