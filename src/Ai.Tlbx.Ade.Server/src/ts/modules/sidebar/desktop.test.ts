import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../layout', () => ({}));
vi.mock('./vncVault', () => ({}));
vi.mock('../i18n', () => ({ t: String }));
vi.mock('./collapse', () => ({ closeSidebar: vi.fn() }));
vi.mock('../../state', () => ({ dom: {} }));
vi.mock('../web/connectPreview', () => ({
  wrapConnectWorkspaceUrl: () => {
    throw new Error('offline');
  },
}));
vi.mock('../sessionTabs/tabBar', () => ({
  createTabBarShell: () => ({ append: vi.fn() }),
  createDesktopTab: vi.fn(),
  setTabLabel: vi.fn(),
  setActiveTab: vi.fn(),
}));
vi.mock('../sessionTabs/tabManager', () => ({
  onTabActivated: vi.fn(),
  onTabDeactivated: vi.fn(),
  getActiveTab: () => null,
}));
vi.mock('./remotePeersState', () => ({
  desktopTabTitle: vi.fn(),
  getDesktopTarget: () => ({ peer: { nodeId: 'node' }, protocol: 'vnc' }),
}));
import { initDesktopTabs, openDesktop, getStandaloneDesktop } from './desktop';
import { onTabActivated } from '../sessionTabs/tabManager';
it('drops standalone ownership after moving a desktop into a session tab', async () => {
  vi.stubGlobal('requestAnimationFrame', vi.fn());
  class El extends EventTarget {
    setAttribute = vi.fn();
    append = vi.fn();
    replaceChildren = vi.fn();
    classList = { add: vi.fn() };
  }
  vi.stubGlobal('document', { createElement: () => new El() });
  initDesktopTabs(vi.fn());
  openDesktop({ nodeId: 'node' } as never, 'vnc');
  expect(getStandaloneDesktop()?.nodeId).toBe('node');
  vi.mocked(onTabActivated).mock.calls[0]![1]('s', new El() as never);
  expect(getStandaloneDesktop()).toBeNull();
  await new Promise((r) => setTimeout(r, 0));
});
