import { it, expect, vi } from 'vitest';
import { RichComposer } from './richComposer';
function editor() {
  const view = { editable: true, setProps: vi.fn(), updateState: vi.fn() };
  return Object.assign(Object.create(RichComposer.prototype), {
    view,
    sessionId: 'a',
    host: { setAttribute: vi.fn() },
    submitting: new Set(),
    editors: new Map(),
    lifetimes: new Map(),
    bookmarks: new Set(),
    failures: new Map(),
    refreshers: [],
    closePopups: vi.fn(),
    refreshSuggestion: vi.fn(),
    syncTools: vi.fn(),
    renderError: vi.fn(),
    plugins: () => [],
    callbacks: {
      submissionChanged: vi.fn(),
      changed: vi.fn(),
      attachments: () => [],
      pending: (_id: string, action: () => Promise<void>) => action(),
    },
  });
}
it('consults the active session for editability and keeps the submit lock across remote drafts', () => {
  const composer = editor();
  const sync = (id: string, text: string) =>
    composer.sync(id, { parts: [{ kind: 'text', text }], nextOrdinalByKind: {} }, true);
  sync('a', 'before');
  const finish = composer.beginSubmission('a');
  const { editable } = composer.view.setProps.mock.calls[0][0];
  expect(editable()).toBe(false);
  sync('a', 'remote');
  expect(composer.isSubmitting('a')).toBe(true);
  sync('b', 'other');
  expect(editable()).toBe(true);
  finish();
  expect(composer.isSubmitting('a')).toBe(false);
});
it('releases the bookmark on an aborted attachment stage', async () => {
  const composer = editor();
  composer.sync('a', { parts: [], nextOrdinalByKind: {} }, true);
  composer.lifetimes.get('a').abort();
  composer.insertFiles('a', [{}]);
  await Promise.resolve();
  expect(composer.bookmarks.size).toBe(0);
  expect(composer.failures.size).toBe(0);
});
