import { describe, expect, it } from 'vitest';
import { renderMarkdown } from '../../utils/markdown';
import { scanAssistantTextEnrichment } from './assistantEnrichment';
import { getHistoryChangedFiles } from './historyContent';
import { resolveHistoryEstimatedEntryHeight } from './historyMeasurements';
import { buildAppServerControlHistoryEntries } from './historyProcessing';
import { filterReadingHistory } from './historyVisibility';
import { resolveToolCommandScript } from './toolActivityView';
import { selectProjectedToolEvidenceLines } from './toolOutput';
import {
  normalizeDisplayPath,
  parseCompactToolRow,
  summarizeToolActivityGroup,
} from './toolRowPresentation';
import { formatModelDisplayLabel } from './runtimeStatsFormatting';
import { $sessions } from '../../stores';
import type { AppServerControlHistorySnapshot } from '../../api/types';
import type { AppServerControlHistoryEntry } from './types';

describe('ACP UI and markdown regressions', () => {
  it('renders nested unordered and ordered markdown lists', () => {
    const html = renderMarkdown(
      ['- Parent item', '  - Child item A', '  - Child item B', '- Second parent'].join('\n'),
    );
    expect(html).toContain('<ul><li>Parent item');
    expect(html).toContain('<ul><li>Child item A');
    expect(html).toContain('</li><li>Child item B');
    expect(html).not.toContain('  - Child item A');
  });

  it('does not highlight ordinary prose numbers, code methods, or live session IDs', () => {
    $sessions.set({
      afa4f253: { id: 'afa4f253' } as never,
    });
    const text =
      'At 22:35, 138 tools dropped by -52 % to 18.950 tokens. Fixed JsonArray.Add<T> and JsonArray.Add(JsonNode?) in Session afa4f253 (commit 1b2c3d4).';
    const result = scanAssistantTextEnrichment(text, [
      {
        field: 'body',
        displayText: 'JsonArray.Add',
        path: 'JsonArray.Add',
        pathKind: 'relative',
        exists: false,
        isDirectory: false,
      },
    ]);

    expect(result.tokens.filter((token) => token.kind === 'number')).toEqual([]);
    expect(result.tokens.filter((token) => token.kind === 'file')).toEqual([]);
    expect(result.tokens.filter((token) => token.kind === 'git').map((t) => t.hash)).toEqual([
      '1b2c3d4',
    ]);
  });

  it('retains ACP tool entries that carry toolPresentation even with empty body and null commandText', () => {
    const snapshot = {
      history: [
        {
          id: 'tool-1',
          order: 1,
          kind: 'tool',
          status: 'completed',
          title: 'Read file',
          body: '',
          updatedAt: '2026-11-27T21:40:00Z',
          toolPresentation: {
            category: 'read',
            label: 'Read file',
            toolName: 'File /Q:/repos/Jpa/AGENTS.md',
            paths: ['Q:\\repos\\Jpa\\AGENTS.md'],
          },
        },
        {
          id: 'tool-2',
          order: 2,
          kind: 'tool',
          status: 'completed',
          title: 'Ran command',
          body: '',
          updatedAt: '2026-11-27T21:40:01Z',
          toolPresentation: {
            category: 'command',
            label: 'Ran command',
            toolName: 'git status --short',
            paths: [],
          },
        },
      ],
    } as unknown as AppServerControlHistorySnapshot;

    const entries = buildAppServerControlHistoryEntries(snapshot);
    expect(entries).toHaveLength(2);
    expect(resolveToolCommandScript(entries[1] as AppServerControlHistoryEntry)).toBe(
      'git status --short',
    );
  });

  it('normalizes POSIX-prefixed Windows paths and formats compact MCP/read tool rows cleanly', () => {
    expect(normalizeDisplayPath('/Q:/repos/Jpa/.memory/dev-projects.md')).toBe(
      'Q:\\repos\\Jpa\\.memory\\dev-projects.md',
    );

    const readEntry = {
      id: 'r1',
      kind: 'tool',
      title: 'Read file',
      sourceStatus: 'completed',
      toolPresentation: {
        category: 'read',
        label: 'Read file',
        toolName: 'File /Q:/repos/Jpa/.memory/dev-projects.md',
        paths: [],
      },
    } as unknown as AppServerControlHistoryEntry;
    const readRow = parseCompactToolRow(readEntry);
    expect(readRow.badgeTone).toBe('read');
    expect(readRow.primaryText).toBe('dev-projects.md');
    expect(readRow.secondaryPath).toBe('Q:\\repos\\Jpa\\.memory');
    expect(readRow.secondaryPathRaw).toBe('Q:\\repos\\Jpa\\.memory\\dev-projects.md');
    expect(readRow.statusKind).toBe('done');

    const mcpEntry = {
      id: 'm1',
      kind: 'tool',
      title: 'Used tool',
      sourceStatus: 'completed',
      toolPresentation: {
        category: 'other',
        label: 'Used tool',
        toolName: 'Run mcp_tlbx_repo_bind',
        paths: ['Q:\\repos\\tlbx-1'],
      },
    } as unknown as AppServerControlHistoryEntry;
    const mcpRow = parseCompactToolRow(mcpEntry);
    expect(mcpRow.badgeTone).toBe('mcp');
    expect(mcpRow.serverName).toBe('tlbx');
    expect(mcpRow.primaryText).toBe('repo_bind');
    expect(mcpRow.secondaryPath).toBe('Q:\\repos\\tlbx-1');

    const cmdEntry = {
      id: 'c1',
      kind: 'tool',
      title: 'Ran command',
      sourceStatus: 'completed',
      toolPresentation: {
        category: 'command',
        label: 'Ran command',
        toolName: 'foreach ($i in 1..4) { Write-Output $i }',
        evidence: 'l1\nl2\nl3\nl4\nl5\nl6\nl7',
        totalLineCount: 15,
        omittedLineCount: 8,
        paths: [],
      },
    } as unknown as AppServerControlHistoryEntry;
    expect(selectProjectedToolEvidenceLines(cmdEntry, { expanded: true })).toHaveLength(7);
    expect(summarizeToolActivityGroup([mcpEntry, readEntry, cmdEntry])).toContain('MCP (tlbx)');
  });

  it('formats model display labels from catalog options and raw model slugs', () => {
    expect(
      formatModelDisplayLabel('gemini-4-neon', [{ value: 'gemini-4-neon', label: 'Gemini 4 Neon' }]),
    ).toBe('Gemini 4 Neon');
    expect(formatModelDisplayLabel('gemini-4-neon')).toBe('Gemini 4 Neon');
    expect(formatModelDisplayLabel('gpt-6-astra')).toBe('GPT-6 Astra');
    expect(formatModelDisplayLabel('claude-opus-4-6')).toBe('Claude Opus 4 6');
  });

  it('skips non-existent file mentions and bare root slashes while keeping verified file links', () => {
    const result = scanAssistantTextEnrichment(
      'Prüfe ui / code struktur, JS-/CSS-Dateien, student-task.ts und Q:\\repos\\Jpa\\.memory\\dai-project.md.',
      [
        {
          field: 'body',
          displayText: '/',
          path: '/',
          pathKind: 'absolute',
          resolvedPath: 'C:\\',
          exists: true,
          isDirectory: true,
        },
        {
          field: 'body',
          displayText: 'JS-/',
          path: 'JS-/',
          pathKind: 'relative',
          exists: false,
          isDirectory: false,
        },
        {
          field: 'body',
          displayText: 'student-task.ts',
          path: 'student-task.ts',
          pathKind: 'relative',
          exists: false,
          isDirectory: false,
        },
        {
          field: 'body',
          displayText: 'Q:\\repos\\Jpa\\.memory\\dai-project.md',
          path: 'Q:\\repos\\Jpa\\.memory\\dai-project.md',
          pathKind: 'absolute',
          resolvedPath: 'Q:\\repos\\Jpa\\.memory\\dai-project.md',
          exists: true,
          isDirectory: false,
        },
      ],
    );

    expect(result.tokens.filter((token) => token.kind === 'file').map((t) => t.text)).toEqual([
      'Q:\\repos\\Jpa\\.memory\\dai-project.md',
    ]);
  });

  it('estimates compact heights for collapsed tool-activity, command, and file-change rows', () => {
    const activityEntry = {
      id: 'activity-1',
      kind: 'tool',
      body: '',
      toolActivityCount: 2,
      estimatedHeightPx: 18,
    } as unknown as AppServerControlHistoryEntry;
    expect(resolveHistoryEstimatedEntryHeight(activityEntry, 954)).toBe(36);

    const commandEntry = {
      id: 'cmd-1',
      kind: 'tool',
      body: 'git status\n' + 'line\n'.repeat(40),
      commandText: 'git status',
      estimatedHeightPx: 504,
      toolPresentation: { category: 'command', label: 'Ran command', paths: [] },
    } as unknown as AppServerControlHistoryEntry;
    expect(resolveHistoryEstimatedEntryHeight(commandEntry, 954)).toBe(40);

    const fileChangeEntry = {
      id: 'diff-1',
      kind: 'diff',
      body: '--- a/file.md\n+++ b/file.md\n@@ -1 +1 @@\n-old\n+new',
      estimatedHeightPx: 480,
      toolPresentation: {
        category: 'edit',
        label: 'Edited file',
        paths: ['Q:\\repos\\Jpa\\.memory\\dai-project.md'],
      },
    } as unknown as AppServerControlHistoryEntry;
    expect(resolveHistoryEstimatedEntryHeight(fileChangeEntry, 954)).toBeLessThan(60);

    const longAssistantEntry = {
      id: 'assistant-long',
      kind: 'assistant',
      body: Array.from({ length: 40 }, (_, i) => `Line ${i + 1}: Detailed prose response explaining the implementation.`).join('\n'),
      estimatedHeightPx: 472,
    } as unknown as AppServerControlHistoryEntry;
    expect(resolveHistoryEstimatedEntryHeight(longAssistantEntry, 864)).toBeGreaterThan(950);
  });

  it('extracts Antigravity edit paths from toolName, normalizes /Q:/ prefixes, and coalesces consecutive Changed files', () => {
    const editA = {
      id: 'edit-1',
      order: 1,
      kind: 'tool',
      tone: 'positive',
      label: 'Tool',
      title: 'Changed files',
      body: '',
      meta: '',
      toolPresentation: {
        category: 'edit',
        label: 'Changed files',
        toolName: 'File /Q:/repos/tlbx-1/src/static/css/app.css',
        totalLineCount: 0,
        omittedLineCount: 0,
        paths: [],
      },
    } as unknown as AppServerControlHistoryEntry;
    const editADup = { ...editA, id: 'edit-2', order: 2 };
    const editB = {
      ...editA,
      id: 'edit-3',
      order: 3,
      toolPresentation: {
        ...editA.toolPresentation,
        toolName: 'File /Q:/repos/tlbx-1/src/ts/utils/markdown.ts',
      },
    } as unknown as AppServerControlHistoryEntry;
    const emptyEdit = {
      ...editA,
      id: 'edit-empty',
      order: 4,
      toolPresentation: {
        category: 'edit',
        label: 'Changed files',
        toolName: '',
        totalLineCount: 0,
        omittedLineCount: 0,
        paths: [],
      },
    } as unknown as AppServerControlHistoryEntry;

    expect(getHistoryChangedFiles(editA).map((file) => file.path)).toEqual([
      'Q:\\repos\\tlbx-1\\src\\static\\css\\app.css',
    ]);

    const filtered = filterReadingHistory([editA, editADup, editB, emptyEdit], [], false);
    const fileChanges = filtered.filter((entry) => entry.toolPresentation?.category === 'edit');
    expect(fileChanges).toHaveLength(1);
    expect(getHistoryChangedFiles(fileChanges[0]!).map((file) => file.path)).toEqual([
      'Q:\\repos\\tlbx-1\\src\\static\\css\\app.css',
      'Q:\\repos\\tlbx-1\\src\\ts\\utils\\markdown.ts',
    ]);
    expect(filtered.some((entry) => entry.id === 'edit-empty')).toBe(false);
  });

  it('groups interleaved Tools and Changes across a full agent turn into one Tools and one Changes row', () => {
    const tool = (id: string, order: number): AppServerControlHistoryEntry =>
      ({
        id,
        order,
        kind: 'tool',
        tone: 'info',
        label: 'Tool',
        title: 'Read file',
        body: '',
        meta: '',
        sourceTurnId: 'turn-1',
        sourceItemId: id,
        toolPresentation: {
          category: 'read',
          label: 'Read file',
          toolName: `File ${id}`,
          totalLineCount: 0,
          omittedLineCount: 0,
          paths: [],
        },
      }) as unknown as AppServerControlHistoryEntry;
    const edit = (id: string, order: number, path: string): AppServerControlHistoryEntry =>
      ({
        id,
        order,
        kind: 'tool',
        tone: 'positive',
        label: 'Tool',
        title: 'Changed files',
        body: '',
        meta: '',
        sourceTurnId: 'turn-1',
        sourceItemId: id,
        toolPresentation: {
          category: 'edit',
          label: 'Changed files',
          toolName: `File ${path}`,
          totalLineCount: 0,
          omittedLineCount: 0,
          paths: [path],
        },
      }) as unknown as AppServerControlHistoryEntry;
    const assistant = {
      id: 'assistant-1',
      order: 10,
      kind: 'assistant',
      tone: 'info',
      label: 'Assistant',
      title: '',
      body: 'Done.',
      meta: '',
      sourceTurnId: 'turn-1',
    } as AppServerControlHistoryEntry;

    const filtered = filterReadingHistory(
      [
        tool('t1', 1),
        edit('e1', 2, 'Q:\\repos\\tlbx-1\\a.ts'),
        tool('t2', 3),
        edit('e2', 4, 'Q:\\repos\\tlbx-1\\b.ts'),
        tool('t3', 5),
        edit('e3', 6, 'Q:\\repos\\tlbx-1\\a.ts'),
        assistant,
      ],
      [],
      false,
    );

    expect(filtered).toHaveLength(3);
    expect(filtered[0]!.sourceItemType).toBe('tool_activity_summary');
    expect(filtered[0]!.toolActivityCount).toBe(3);
    expect(filtered[1]!.toolPresentation?.category).toBe('edit');
    expect(getHistoryChangedFiles(filtered[1]!).map((f) => f.path)).toEqual([
      'Q:\\repos\\tlbx-1\\a.ts',
      'Q:\\repos\\tlbx-1\\b.ts',
    ]);
    expect(filtered[2]!.id).toBe('assistant-1');

    const failedEdit = (id: string, order: number, path: string): AppServerControlHistoryEntry =>
      ({
        id,
        order,
        kind: 'diff',
        tone: 'attention',
        label: 'Changes',
        title: 'Edit failed',
        body: 'target content not found in the file',
        meta: '',
        sourceTurnId: 'turn-1',
        sourceStatus: 'failed',
        toolPresentation: {
          category: 'edit',
          label: 'Edit',
          evidenceKind: 'error',
          totalLineCount: 1,
          omittedLineCount: 0,
          paths: [path],
        },
      }) as unknown as AppServerControlHistoryEntry;

    const withRetries = filterReadingHistory(
      [
        tool('t1', 1),
        edit('e1', 2, 'Q:\\repos\\tlbx-1\\a.ts'),
        failedEdit('f1', 3, 'Q:\\repos\\tlbx-1\\b.ts'),
        tool('t2', 4),
        edit('e2', 5, 'Q:\\repos\\tlbx-1\\b.ts'),
        failedEdit('f2', 6, 'Q:\\repos\\tlbx-1\\c.ts'),
        tool('t3', 7),
        assistant,
      ],
      [],
      false,
    );
    expect(withRetries.map((entry) => entry.id)).toEqual([
      'tool-activity:t1',
      'e1',
      'f2',
      'assistant-1',
    ]);
    expect(withRetries[0]!.toolActivityCount).toBe(3);
    expect(getHistoryChangedFiles(withRetries[1]!).map((f) => f.path)).toEqual([
      'Q:\\repos\\tlbx-1\\a.ts',
      'Q:\\repos\\tlbx-1\\b.ts',
    ]);

    const failedShell = {
      id: 'shell-fail',
      order: 3.5,
      kind: 'tool',
      tone: 'attention',
      label: 'Tool',
      title: 'Shell',
      body: "@'",
      meta: '',
      sourceTurnId: 'turn-1',
      sourceItemId: 'shell-fail',
      sourceStatus: 'failed',
      toolPresentation: {
        category: 'command',
        label: 'Shell',
        toolName: "@'",
        exitCode: 1,
        evidenceKind: 'error',
        totalLineCount: 1,
        omittedLineCount: 0,
        paths: [],
      },
    } as unknown as AppServerControlHistoryEntry;
    const mcpCall = {
      id: 'mcp-1',
      order: 4.5,
      kind: 'tool',
      tone: 'info',
      label: 'Tool',
      title: 'MCP',
      body: '',
      meta: '',
      sourceTurnId: 'turn-1',
      sourceItemId: 'mcp-1',
      sourceStatus: 'completed',
      toolPresentation: {
        category: 'other',
        label: 'MCP',
        toolName: 'mcp_tlbx_sessions_list',
        mcp: { server: 'tlbx', tool: 'sessions_list' },
        totalLineCount: 0,
        omittedLineCount: 0,
        paths: [],
      },
    } as unknown as AppServerControlHistoryEntry;

    const withShellAndMcp = filterReadingHistory(
      [
        tool('t1', 1),
        failedShell,
        mcpCall,
        tool('t2', 5),
        edit('e1', 6, 'Q:\\repos\\tlbx-1\\a.ts'),
        assistant,
      ],
      [],
      false,
    );
    expect(withShellAndMcp.map((entry) => entry.id)).toEqual([
      'tool-activity:t1',
      'e1',
      'assistant-1',
    ]);
    expect(withShellAndMcp[0]!.toolActivityCount).toBe(4);
  });
});
