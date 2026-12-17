import { describe, expect, it } from 'vitest';
import type { Session } from '../../types';
import { getSessionDisplayInfo } from './sessionList';
import { buildHierarchicalSessionEntries } from './sessionTree';

function makeSession(overrides: Partial<Session> = {}): Session {
  return {
    id: 's1',
    pid: 1,
    createdAt: '',
    isRunning: true,
    exitCode: null,
    cols: 120,
    rows: 30,
    shellType: 'Pwsh',
    name: null,
    terminalTitle: null,
    topic: null,
    notes: null,
    manuallyNamed: false,
    currentDirectory: 'Q:\\repos\\Jpa',
    foregroundPid: null,
    foregroundName: null,
    foregroundCommandLine: null,
    foregroundDisplayName: null,
    foregroundProcessIdentity: null,
    order: 0,
    parentSessionId: null,
    bookmarkId: null,
    workspacePath: null,
    surface: null,
    isAdHoc: true,
    agentControlled: false,
    appServerControlOnly: false,
    profileHint: null,
    isBackground: false,
    ...overrides,
  };
}

describe('getSessionDisplayInfo', () => {
  it('omits redundant shell/cmd.exe subtitle for named terminal sessions', () => {
    expect(
      getSessionDisplayInfo(
        makeSession({
          name: 'JPA',
          terminalTitle: 'C:\\WINDOWS\\system32\\cmd.exe',
        }),
      ),
    ).toEqual({ primary: 'JPA', secondary: null });

    expect(
      getSessionDisplayInfo(
        makeSession({
          name: 'JPA',
          terminalTitle: null,
        }),
      ),
    ).toEqual({ primary: 'JPA', secondary: null });
  });

  it('keeps surface subtitle for named Agent Controller sessions', () => {
    const info = getSessionDisplayInfo(
      makeSession({
        name: 'Review',
        appServerControlOnly: true,
        profileHint: 'codex',
      }),
    );
    expect(info.primary).toBe('Review');
    expect(info.secondary).toBeTruthy();
  });

  it('ignores bare cmd.exe wrapper titles on unnamed terminal sessions and keeps real app titles', () => {
    expect(
      getSessionDisplayInfo(
        makeSession({
          name: null,
          terminalTitle: 'C:\\WINDOWS\\system32\\cmd.exe',
        }),
      ).useProcessAsTitle,
    ).toBe(true);

    expect(
      getSessionDisplayInfo(
        makeSession({
          name: null,
          terminalTitle: 'Claude Code',
        }),
      ),
    ).toEqual({ primary: 'Claude Code', secondary: null });
  });
});

describe('buildHierarchicalSessionEntries', () => {
  it('groups child background sessions under their parent and supports collapse/expand', () => {
    const parent = { id: 'p1', session: makeSession({ id: 'p1', topic: 'Parent' }) };
    const child = {
      id: 'c1',
      session: makeSession({
        id: 'c1',
        parentSessionId: 'p1',
        isBackground: true,
        topic: 'Worker',
      }),
    };
    const other = { id: 'p2', session: makeSession({ id: 'p2', topic: 'Other' }) };

    const expanded = buildHierarchicalSessionEntries([parent, other, child], new Set(), null);
    expect(expanded.map((r) => [r.entry.id, r.depth, r.childCount, r.isCompactChild])).toEqual([
      ['p1', 0, 1, false],
      ['c1', 1, 0, true],
      ['p2', 0, 0, false],
    ]);

    const collapsed = buildHierarchicalSessionEntries(
      [parent, other, child],
      new Set(['p1']),
      null,
    );
    expect(collapsed.map((r) => [r.entry.id, r.isExpanded, r.childCount])).toEqual([
      ['p1', false, 1],
      ['p2', false, 0],
    ]);

    // Selecting the child keeps its ancestor expanded even if collapsed.
    const activeChild = buildHierarchicalSessionEntries(
      [parent, other, child],
      new Set(['p1']),
      'c1',
    );
    expect(activeChild.map((r) => r.entry.id)).toEqual(['p1', 'c1', 'p2']);
  });
});
