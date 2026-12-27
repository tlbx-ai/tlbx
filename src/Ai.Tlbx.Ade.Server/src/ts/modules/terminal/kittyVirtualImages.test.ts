import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Terminal } from '@xterm/xterm';
import { KittyVirtualImages } from './kittyVirtualImages';

describe('KittyVirtualImages', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('does not allocate or clear a canvas during terminal renders when no images are stored', () => {
    const appendChild = vi.fn();
    const createElement = vi.fn();
    let onRenderCallback: (() => void) | null = null;

    vi.stubGlobal('document', { createElement });

    const screen = { appendChild } as unknown as HTMLElement;
    const terminal = {
      element: { querySelector: () => screen },
      dimensions: {
        device: { canvas: { width: 1920, height: 1080 }, cell: { width: 10, height: 20 } },
        css: { canvas: { width: 960, height: 540 } },
      },
      parser: {
        registerApcHandler: () => ({ dispose: vi.fn() }),
        registerEscHandler: () => ({ dispose: vi.fn() }),
        registerCsiHandler: () => ({ dispose: vi.fn() }),
      },
      onRender: (cb: () => void) => {
        onRenderCallback = cb;
        return { dispose: vi.fn() };
      },
      onScroll: () => ({ dispose: vi.fn() }),
      onResize: () => ({ dispose: vi.fn() }),
      buffer: {
        onBufferChange: () => ({ dispose: vi.fn() }),
      },
    } as unknown as Terminal;

    const addon = new KittyVirtualImages();
    addon.activate(terminal);
    expect(createElement).not.toHaveBeenCalled();
    expect(appendChild).not.toHaveBeenCalled();

    onRenderCallback?.();
    onRenderCallback?.();
    expect(createElement).not.toHaveBeenCalled();
    expect(appendChild).not.toHaveBeenCalled();

    addon.dispose();
  });
});
