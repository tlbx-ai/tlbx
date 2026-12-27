import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
vi.mock('../settings', () => ({ closeSettings: vi.fn() }));
vi.mock('../navigation/backButtonGuard', () => ({ registerBackButtonLayer: () => vi.fn() }));
vi.mock('./graphApi', () => ({ fetchScopes: vi.fn(() => new Promise(() => {})) }));
vi.mock('./nodeEditor', () => ({ renderNodeEditor: vi.fn() }));
vi.mock('../i18n', () => ({ t: String }));
vi.mock('./edgeRenderer', () => ({}));
it('reopens after editing, disarms deletion and releases only the captured gesture', async () => {
  vi.useFakeTimers();
  const el = () =>
    Object.assign(new EventTarget(), {
      value: 'g',
      dataset: {},
      replaceChildren: vi.fn(),
      closest: () => null,
      setPointerCapture: vi.fn(),
      getBoundingClientRect: () => ({ width: 200, height: 100 }),
      classList: { add: vi.fn(), toggle: vi.fn(), remove: vi.fn() },
    });
  const canvas = el(),
    select = el(),
    del = el(),
    create = el(),
    detail = el();
  const ids = {
    'action-graphs-view': el(),
    'action-graphs-canvas': canvas,
    'action-graphs-detail': detail,
    'action-graphs-select': select,
    'ag-delete-graph': del,
    'ag-new-node': create,
  };
  vi.stubGlobal('document', { getElementById: (id: string) => ids[id] ?? null });
  vi.stubGlobal('window', {
    setInterval,
    clearInterval,
    setTimeout,
    clearTimeout,
    requestAnimationFrame: vi.fn(() => 1),
    cancelAnimationFrame: vi.fn(),
  });
  const api = await import('./index');
  const { fetchScopes } = await import('./graphApi');
  api.initActionGraphsView({ onSelectSession: vi.fn() });
  api.openActionGraphsView();
  select.dispatchEvent(new Event('change'));
  const pointer = (type: string, pointerId: number, x = 0) =>
    canvas.dispatchEvent(
      Object.assign(new Event(type), { pointerId, clientX: x, clientY: 0, button: 0 }),
    );
  pointer('pointerdown', 1);
  pointer('lostpointercapture', 2);
  pointer('pointerdown', 2);
  expect(canvas.setPointerCapture).toHaveBeenCalledTimes(1);
  vi.mocked(window.requestAnimationFrame).mockClear();
  pointer('pointermove', 2, 20);
  expect(window.requestAnimationFrame).not.toHaveBeenCalled();
  pointer('pointermove', 1, 20);
  expect(window.requestAnimationFrame).toHaveBeenCalledOnce();
  pointer('lostpointercapture', 1);
  pointer('pointerdown', 3);
  expect(canvas.setPointerCapture).toHaveBeenCalledTimes(2);
  pointer('pointermove', 3, 20);
  pointer('pointerup', 3);
  vi.advanceTimersByTime(1);
  const clicked = vi.spyOn(canvas, 'closest');
  clicked.mockClear();
  canvas.dispatchEvent(Object.assign(new Event('click'), { detail: 1 }));
  expect(clicked).toHaveBeenCalled();
  del.dispatchEvent(new Event('click'));
  expect(del.dataset.confirm).toBe('armed');
  create.dispatchEvent(new Event('click'));
  api.closeActionGraphsView();
  expect(del.dataset.confirm).toBe('');
  expect(canvas.classList.remove).toHaveBeenCalledWith('ag-connecting');
  vi.mocked(fetchScopes).mockClear();
  api.openActionGraphsView();
  expect(fetchScopes).toHaveBeenCalledOnce();
  api.closeActionGraphsView();
});
