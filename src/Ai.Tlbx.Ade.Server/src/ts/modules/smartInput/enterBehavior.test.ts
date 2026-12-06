import { describe, expect, it } from 'vitest';
import {
  shouldInsertLineBreakOnEnter,
  shouldSubmitSmartInputOnEnter,
  type SmartInputEnterEvent,
} from './enterBehavior';

function createEnterEvent(overrides: Partial<SmartInputEnterEvent> = {}): SmartInputEnterEvent {
  return {
    altKey: false,
    ctrlKey: false,
    key: 'Enter',
    metaKey: false,
    shiftKey: false,
    ...overrides,
  };
}

describe('enterBehavior', () => {
  it('submits on plain Enter on desktop and inserts line break on Shift+Enter', () => {
    const plainEnter = createEnterEvent();
    const shiftEnter = createEnterEvent({ shiftKey: true });

    expect(shouldSubmitSmartInputOnEnter(plainEnter)).toBe(true);
    expect(shouldInsertLineBreakOnEnter(plainEnter)).toBe(false);
    expect(shouldSubmitSmartInputOnEnter(shiftEnter)).toBe(false);
    expect(shouldInsertLineBreakOnEnter(shiftEnter)).toBe(true);
  });

  it('inserts line break on plain Enter and never submits when preferLineBreakOnEnter is enabled (mobile/touch)', () => {
    const plainEnter = createEnterEvent();
    const shiftEnter = createEnterEvent({ shiftKey: true });

    expect(shouldSubmitSmartInputOnEnter(plainEnter, { preferLineBreakOnEnter: true })).toBe(false);
    expect(shouldInsertLineBreakOnEnter(plainEnter, { preferLineBreakOnEnter: true })).toBe(true);
    expect(shouldSubmitSmartInputOnEnter(shiftEnter, { preferLineBreakOnEnter: true })).toBe(false);
    expect(shouldInsertLineBreakOnEnter(shiftEnter, { preferLineBreakOnEnter: true })).toBe(true);
  });
});
