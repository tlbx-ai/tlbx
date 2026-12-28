import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { initAndroidDeviceDock, openAndroidDeviceDock } from './androidDeviceDock';
import { $activeSessionId, $sessions } from '../../stores';
vi.mock('../i18n', () => ({ t: String }));
vi.mock('../sessionTabs', () => ({
  setDeviceClickHandler: vi.fn(),
  setActionButtonActive: vi.fn(),
}));
vi.mock('./deviceSurface', () => ({
  DeviceSurface: class {
    bind() {}
    cancel() {}
  },
}));
vi.mock('./deviceKeyboard', () => ({
  DeviceKeyboard: class {
    reset() {}
  },
}));
vi.mock('../../utils/domReconcile', () => ({ reconcileKeyedChildren: vi.fn() }));
vi.mock('../terminal/scaling', () => ({ autoResizeAllTerminalsImmediate: vi.fn() }));
vi.mock('../web/webDock', () => ({
  adjustInnerDockPositions: vi.fn(),
  updateAllDockMargins: vi.fn(),
}));
it('preserves session selection and releases the operation lock across target changes', async () => {
  vi.stubGlobal('HTMLTextAreaElement', class {});
  const dock = {
    style: {},
    querySelector: () => null,
    classList: { remove: vi.fn(), add: vi.fn(), toggle: vi.fn() },
  };
  const select = Object.assign(new EventTarget(), { value: '', replaceChildren: vi.fn() });
  const shot = Object.assign(new EventTarget(), { classList: { toggle: vi.fn() } });
  vi.stubGlobal('window', Object.assign(new EventTarget(), { clearTimeout }));
  vi.stubGlobal('location', { origin: 'https://test.local' });
  vi.stubGlobal(
    'document',
    Object.assign(new EventTarget(), {
      createElement: () => ({}),
      getElementById: (id: string) =>
        ({
          'android-device-select': select,
          'android-device-dock': dock,
          'android-device-shot-btn': shot,
        })[id] ?? null,
    }),
  );
  const captures: string[] = [];
  vi.stubGlobal('fetch', async (path: string) => {
    if (path.includes('screenshot')) {
      captures.push(path);
      return new Promise(() => {});
    }
    return new Response(
      JSON.stringify({
        available: true,
        devices: ['one', 'two'].map((serial) => ({ serial, state: 'device', platform: 'android' })),
      }),
    );
  });
  $sessions.set({ a: { id: 'a' }, b: { id: 'b' } } as never);
  $activeSessionId.set('a');
  initAndroidDeviceDock(vi.fn());
  openAndroidDeviceDock();
  await vi.waitFor(() => expect(select.value).toBe('one'));
  select.value = 'two';
  select.dispatchEvent(new Event('change'));
  const capture = () => shot.dispatchEvent(new Event('click'));
  capture();
  capture();
  expect(captures).toHaveLength(1);
  $activeSessionId.set('b');
  openAndroidDeviceDock();
  await vi.waitFor(() => expect(select.value).toBe('one'));
  capture();
  expect(captures).toHaveLength(2);
  $activeSessionId.set('a');
  await vi.waitFor(() => expect(select.value).toBe('two'));
  capture();
  expect(captures.at(-1)).toContain('serial=two');
});
