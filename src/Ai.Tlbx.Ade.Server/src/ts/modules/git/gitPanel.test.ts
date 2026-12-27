import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { renderGitPanelInto } from './gitPanel';
vi.mock('../fileBrowser', () => ({}));
vi.mock('../fileViewer/pathDetails', () => ({}));
vi.mock('../i18n', () => ({ t: String }));
vi.mock('./gitApi', () => ({
  fetchGitStatusResult: async () => ({ ok: true, status: { readState: 'no-repo' } }),
}));
it('shows a second loading banner after no-repo cleared the first', async () => {
  class El {
    dataset: Record<string, string> = {};
    children: El[] = [];
    parentElement?: El;
    append(...items: El[]) {
      this.children.push(...items);
      for (const child of items) child.parentElement = this;
    }
    replaceChildren(...items: El[]) {
      this.children = [];
      this.append(...items);
    }
    setAttribute() {}
  }
  vi.stubGlobal('document', { createElement: () => new El() });
  const host = new El();
  await renderGitPanelInto(host as never, 's');
  const banner = host.children[0]!.children[0]!;
  expect(banner.children).toHaveLength(0);
  const reload = renderGitPanelInto(host as never, 's');
  expect(banner.children[0]?.dataset.readState).toBe('loading');
  await reload;
});
