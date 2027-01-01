import { describe, expect, it } from 'vitest';
import {
  parseRdpHotkeyScancodes,
  resolveRdpScancode,
  splitDomainUsername,
} from './computerUseRdpBridge';

describe('computerUseRdpBridge helpers', () => {
  it('maps standard and extended PS/2 AT/XT scancodes for RDP', () => {
    expect(resolveRdpScancode('Ctrl')).toBe(0x001d);
    expect(resolveRdpScancode('Alt')).toBe(0x0038);
    expect(resolveRdpScancode('Delete')).toBe(0xe053);
    expect(resolveRdpScancode('Win')).toBe(0xe05b);
    expect(resolveRdpScancode('Enter')).toBe(0x001c);
    expect(resolveRdpScancode('F12')).toBe(0x0058);
    expect(resolveRdpScancode('unknown-key')).toBeNull();
  });

  it('parses hotkey chords and rejects unsupported keys', () => {
    expect(parseRdpHotkeyScancodes('Ctrl+Alt+Delete')).toEqual([0x001d, 0x0038, 0xe053]);
    expect(parseRdpHotkeyScancodes('Win+R')).toEqual([0xe05b, 0x0013]);
    expect(() => parseRdpHotkeyScancodes('Ctrl+BogusKey')).toThrow(/Unsupported RDP key/);
  });

  it('splits DOMAIN\\username and respects explicit domain', () => {
    expect(splitDomainUsername('CORP\\alice')).toEqual({ domain: 'CORP', username: 'alice' });
    expect(splitDomainUsername('alice', 'WORK')).toEqual({ domain: 'WORK', username: 'alice' });
    expect(splitDomainUsername('alice')).toEqual({ username: 'alice' });
  });
});
