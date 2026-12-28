import { expect, vi, it } from 'vitest';
import { openGitDock, closeGitDock } from './gitDock';
import { cancelFallback } from './gitChannel';
import { $activeSessionId } from '../../stores';
vi.mock('../terminal/scaling', () => ({ handleDockLayoutChange: vi.fn() }));
vi.mock('../sessionTabs', () => ({ setActionButtonActive: vi.fn() }));
vi.mock('./gitPanel', () => ({ renderGitPanelInto: vi.fn(), suspendGitPanel: vi.fn() }));
vi.mock('./gitChannel', () => ({ subscribeToSession: vi.fn(), cancelFallback: vi.fn() }));
vi.mock('../commands/dock', () => ({}));
vi.mock('../web', () => ({ adjustInnerDockPositions: vi.fn(), updateAllDockMargins: vi.fn() }));
vi.mock('../fileViewer', () => ({}));
vi.mock('../i18n', () => ({}));
vi.mock('./gitDockFocus', () => ({}));
it('retires the dock fallback on session switch and close', () => {
  const dock = {
    style: {},
    classList: { add: vi.fn(), remove: vi.fn() },
    querySelector: () => ({}),
  };
  vi.stubGlobal('document', { getElementById: () => dock });
  try {
    $activeSessionId.set('a');
    openGitDock('a');
    $activeSessionId.set('b');
    closeGitDock();
    expect(vi.mocked(cancelFallback).mock.calls).toEqual([['a'], ['b']]);
  } finally {
    vi.unstubAllGlobals();
  }
});
