import { describe, expect, it } from 'vitest';
import {
  getLauncherPathLeafName,
  normalizeLauncherPathKey,
  parsePathBreadcrumbs,
  pastedAddress,
} from './filePaths';
import { buildBreadcrumbsHtml } from './fileAddress';
import { FileNavigationHistory } from './fileViewer/navigationHistory';

describe('address input', () => {
  it.each([
    ['"C:\\My Folder\\A.md"', 'C:\\My Folder\\A.md'],
    ["'/var/tmp/a b'", '/var/tmp/a b'],
    ['\\\\machine\\share\\a', '\\\\machine\\share\\a'],
    ['file:///home/test%20file', 'file:///home/test%20file'],
    ['~/notes', '~/notes'],
    ['C:', 'C:'],
    ['/', '/'],
    ['a snippet', null],
    ['/a\n/b', null],
    ['/a\0b', null],
    ['https://example.com', null],
  ])('handles %j', (input, expected) => {
    expect(pastedAddress(input)).toBe(expected);
  });
  it('keeps Unix names distinct even on a Windows client', () => {
    expect(normalizeLauncherPathKey('/Data/A')).not.toBe(normalizeLauncherPathKey('/data/a'));
    expect(normalizeLauncherPathKey('/Data/a\\')).toBe('/Data/a\\');
    expect(getLauncherPathLeafName('/Data/a\\b ')).toBe('a\\b ');
    expect(parsePathBreadcrumbs('/data/A/')[2]?.fullPath).toBe('/data/A');
  });
  it('matches Windows roots, shares and separator variants', () => {
    expect(normalizeLauncherPathKey('C:/Data/A/')).toBe(normalizeLauncherPathKey('c:\\data\\a'));
    expect(normalizeLauncherPathKey('\\\\srv\\Data\\A\\')).toBe(
      normalizeLauncherPathKey('\\\\SRV\\data\\a'),
    );
    expect(normalizeLauncherPathKey('C:')).toBe(normalizeLauncherPathKey('c:\\'));
  });
  it('coalesces repeated Windows visits and retains corrected spelling', () => {
    const history = new FileNavigationHistory();
    history.push('c:\\users\\example');
    history.push('C:\\Users\\Example');
    expect(history.canBack).toBe(false);
    expect(history.current?.path).toBe('C:\\Users\\Example');
  });
  it('preserves case-distinct visits across dock restoration', () => {
    const history = new FileNavigationHistory();
    history.push('/dir/A');
    history.push('/dir/a');
    const restored = new FileNavigationHistory();
    restored.restore(history.snapshot());
    expect(restored.backPath).toBe('/dir/A');
    restored.back();
    expect(restored.forwardPath).toBe('/dir/a');
    restored.push('/other');
    expect(restored.canForward).toBe(false);
  });
  it('renders OS-specific breadcrumb separators for Windows, UNC, and POSIX paths', () => {
    const winHtml = buildBreadcrumbsHtml('Q:\\repos\\AgentHarness');
    expect(winHtml).toContain('<span class="sl-crumb-sep" aria-hidden="true">\\</span>');
    expect(winHtml).not.toContain('›');

    const uncHtml = buildBreadcrumbsHtml('\\\\srv\\share\\dir');
    expect(uncHtml).toContain('<span class="sl-crumb-sep" aria-hidden="true">\\</span>');

    const posixHtml = buildBreadcrumbsHtml('/foo/bar');
    const posixSeps = posixHtml.match(/<span class="sl-crumb-sep" aria-hidden="true">\/<\/span>/g);
    expect(posixSeps).toHaveLength(1);
    expect(posixHtml).not.toContain('›');
  });
});
