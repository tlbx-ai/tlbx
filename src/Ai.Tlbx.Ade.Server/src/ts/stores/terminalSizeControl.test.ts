import { afterEach, describe, expect, it, vi } from 'vitest';
import type { TerminalSizeControlStatus } from '../types';
import {
  $terminalSizeControls,
  OUTPUT_GRID_CONFIRMATION_MS,
  forgetTerminalOutputGrid,
  getTerminalSizeControl,
  getTerminalSizeDimensions,
  observeTerminalOutputGrid,
  removeTerminalSizeControlSource,
  setTerminalSizeControl,
  setTerminalSizeControlsForSource,
} from './index';

const source = 'hub:race-test';
const sessionId = 'hub:race-test:session-1';

function status(epoch: number, isOwner: boolean): TerminalSizeControlStatus {
  return {
    sessionId,
    isOwner,
    hasOwner: true,
    ownerOnline: true,
    canTakeOverAutomatically: isOwner,
    epoch,
  };
}

describe('terminal size-control projection', () => {
  afterEach(() => {
    removeTerminalSizeControlSource(source);
    forgetTerminalOutputGrid(sessionId);
    vi.useRealTimers();
  });

  it('keeps unchanged snapshots and unaffected sessions stable', () => {
    const second = { ...status(9, false), sessionId: 'hub:race-test:session-2' };
    setTerminalSizeControlsForSource(source, [status(9, false), second]);
    const before = $terminalSizeControls.get();
    setTerminalSizeControlsForSource(source, [{ ...status(9, false) }, { ...second }]);
    expect($terminalSizeControls.get()).toBe(before);
    setTerminalSizeControlsForSource(source, [status(10, true), { ...second }]);
    expect($terminalSizeControls.get()).not.toBe(before);
    expect($terminalSizeControls.get()[second.sessionId]).toBe(before[second.sessionId]);
    setTerminalSizeControlsForSource(source, [status(10, true)]);
    expect($terminalSizeControls.get()[second.sessionId]).toBeUndefined();
  });

  it('does not let a delayed command response regress an authoritative epoch', () => {
    setTerminalSizeControlsForSource(source, [status(9, false)]);

    setTerminalSizeControl(status(8, true));

    expect(getTerminalSizeControl(sessionId)).toEqual(status(9, false));
  });

  it('accepts same-epoch online-state updates and newer ownership epochs', () => {
    setTerminalSizeControlsForSource(source, [status(9, false)]);
    const offline = { ...status(9, false), ownerOnline: false };

    setTerminalSizeControl(offline);
    expect(getTerminalSizeControl(sessionId)?.ownerOnline).toBe(false);

    setTerminalSizeControl(status(10, true));
    expect(getTerminalSizeControl(sessionId)).toEqual(status(10, true));
  });

  it('keeps the confirmed grid against older responses and snapshots at the same epoch', () => {
    const current = { ...status(9, true), cols: 103, rows: 44, sizeRevision: 2 };
    const stale = { ...current, cols: 158, rows: 54, sizeRevision: 1 };
    setTerminalSizeControl(current);
    setTerminalSizeControl(stale);
    setTerminalSizeControlsForSource(source, [stale]);
    expect(getTerminalSizeControl(sessionId)).toEqual(current);
    expect(getTerminalSizeDimensions(sessionId, 158, 54)).toEqual({ cols: 103, rows: 44 });
    setTerminalSizeControl({ ...current, isOwner: false, epoch: 10 });
    expect(getTerminalSizeDimensions(sessionId, 158, 54)).toEqual({ cols: 103, rows: 44 });
  });

  it('uses output dimensions until the remote host provides a confirmed grid', () => {
    setTerminalSizeControl(status(9, false));
    expect(getTerminalSizeDimensions(sessionId, 158, 54)).toEqual({ cols: 158, rows: 54 });
  });

  const wide = { cols: 190, rows: 50 };
  const narrow = { cols: 148, rows: 40 };
  const control = (sizeRevision: number, grid: { cols: number; rows: number }) => {
    setTerminalSizeControl({ ...status(9, false), ...grid, sizeRevision });
  };
  const output = (grid: { cols: number; rows: number }) => {
    observeTerminalOutputGrid(sessionId, grid.cols, grid.rows);
    return getTerminalSizeDimensions(sessionId, grid.cols, grid.rows);
  };

  it('follows output into a new grid before the control update arrives', () => {
    control(1, narrow);
    expect(output(narrow)).toEqual(narrow);
    expect(output(wide)).toEqual(wide);
    control(2, wide);
    expect(output(narrow)).toEqual(narrow);
    control(3, narrow);
    expect(output(wide)).toEqual(wide);
  });

  it('keeps the confirmed grid while output of replaced grids still arrives', () => {
    control(1, narrow);
    output(narrow);
    control(2, { cols: 160, rows: 44 });
    control(3, wide);
    expect(output(narrow)).toEqual(wide);
    expect(output({ cols: 160, rows: 44 })).toEqual(wide);
    expect(output(wide)).toEqual(wide);
  });

  it('returns to the control state when an announced grid is never confirmed', () => {
    vi.useFakeTimers();
    control(1, narrow);
    output(narrow);
    expect(output(wide)).toEqual(wide);
    vi.advanceTimersByTime(OUTPUT_GRID_CONFIRMATION_MS);
    expect(getTerminalSizeDimensions(sessionId, wide.cols, wide.rows)).toEqual(narrow);
  });
});
