import { it, expect, vi } from 'vitest';
import { FileEditState } from './editState';
vi.mock('../i18n', () => ({ t: String }));
vi.mock('../../utils', () => ({ escapeHtml: String }));
vi.mock('../navigation/backButtonGuard', () => ({}));
it('discards the error before telling the document to render again', async () => {
  const edit = new FileEditState('file', 'saved', async () => {
    throw new Error('conflict');
  });
  edit.content = 'local';
  await expect(edit.save()).rejects.toThrow('conflict');
  const listener = vi.fn(() => edit.lastError);
  edit.subscribe(listener);
  edit.discard();
  expect(listener).toHaveReturnedWith(null);
  expect(edit.content).toBe('saved');
});
