import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { renderCommandsPanelInto, refreshCommandsPanel } from './commandsPanel';
import { createCommandForm } from './commandForm';
vi.mock('./commandsApi', () => ({
  getRunningSessionId: () => null,
  fetchScripts: async () => ({ scripts: [{ filename: 'go', name: 'go', extension: 'sh' }] }),
}));
vi.mock('./commandForm', () => ({ createCommandForm: vi.fn() }));
vi.mock('./outputPanel', () => ({}));
vi.mock('../../utils/dialog', () => ({}));
vi.mock('../../utils', () => ({ escapeHtml: String }));
vi.mock('../i18n', () => ({ t: String }));
it('preserves one live draft across list refreshes and replaces it on edit', async () => {
  let click: (e: unknown) => void;
  const slots = new Map<string, unknown>();
  const host = {
    addEventListener: (_: string, cb: typeof click) => {
      click = cb;
    },
    set innerHTML(html: string) {
      slots.clear();
      for (const name of ['command-create-slot', 'command-edit-slot'])
        if (html.includes(name))
          slots.set('.' + name, { replaceWith: (slot: unknown) => slots.set('.' + name, slot) });
    },
    querySelector: (name: string) => slots.get(name),
  };
  await renderCommandsPanelInto(host as never, 's');
  const press = (name: string) =>
    click({
      target: {
        closest: () => ({
          dataset: { filename: 'go' },
          classList: { contains: (cls: string) => cls === name },
        }),
      },
    });
  press('command-add-btn');
  const slot = slots.get('.command-create-slot');
  expect(slot).toBeDefined();
  await refreshCommandsPanel('s');
  expect(slots.get('.command-create-slot')).toBe(slot);
  press('command-edit-btn');
  expect([...slots.keys()]).toEqual(['.command-edit-slot']);
  expect(createCommandForm).toHaveBeenCalledTimes(2);
});
