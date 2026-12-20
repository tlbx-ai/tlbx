import { describe, expect, it, beforeEach } from 'vitest';
import {
  clearElevatedRequestsForTest,
  getActiveElevatedRequests,
  handleElevatedWsMessage,
} from './elevatedBar';

describe('elevatedBar', () => {
  beforeEach(() => {
    clearElevatedRequestsForTest();
  });

  it('tracks local and remote Link peer requests from snapshot and state messages', () => {
    handleElevatedWsMessage({
      type: 'elevated-snapshot',
      items: [
        {
          requestId: 'req-local-1',
          sessionId: 's1',
          sessionLabel: 'Brain session',
          purpose: 'Install winget tool',
          state: 'pending',
          hostPrivilegeLabel: 'SYSTEM',
          platform: 'windows',
          executable: 'winget',
          args: ['install', 'foo'],
          hasScript: false,
          timeoutSeconds: 60,
        },
        {
          requestId: 'req-remote-1',
          sessionId: 's2',
          sessionLabel: 'Mac session',
          purpose: 'Install homebrew package',
          state: 'pending',
          hostPrivilegeLabel: 'root',
          platform: 'macos',
          executable: 'bash',
          args: ['/tmp/snap.sh'],
          hasScript: true,
          scriptFileName: 'setup.sh',
          scriptSha256: 'abcdef1234567890',
          scriptLineCount: 12,
          scriptByteLength: 320,
          timeoutSeconds: 120,
          originPeerNodeId: 'peer-mac',
          originPeerName: 'jomacneo',
          originPeerPlatform: 'macOS',
        },
      ],
    });

    expect(getActiveElevatedRequests()).toHaveLength(2);

    handleElevatedWsMessage({
      type: 'elevated-state',
      requestId: 'req-local-1',
      removed: true,
    });

    const remaining = getActiveElevatedRequests();
    expect(remaining).toHaveLength(1);
    expect(remaining[0]?.originPeerName).toBe('jomacneo');
    expect(remaining[0]?.hasScript).toBe(true);
  });
});
