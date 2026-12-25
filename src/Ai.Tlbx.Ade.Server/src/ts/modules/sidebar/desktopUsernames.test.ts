import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  getPreferredDesktopUsername,
  getRememberedDesktopUsernames,
  rememberDesktopUsername,
  removeRememberedDesktopUsername,
} from './desktopUsernames';

describe('desktopUsernames', () => {
  const storage = new Map<string, string>();

  beforeEach(() => {
    storage.clear();
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => storage.get(key) ?? null,
      setItem: (key: string, value: string) => {
        storage.set(key, value);
      },
      removeItem: (key: string) => {
        storage.delete(key);
      },
      clear: () => {
        storage.clear();
      },
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('remembers usernames per peer and protocol in MRU order and deduplicates case-insensitively', () => {
    rememberDesktopUsername('rdp', 'peer-a', 'CORP\\johan');
    rememberDesktopUsername('rdp', 'peer-a', 'admin');
    rememberDesktopUsername('rdp', 'peer-a', 'corp\\johan');

    expect(getPreferredDesktopUsername('rdp', 'peer-a')).toBe('corp\\johan');
    expect(getRememberedDesktopUsernames('rdp', 'peer-a')).toEqual(['corp\\johan', 'admin']);
  });

  it('prioritizes peer-specific usernames while falling back to protocol-wide recent usernames', () => {
    rememberDesktopUsername('rdp', 'peer-a', 'work\\alice');
    rememberDesktopUsername('rdp', 'peer-b', 'bob');
    rememberDesktopUsername('vnc', 'peer-a', 'macuser');

    expect(getRememberedDesktopUsernames('rdp', 'peer-a')).toEqual(['work\\alice', 'bob']);
    expect(getRememberedDesktopUsernames('rdp', 'peer-c')).toEqual(['bob', 'work\\alice']);
    expect(getRememberedDesktopUsernames('vnc', 'peer-b')).toEqual(['macuser']);
  });

  it('removes forgotten usernames cleanly', () => {
    rememberDesktopUsername('vnc', 'peer-a', 'johan');
    rememberDesktopUsername('vnc', 'peer-a', 'backup');
    removeRememberedDesktopUsername('vnc', 'peer-a', 'JOHAN');

    expect(getRememberedDesktopUsernames('vnc', 'peer-a')).toEqual(['backup']);
  });
});
