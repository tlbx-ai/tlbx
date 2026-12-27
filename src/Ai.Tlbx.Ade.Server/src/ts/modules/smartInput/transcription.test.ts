import { afterEach, expect, it, vi } from 'vitest';
import { startHistoryion as start, stopHistoryion as stop } from './transcription';
vi.mock('../appServerControl/nativeAiConsent', () => ({ requireNativeAudioConsent: vi.fn() }));
vi.mock('../logging', () => ({ createLogger: () => ({ error: vi.fn() }) }));
afterEach(async () => {
  await stop();
  vi.unstubAllGlobals();
});
it.each([false, Error('denied')])('returns failed startup to the recording UI', async (failure) => {
  const failed = vi.fn();
  vi.stubGlobal('window', {
    startRecording: async () => {
      if (failure) throw failure;
      return false;
    },
  });
  start(vi.fn(), vi.fn(), failed);
  await vi.waitFor(() => expect(failed).toHaveBeenCalledOnce());
});
it('never stops the new microphone when the previous start completes late', async () => {
  const first = Promise.withResolvers<boolean>();
  const stopRecording = vi.fn();
  const startRecording = vi.fn().mockReturnValueOnce(first.promise).mockResolvedValue(true);
  vi.stubGlobal('window', { stopRecording, startRecording });
  start(vi.fn(), vi.fn());
  await Promise.resolve();
  await stop();
  start(vi.fn(), vi.fn());
  await Promise.resolve();
  first.resolve(true);
  await first.promise;
  expect(stopRecording).toHaveBeenCalledOnce();
  await stop();
  expect(stopRecording).toHaveBeenCalledTimes(2);
});
