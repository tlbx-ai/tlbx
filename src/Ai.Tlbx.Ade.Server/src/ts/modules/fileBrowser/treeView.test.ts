import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../filePickerRows', () => ({}));
vi.mock('./treeApi', () => ({}));
vi.mock('../git/fileStatus', () => ({}));
vi.mock('../fileViewer/visibility', () => ({}));
vi.mock('../fileViewer/rendering', () => ({}));
vi.mock('../i18n', () => ({ t: String }));
const mocks = vi.hoisted(() => ({ restore: vi.fn(), update: vi.fn(), changed: () => {} }));
vi.mock('../fileViewer/selectionSurface', () => ({
  FileSelectionSurface: class {
    selection = { paths: ['kept'], anchorPath: 'kept', restore: mocks.restore };
    update = mocks.update;
    constructor(_: unknown, changed: () => void) {
      mocks.changed = changed;
    }
  },
}));
vi.mock('../fileViewer/selectionToolbar', () => ({
  createSelectionToolbar: () => ({ update: vi.fn() }),
}));
vi.mock('../fileViewer/fileActions', () => ({
  FileActions: class {
    attach() {}
    update() {}
  },
}));
vi.mock('../fileViewer/listingView', () => ({
  createListingControls: () => ({
    root: { insertBefore: vi.fn(), querySelector: () => null },
    options: { mode: 'tree' },
    setCount: vi.fn(),
  }),
  createListingHeader: () => ({ update: vi.fn() }),
}));
import { createTreeView, applyTreeRoot } from './treeView';
it('tracks selection again after a rendering exception', () => {
  const el = { append: vi.fn(), replaceChildren: vi.fn(), setAttribute: vi.fn() };
  vi.stubGlobal('document', { createElement: () => el });
  createTreeView(el as never, 's', vi.fn());
  const root = (name: string) =>
    applyTreeRoot('s', name, { entries: [], visibility: { excludedCount: 0 } } as never);
  mocks.update.mockImplementationOnce(() => {
    throw new Error('render');
  });
  expect(() => root('a')).toThrow('render');
  mocks.changed();
  root('b');
  root('a');
  expect(mocks.restore).toHaveBeenLastCalledWith(['kept'], 'kept');
});
