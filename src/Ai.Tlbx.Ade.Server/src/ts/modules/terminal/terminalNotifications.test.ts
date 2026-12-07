import { describe, expect, it } from 'vitest';
import {
  buildTerminalNotificationBody,
  buildTerminalNotificationTitle,
} from './terminalNotifications';

describe('terminal notification formatting', () => {
  it('includes session name and topic in title and body', () => {
    const context = { sessionName: 'Jpa', topic: 'Fix mobile reconnect' };
    expect(buildTerminalNotificationTitle(context)).toBe('Jpa — Fix mobile reconnect');
    expect(
      buildTerminalNotificationBody(
        { protocol: 'cli', title: 'Antigravity', body: 'Ready for next prompt' },
        context,
      ),
    ).toBe('Jpa · Fix mobile reconnect\nAntigravity: Ready for next prompt');
  });

  it('includes session name even when no topic is set', () => {
    const context = { sessionName: 'tlbx-1', topic: null };
    expect(buildTerminalNotificationTitle(context)).toBe('tlbx-1');
    expect(
      buildTerminalNotificationBody(
        { protocol: 'cli', title: 'Antigravity', body: 'Ready for next prompt' },
        context,
      ),
    ).toBe('tlbx-1\nAntigravity: Ready for next prompt');
  });

  it('avoids repeating the session name when signal title matches it', () => {
    const context = { sessionName: 'Jpa', topic: 'Release prep' };
    expect(
      buildTerminalNotificationBody(
        { protocol: 'osc777', title: 'Jpa', body: 'Build finished' },
        context,
      ),
    ).toBe('Jpa · Release prep\nBuild finished');
  });
});
