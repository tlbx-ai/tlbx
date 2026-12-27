import { expect, it, vi } from 'vitest';
import { startVoiceSession, stopVoiceSession } from './voice';
vi.mock('./appServerControl/nativeAiConsent', () => ({ requireNativeAudioConsent: vi.fn() }));
vi.mock('./sidebar/voiceSection', () => ({ setToggleRecording: vi.fn(), setVoiceStatus: vi.fn() }));
vi.mock('./chat', () => ({ resetVoiceApprovals: vi.fn(), finalizeToolGroup: vi.fn() }));
vi.mock('./voiceTools', () => ({}));
vi.mock('./voiceRecordings', () => ({}));
vi.mock('./voiceKeySetup', () => ({}));
vi.mock('./comms/stateChannel', () => ({}));
it('serializes competing Watch and browser starts through setup and shutdown', async () => {
  const init = Promise.withResolvers<boolean>();
  const stopped = Promise.withResolvers<void>();
  vi.stubGlobal('window', {
    initAudioWithUserInteraction: () => init.promise,
    startRecording: async () => true,
    stopRecording: () => stopped.promise,
  });
  vi.stubGlobal('document', { getElementById: () => null });
  vi.stubGlobal('location', { protocol: 'https:', host: 'localhost' });
  const opened = vi.fn();
  vi.stubGlobal(
    'WebSocket',
    class {
      static OPEN = 1;
      constructor() {
        opened(this);
      }
      close() {
        this.onclose?.();
      }
    },
  );
  vi.stubGlobal('fetch', async () =>
    Response.json({ providers: [{ id: 'google', configured: true }] }),
  );
  const watch = { onEvent: vi.fn(), onAudio: vi.fn() };
  const browser = startVoiceSession();
  expect(await startVoiceSession(watch)).toBe(false);
  init.resolve(true);
  expect(await browser).toBe(true);
  opened.mock.calls[0]![0].onmessage({ data: JSON.stringify({ type: 'ready' }) });
  await Promise.resolve();
  const switchToWatch = startVoiceSession(watch);
  expect(await startVoiceSession(watch)).toBe(false);
  expect(await startVoiceSession()).toBe(false);
  stopped.resolve();
  expect(await switchToWatch).toBe(true);
  expect(opened).toHaveBeenCalledTimes(2);
  await stopVoiceSession();
  vi.unstubAllGlobals();
});
