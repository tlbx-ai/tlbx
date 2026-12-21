import { describe, expect, it } from 'vitest';
import { normalizeUrl } from './webPanelUtils';

describe('normalizeUrl', () => {
  it('converts Windows local file paths (with spaces and optional quotes) to file:/// URLs', () => {
    expect(
      normalizeUrl('C:\\Users\\johan\\Downloads\\Ein Fenster nach Bethlehem - Regiebuch.html'),
    ).toBe('file:///C:/Users/johan/Downloads/Ein%20Fenster%20nach%20Bethlehem%20-%20Regiebuch.html');

    expect(
      normalizeUrl('"C:\\Users\\johan\\Downloads\\Ein Fenster nach Bethlehem - Regiebuch.html"'),
    ).toBe('file:///C:/Users/johan/Downloads/Ein%20Fenster%20nach%20Bethlehem%20-%20Regiebuch.html');
  });

  it('preserves encoded file:/// URLs and normalizes raw spaces/backslashes', () => {
    expect(
      normalizeUrl(
        'file:///C:/Users/johan/Downloads/Ein%20Fenster%20nach%20Bethlehem%20-%20Regiebuch.html',
      ),
    ).toBe('file:///C:/Users/johan/Downloads/Ein%20Fenster%20nach%20Bethlehem%20-%20Regiebuch.html');

    expect(
      normalizeUrl('file:///C:\\Users\\johan\\Downloads\\Ein Fenster nach Bethlehem.html'),
    ).toBe('file:///C:/Users/johan/Downloads/Ein%20Fenster%20nach%20Bethlehem.html');
  });

  it('converts Unix absolute file paths to file:/// URLs', () => {
    expect(normalizeUrl('/Users/johan/Downloads/my report.html')).toBe(
      'file:///Users/johan/Downloads/my%20report.html',
    );
  });

  it('preserves standard localhost and remote URL normalization', () => {
    expect(normalizeUrl('localhost:3000/app')).toBe('http://localhost:3000/app');
    expect(normalizeUrl('example.com/docs')).toBe('https://example.com/docs');
    expect(normalizeUrl('https://lnk.tlbx.ai')).toBe('https://lnk.tlbx.ai');
  });
});
