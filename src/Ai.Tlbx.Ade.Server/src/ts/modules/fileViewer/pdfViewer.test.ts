import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('pdfjs-dist', () => ({
  GlobalWorkerOptions: {},
  AnnotationMode: { ENABLE: 1 },
  getDocument: () => ({ promise: Promise.resolve({ numPages: 0 }) }),
}));
vi.mock('pdfjs-dist/web/pdf_viewer.mjs', () => ({
  EventBus: class {
    on() {}
  },
  PDFViewer: class {
    setDocument() {}
  },
  PDFLinkService: class {
    setViewer() {}
    setDocument() {}
  },
  PDFFindController: class {},
}));
it('re-enables print even when the browser never fires afterprint', async () => {
  vi.useFakeTimers();
  vi.stubGlobal('Option', class {});
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe() {}
    },
  );
  const RealURL = URL;
  vi.stubGlobal(
    'URL',
    class extends RealURL {
      constructor(path: string, base?: string) {
        super(path, String(base).startsWith('file:') ? 'https://localhost/pdf/' : base);
      }
    },
  );
  vi.stubGlobal('location', { search: '?file=/api/files/view' });
  const print = vi.fn();
  vi.stubGlobal('window', Object.assign(new EventTarget(), { setTimeout, clearTimeout, print }));
  const nodes = new Map();
  vi.stubGlobal(
    'document',
    Object.assign(new EventTarget(), {
      documentElement: { style: {} },
      querySelectorAll: () => [],
      getElementById: (id: string) => {
        if (!nodes.has(id))
          nodes.set(
            id,
            Object.assign(new EventTarget(), {
              style: {},
              add: vi.fn(),
              replaceChildren: vi.fn(),
              setAttribute: vi.fn(),
              classList: { remove: vi.fn(), toggle: vi.fn() },
            }),
          );
        return nodes.get(id);
      },
    }),
  );
  await import('../../pdfViewer');
  const button = nodes.get('print');
  button.onclick();
  expect(print).toHaveBeenCalledTimes(1);
  expect(button.disabled).toBe(true);
  vi.advanceTimersByTime(60000);
  expect(button.disabled).toBe(false);
  button.onclick();
  window.dispatchEvent(new Event('afterprint'));
  expect(button.disabled).toBe(false);
  expect(vi.getTimerCount()).toBe(0);
});
