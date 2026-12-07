import { describe, expect, it } from 'vitest';
import { splitHarnessHandoffEntry } from './harnessHandoffRender';
import { filterReadingHistory } from './historyVisibility';
import type { AppServerControlHistoryEntry } from './types';

function makeUserEntry(body: string): AppServerControlHistoryEntry {
  return {
    id: 'entry-1',
    order: 10,
    kind: 'user',
    label: 'You',
    title: '',
    meta: '',
    body,
    streaming: false,
    tone: 'neutral',
  };
}

describe('harness handoff history rendering', () => {
  it('splits a handoff envelope into a divider entry plus clean user prompt', () => {
    const envelope =
      '<!-- tlbx:handoff {"v":1,"conv":"conv_1","fromProvider":"antigravity","fromModel":"gemini-4-neon","toProvider":"codex","toModel":"gpt-6-astra","mode":"full","turns":6,"skippedTools":42,"changedFiles":3} -->\n' +
      '[Context handoff (full): antigravity (gemini-4-neon) -> codex (gpt-6-astra)]\n' +
      'Changed files: a.cs, b.ts, c.css\n' +
      '<!-- /tlbx:handoff -->\n\n' +
      'Continue with the unit tests.';

    const split = splitHarnessHandoffEntry(makeUserEntry(envelope));
    expect(split).toHaveLength(2);

    const [divider, userMsg] = split;
    expect(divider?.kind).toBe('notice');
    expect(divider?.sourceItemType).toBe('harness_handoff');
    expect(divider?.title).toBe('antigravity (gemini-4-neon) → codex (gpt-6-astra)');
    expect(divider?.meta).toBe('6 turns · 42 tools omitted · 3 files');
    expect(divider?.body).toContain('Changed files: a.cs, b.ts, c.css');

    expect(userMsg?.kind).toBe('user');
    expect(userMsg?.body).toBe('Continue with the unit tests.');
  });

  it('keeps harness_handoff divider entries visible in reading mode', () => {
    const envelope =
      '<!-- tlbx:handoff {"v":1,"conv":"conv_1","fromProvider":"codex","toProvider":"claude","turns":2,"skippedTools":10} -->\n' +
      'Summary\n' +
      '<!-- /tlbx:handoff -->\n\n' +
      'Next step';
    const entries = splitHarnessHandoffEntry(makeUserEntry(envelope));
    const visible = filterReadingHistory(entries, [], false);
    expect(visible.map((e) => e.sourceItemType ?? e.kind)).toEqual(['harness_handoff', 'user']);
  });
});
