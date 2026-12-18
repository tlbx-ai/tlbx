import { afterEach, describe, expect, it } from 'vitest';
import {
  getActiveSecretPrompts,
  resetSecretPromptStateForTests,
  tryHandleSecretPromptWsMessage,
} from './secretPromptBar';

describe('secretPromptBar', () => {
  afterEach(() => {
    resetSecretPromptStateForTests();
  });

  it('tracks snapshot and pending/saved/cancelled state transitions', () => {
    expect(
      tryHandleSecretPromptWsMessage({
        type: 'secret-prompt-snapshot',
        items: [
          {
            requestId: 'req-1',
            name: 'rdp-brain',
            purpose: 'Test RDP login',
            fields: [
              { key: 'username', label: 'Username', secret: false, required: true },
              { key: 'password', label: 'Password', secret: true, required: true },
            ],
          },
        ],
      }),
    ).toBe(true);

    expect(getActiveSecretPrompts()).toHaveLength(1);
    expect(getActiveSecretPrompts()[0]?.name).toBe('rdp-brain');
    expect(getActiveSecretPrompts()[0]?.fields[0]?.secret).toBe(false);
    expect(getActiveSecretPrompts()[0]?.fields[1]?.secret).toBe(true);

    expect(
      tryHandleSecretPromptWsMessage({
        type: 'secret-prompt-state',
        action: 'saved',
        requestId: 'req-1',
      }),
    ).toBe(true);

    expect(getActiveSecretPrompts()).toHaveLength(0);
  });

  it('adds pending prompts and ignores unrelated websocket messages', () => {
    expect(tryHandleSecretPromptWsMessage({ type: 'other-event' })).toBe(false);
    expect(tryHandleSecretPromptWsMessage(null)).toBe(false);

    expect(
      tryHandleSecretPromptWsMessage({
        type: 'secret-prompt-state',
        action: 'pending',
        requestId: 'req-2',
        item: {
          requestId: 'req-2',
          name: 'rdp-atr57',
          purpose: 'Store RDP test credentials',
          fields: [{ key: 'password', label: 'Password', secret: true, required: true }],
        },
      }),
    ).toBe(true);

    expect(getActiveSecretPrompts()).toHaveLength(1);
    expect(getActiveSecretPrompts()[0]?.requestId).toBe('req-2');

    expect(
      tryHandleSecretPromptWsMessage({
        type: 'secret-prompt-state',
        action: 'cancelled',
        requestId: 'req-2',
      }),
    ).toBe(true);

    expect(getActiveSecretPrompts()).toHaveLength(0);
  });
});
