import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../fileViewer/mediaView', () => ({}));
vi.mock('../fileViewer/pdfView', () => ({}));
vi.mock('../commands/dock', () => ({}));
vi.mock('../git/gitDock', () => ({}));
vi.mock('./rendering', () => ({}));
vi.mock('./shared', () => ({}));
vi.mock('./imageView', () => ({}));
vi.mock('./editState', () => ({}));
vi.mock('./documentApi', () => ({}));
vi.mock('./saveStatus', () => ({}));
vi.mock('./documentNotice', () => ({}));
vi.mock('./visibility', () => ({}));
vi.mock('./directoryListing', () => ({}));
vi.mock('./paneResize', () => ({}));
vi.mock('../web/webDock', () => ({}));
vi.mock('./textView', () => ({}));
vi.mock('./pathDetails', () => ({}));
vi.mock('../git/gitApi', () => ({}));
vi.mock('../git', () => ({}));
vi.mock('../git/gitDiffView', () => ({}));
vi.mock('../../utils', () => ({}));
vi.mock('../filePicker', () => ({ historyActions: [] }));
vi.mock('../fileAddress', () => ({ sessionHereButton: vi.fn() }));
vi.mock('./viewerAddress', () => ({
  createViewerAddress: () => ({ cancel: vi.fn(), update: vi.fn() }),
}));
vi.mock('./imageGallery', () => ({ galleryButton: vi.fn() }));
vi.mock('./modalFocus', () => ({ createFileViewerFocus: vi.fn() }));
vi.mock('./mobileHeaderMenu', () => ({ initMobileOverflowMenu: vi.fn() }));
vi.mock('../navigation/backButtonGuard', () => ({ registerBackButtonLayer: vi.fn() }));
vi.mock('../i18n', () => ({ t: String }));
vi.mock('../terminal/scaling', () => ({ handleDockLayoutChange: vi.fn() }));
vi.mock('../web', () => ({ adjustInnerDockPositions: vi.fn(), updateAllDockMargins: vi.fn() }));
vi.mock('./loadState', () => ({
  beginFileOpen: vi.fn(),
  isFileOpenCurrent: () => true,
  cancelFileOpen: vi.fn(),
}));
import { initFileViewer, openCommitDiff } from './index';
import { $fileViewerDocked, $dockedFilePath } from '../../stores';
it('closes and empties the file dock before opening a commit modal', async () => {
  const body = { replaceChildren: vi.fn() };
  const el = {
    querySelector: () => null,
    querySelectorAll: () => [],
    classList: { add: vi.fn(), toggle: vi.fn(), remove: vi.fn(), contains: () => false },
    setAttribute: vi.fn(),
    append: vi.fn(),
  };
  vi.stubGlobal(
    'document',
    Object.assign(new EventTarget(), {
      createElement: () => el,
      getElementById: (id: string) => (id === 'file-viewer-modal' ? el : null),
      querySelectorAll: () => [],
      querySelector: (s: string) => (s.includes('.file-viewer-dock-body') ? body : null),
    }),
  );
  initFileViewer();
  $fileViewerDocked.set(true);
  $dockedFilePath.set('p');
  await openCommitDiff('s', 'abcd');
  expect($fileViewerDocked.get()).toBe(false);
  expect($dockedFilePath.get()).toBeNull();
  expect(body.replaceChildren).toHaveBeenCalledOnce();
});
