import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../fileViewer/pathDetails', () => ({}));
vi.mock('./navigation', () => ({}));
vi.mock('../fileViewer/paneResize', () => ({}));
vi.mock('../i18n', () => ({}));
vi.mock('../sessionTabs', () => ({ onTabActivated: vi.fn(), onTabDeactivated: vi.fn() }));
vi.mock('../process', () => ({ addProcessStateListener: vi.fn() }));
vi.mock('../git', () => ({ addGitRepoCacheListener: vi.fn() }));
vi.mock('./treeView', () => ({ createTreeView: vi.fn() }));
vi.mock('./filePreview', () => ({ clearPreview: vi.fn(), renderPreview: vi.fn() }));
vi.mock('../fileViewer/editState', () => ({ confirmFileNavigation: async () => true }));
vi.mock('../fileViewer/loadState', () => ({
  beginFileOpen: vi.fn(),
  isFileOpenCurrent: () => true,
}));
import { initFileBrowser } from './index';
import { onTabActivated } from '../sessionTabs';
import { createTreeView } from './treeView';
import { renderPreview } from './filePreview';
it('reopens the same path from a git diff but retains a normal draft', async () => {
  vi.stubGlobal('requestAnimationFrame', vi.fn());
  initFileBrowser();
  const preview = { dataset: { selectedPath: 'p', previewMode: 'git-diff' } };
  vi.mocked(onTabActivated).mock.calls[0]![1]('s', {
    querySelector: (s: string) =>
      s === '.file-browser-tree' ? {} : s === '.file-browser-preview' ? preview : null,
  } as never);
  const select = vi.mocked(createTreeView).mock.calls[0]![2];
  await select({ fullPath: 'p' } as never);
  expect(renderPreview).toHaveBeenCalledOnce();
  preview.dataset.previewMode = 'file';
  await select({ fullPath: 'p' } as never);
  expect(renderPreview).toHaveBeenCalledOnce();
});
