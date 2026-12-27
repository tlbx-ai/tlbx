import { it, expect, vi, afterEach } from 'vitest';
afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});
import { initDockState } from './dockState';
import {
  $activeSessionId,
  $gitPanelDocked,
  $commandsPanelDocked,
  $fileViewerDocked,
} from '../stores';
import { closeGitDock } from './git/gitDock';
import { closeCommandsDock } from './commands/dock';
import { closeFileViewerDock } from './fileViewer';
vi.mock('./git/gitDock', () => ({ closeGitDock: vi.fn() }));
vi.mock('./commands/dock', () => ({ closeCommandsDock: vi.fn() }));
vi.mock('./fileViewer', () => ({ closeFileViewerDock: vi.fn() }));
it('preserves initial ownership and closes every conflicting dock on a session change', () => {
  $activeSessionId.set('a');
  $gitPanelDocked.set(true);
  $commandsPanelDocked.set(true);
  $fileViewerDocked.set(true);
  initDockState();
  expect(closeGitDock).not.toHaveBeenCalled();
  $activeSessionId.set('b');
  for (const close of [closeGitDock, closeCommandsDock, closeFileViewerDock])
    expect(close).toHaveBeenCalledTimes(1);
});
