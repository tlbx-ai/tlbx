import { isNativeWorkspace } from '../nativeWorkspace';
import { requestSizeControlForCurrentInput } from '../comms';
import { autoResizeAllTerminalsImmediate } from '../terminal/scaling';
import { hasPrecisePointer } from '../touchController/detection';
import { adjustInnerDockPositions, updateAllDockMargins } from '../web/webDock';
import { focusLayoutSession } from './layoutStore';

const dockSelector =
  '.main-content > :is(.git-dock,.file-viewer-dock,.commands-dock,.web-preview-dock,.android-device-dock)';

function foldBounds(extent: number): [number, number] | null {
  const style = getComputedStyle(document.documentElement);
  const start = extent * Number(style.getPropertyValue('--tlbx-fold-start'));
  const end = extent * Number(style.getPropertyValue('--tlbx-fold-end'));
  return start > 0 && end >= start && end <= extent ? [start, end] : null;
}

function focusTappedTerminal(app: HTMLElement, target: Element): void {
  const terminal = target.closest('.terminal-container');
  if (!terminal) return;
  const sessionId = terminal.closest<HTMLElement>('.layout-leaf')?.dataset.sessionId;
  if (sessionId && document.documentElement.dataset.tlbxFoldKeys) {
    focusLayoutSession(sessionId);
    requestSizeControlForCurrentInput(sessionId);
  }
  // With a pointer attached, the usual touch overlay isn't present. WebKit
  // still needs focus during the finger tap to open the software keyboard.
  if (!hasPrecisePointer() || app.querySelector('.smart-input-docked.visible')) return;
  target
    .closest('.xterm')
    ?.querySelector<HTMLTextAreaElement>('textarea.xterm-helper-textarea')
    ?.focus({ preventScroll: true });
}

function bindTerminalTaps(app: HTMLElement): void {
  let start: Touch | undefined;
  let time = 0;
  app.addEventListener(
    'touchstart',
    (event) => {
      start = event.touches.length === 1 ? event.touches[0] : undefined;
      time = event.timeStamp;
    },
    { capture: true, passive: true },
  );
  app.addEventListener(
    'touchend',
    (event) => {
      const down = start;
      start = undefined;
      const up = event.changedTouches[0];
      if (!down || !up || event.timeStamp - time > 300 || !event.isTrusted) return;
      if (Math.hypot(up.clientX - down.clientX, up.clientY - down.clientY) > 8) return;
      if (event.target instanceof Element) focusTappedTerminal(app, event.target);
    },
    { capture: true, passive: true },
  );
}

function undividedLayout(docked: Element | null, split: Element | null): string {
  if (window.innerWidth <= 768) return split ? 'compact' : '';
  if (docked) return 'flat-dock';
  return split ? 'book-split' : 'flat';
}

// The native shells report the visible division in viewport coordinates. A split-screen
// window may have no division at all, even when the device itself is folded.
function chooseLayout(app: HTMLElement, fold: string): string {
  const docked = app.querySelector(dockSelector + ':not(.hidden)');
  const split = app.querySelector(
    '.layout-root:not(.hidden) > .layout-split > .layout-leaf:first-child + .layout-leaf:last-child',
  );
  if (!fold || fold === 'flat') return undividedLayout(docked, split);

  const bounds = foldBounds(fold === 'vertical' ? window.innerWidth : window.innerHeight);
  if (!bounds) return undividedLayout(docked, split);
  const [start, end] = bounds;
  if (fold === 'vertical') {
    if (Math.min(start, window.innerWidth - end) < 280) return undividedLayout(docked, split);
    if (docked) return 'book-dock';
    return split ? 'book-split' : 'book';
  }
  if (fold !== 'horizontal' || start < 200) return undividedLayout(docked, split);
  // When the keyboard occupies almost all of the lower half, keep the
  // controls above the fold rather than leaving a clipped strip of content.
  if (window.innerHeight - end < 160) return 'top';
  if (docked) return 'laptop-dock';
  return split ? 'laptop-split' : 'laptop';
}

export function initFoldLayout(renderSessions: () => void): void {
  const root = document.documentElement;
  const app = document.getElementById('app');
  if (!isNativeWorkspace() || !app) return;

  // A workspace can start on the cover before the system reports a fold.
  let listeningForTaps = hasPrecisePointer();
  if (listeningForTaps) bindTerminalTaps(app);
  let pending = 0;
  const refresh = (): void => {
    if (pending) return;
    pending = requestAnimationFrame(() => {
      pending = 0;
      const fold = root.dataset.tlbxFold;
      const layout = root.dataset.tlbxFoldKeys ? chooseLayout(app, fold ?? '') : '';
      if (!layout && !app.dataset.foldLayout) return;
      const changed = layout !== (app.dataset.foldLayout ?? '');
      if (layout) app.dataset.foldLayout = layout;
      else delete app.dataset.foldLayout;
      if (changed) renderSessions();
      if (layout === 'laptop-split') {
        const top = app.querySelector('.layout-root')?.getBoundingClientRect().top ?? 0;
        app.style.setProperty('--fold-layout-top', `${top}px`);
      } else {
        app.style.removeProperty('--fold-layout-top');
      }
      adjustInnerDockPositions();
      updateAllDockMargins();
      autoResizeAllTerminalsImmediate();
    });
  };
  const panels = new MutationObserver(refresh);
  const sync = (): void => {
    panels.disconnect();
    window.removeEventListener('resize', refresh);
    if (root.dataset.tlbxFold || root.dataset.tlbxFoldKeys) {
      // The shell can confirm a hinge on the cover before the inner display
      // opens. Keep input working when the keyboard covers the division.
      if (!root.dataset.tlbxFoldKeys) root.dataset.tlbxFoldKeys = '1';
      if (!listeningForTaps) {
        bindTerminalTaps(app);
        listeningForTaps = true;
      }
      app.querySelectorAll(dockSelector + ', .layout-root').forEach((panel) => {
        panels.observe(panel, {
          attributeFilter: ['class'],
          childList: panel.classList.contains('layout-root'),
        });
      });
      window.addEventListener('resize', refresh);
    }
    refresh();
  };
  new MutationObserver(sync).observe(root, {
    attributeFilter: ['data-tlbx-fold', 'data-tlbx-fold-keys'],
  });
  sync();
}
