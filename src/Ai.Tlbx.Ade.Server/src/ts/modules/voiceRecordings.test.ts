import { expect, it, vi } from 'vitest';
import { refreshRecordingsCount, transcribeRecording } from './voiceRecordings';
vi.mock('./i18n', () => ({ t: String }));
it.each([true, false])('matches recordings by id after a refresh (ok=%s)', async (ok) => {
  vi.stubGlobal('document', { getElementById: () => null });
  const reply = Promise.withResolvers<Response>();
  vi.stubGlobal(
    'fetch',
    vi
      .fn()
      .mockResolvedValueOnce(Response.json({ recordings: [{ id: 'one' }] }))
      .mockReturnValueOnce(reply.promise)
      .mockResolvedValueOnce(Response.json({ recordings: [{ id: 'two' }, { id: 'one' }] })),
  );
  await refreshRecordingsCount();
  const work = transcribeRecording('one');
  const current = await refreshRecordingsCount();
  reply.resolve(
    ok
      ? Response.json({ id: 'one', transcriptStatus: 'done' })
      : new Response('error', { status: 500 }),
  );
  await work;
  expect(current[0]).toEqual({ id: 'two' });
  expect(current[1]?.transcriptStatus).toBe(ok ? 'done' : 'error');
  vi.unstubAllGlobals();
});
