import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../terminal', () => ({}));
vi.mock('../comms/muxChannel', () => ({}));
vi.mock('../process', () => ({}));
vi.mock('../sidebar/voiceSection', () => ({}));
vi.mock('./webPreviewTabs', () => ({}));
vi.mock('./webTopLevelHandoff', () => ({}));
vi.mock('./webViewport', () => ({}));
vi.mock('./mobileDeviceController', () => ({}));
vi.mock('../midtermGuidance', () => ({}));
vi.mock('./webPreviewRecovery', () => ({}));
vi.mock('./mobileDeviceUi', () => ({
  initMobileDeviceUi: vi.fn(),
  refreshMobileDeviceUi: vi.fn(),
}));
vi.mock('./webApi', () => ({ createBrowserPreviewClient: vi.fn() }));
vi.mock('./webSessionState', () => ({
  getActivePreviewName: () => 'a',
  getActivePreview: vi.fn(),
  getSessionDockedClient: () => null,
  setSessionDockedClient: vi.fn(),
}));
import { getActivePreview, setSessionDockedClient } from './webSessionState';
import { createBrowserPreviewClient } from './webApi';
import { $activeSessionId } from '../../stores';
import { initWebPanel, loadPreview } from './webPanel';
it('rejects late client creation after the same named preview was cleared', async () => {
  vi.stubGlobal('window', Object.assign(new EventTarget(), { setInterval: vi.fn() }));
  vi.stubGlobal(
    'document',
    Object.assign(new EventTarget(), {
      getElementById: (id: string) => (id === 'web-preview-iframe-host' ? {} : null),
      querySelector: () => null,
    }),
  );
  $activeSessionId.set('s');
  initWebPanel();
  vi.mocked(getActivePreview).mockReturnValueOnce({ url: 'https://first.local/' } as never);
  vi.mocked(createBrowserPreviewClient).mockResolvedValue({ routeKey: 'old' } as never);
  await Promise.all([loadPreview(), loadPreview()]);
  expect(createBrowserPreviewClient).toHaveBeenCalledOnce();
  expect(setSessionDockedClient).not.toHaveBeenCalled();
});
