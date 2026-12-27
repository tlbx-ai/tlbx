import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
it('keeps the last selected preview and reports closure on the owning channel', async () => {
  class Element extends EventTarget {
    children: Element[] = [];
    value = '';
    style = {};
    dataset: Record<string, string> = {};
    classList = { add: vi.fn(), remove: vi.fn(), toggle: vi.fn() };
    setAttribute = vi.fn();
    removeAttribute = vi.fn();
    appendChild(el: Element) {
      this.children.push(el);
    }
    replaceChildren() {
      this.children = [];
    }
  }
  const elements = new Map<string, Element>();
  const get = (id: string) => {
    if (!elements.has(id)) elements.set(id, new Element());
    return elements.get(id)!;
  };
  const post = vi.fn();
  vi.stubGlobal(
    'BroadcastChannel',
    class {
      postMessage = post;
    },
  );
  vi.stubGlobal(
    'document',
    Object.assign(new EventTarget(), {
      body: new Element(),
      documentElement: new Element(),
      querySelector: () => null,
      getElementById: get,
      createElement: () => new Element(),
      hasFocus: () => true,
    }),
  );
  vi.stubGlobal(
    'window',
    Object.assign(new EventTarget(), {
      location: new URL(
        'https://localhost/?session=s&preview=home&previewId=i&previewToken=t&routeKey=r',
      ),
      setInterval: vi.fn(),
      close: vi.fn(),
    }),
  );
  const requests = new Map<string, () => void>();
  vi.stubGlobal('fetch', async (url: string, options?: RequestInit) => {
    if (url.startsWith('/api/webpreview/previews'))
      return {
        ok: true,
        json: async () => ({
          previews: ['home', 'one', 'two'].map((previewName) => ({
            previewName,
            url: 'https://' + previewName + '.local/',
          })),
        }),
      };
    if (url === '/api/browser/preview-client') {
      const { previewName } = JSON.parse(String(options?.body));
      await new Promise<void>((r) => requests.set(previewName, r));
      return {
        ok: true,
        json: async () => ({ routeKey: previewName, previewId: 'id', previewToken: 't' }),
      };
    }
    return { ok: false };
  });
  await import('../../../static/js/web-preview-popup.js');
  await vi.waitFor(() => expect(get('web-preview-tabs').children).toHaveLength(3));
  for (const name of ['one', 'two'])
    get('web-preview-tabs')
      .children.find((el) => el.dataset.previewName === name)!
      .dispatchEvent(new Event('click'));
  requests.get('two')!();
  await vi.waitFor(() => expect(get('web-preview-url-input').value).toBe('https://two.local/'));
  requests.get('one')!();
  await new Promise((r) => setTimeout(r, 0));
  expect(get('web-preview-url-input').value).toBe('https://two.local/');
  get('web-preview-dock-back').dispatchEvent(new Event('click'));
  window.dispatchEvent(new Event('beforeunload'));
  for (const type of ['dock-back', 'popup-closed'])
    expect(post).toHaveBeenCalledWith({ type, sessionId: 's', previewName: 'home' });
});
