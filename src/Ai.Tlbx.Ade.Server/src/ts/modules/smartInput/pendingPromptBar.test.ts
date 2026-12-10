import { describe, expect, it, beforeEach } from 'vitest';
import {
  supportsNativeMidTurnSteer,
  clearAppServerControlTurnSessionState,
} from '../appServerControl/input';
import {
  clearPendingComposerPrompts,
  enqueuePendingComposerPrompt,
  getPendingComposerPrompts,
  removePendingComposerPrompt,
  shiftPendingComposerPrompt,
} from './pendingPromptBar';

const EMPTY_DRAFT = {
  parts: [],
  nextOrdinalByKind: {
    image: 1,
    text: 1,
    file: 1,
  },
};

describe('supportsNativeMidTurnSteer', () => {
  it('returns true only for providers with native non-interrupting mid-turn steer', () => {
    expect(supportsNativeMidTurnSteer('codex')).toBe(true);
    expect(supportsNativeMidTurnSteer('claude')).toBe(true);
    expect(supportsNativeMidTurnSteer('Codex')).toBe(true);
    expect(supportsNativeMidTurnSteer('antigravity')).toBe(false);
    expect(supportsNativeMidTurnSteer('gemini')).toBe(false);
    expect(supportsNativeMidTurnSteer('copilot')).toBe(false);
    expect(supportsNativeMidTurnSteer('opencode')).toBe(false);
    expect(supportsNativeMidTurnSteer(null)).toBe(false);
    expect(supportsNativeMidTurnSteer(undefined)).toBe(false);
  });
});

describe('pendingPromptBar queue state', () => {
  const sessionId = 'ses-pending-test';

  beforeEach(() => {
    clearPendingComposerPrompts(sessionId);
    clearAppServerControlTurnSessionState(sessionId);
  });

  it('queues prompts in FIFO order, supports explicit removal, and shifts on flush', () => {
    const first = enqueuePendingComposerPrompt(sessionId, {
      text: 'Check logs after deploy',
      draft: EMPTY_DRAFT,
      attachments: [],
    });
    const second = enqueuePendingComposerPrompt(sessionId, {
      text: 'Second follow-up',
      draft: EMPTY_DRAFT,
      attachments: [],
    });

    expect(getPendingComposerPrompts(sessionId).map((p) => p.id)).toEqual([first.id, second.id]);

    const removed = removePendingComposerPrompt(sessionId, first.id);
    expect(removed?.text).toBe('Check logs after deploy');
    expect(getPendingComposerPrompts(sessionId).map((p) => p.id)).toEqual([second.id]);

    const shifted = shiftPendingComposerPrompt(sessionId);
    expect(shifted?.text).toBe('Second follow-up');
    expect(getPendingComposerPrompts(sessionId)).toHaveLength(0);
  });
});
