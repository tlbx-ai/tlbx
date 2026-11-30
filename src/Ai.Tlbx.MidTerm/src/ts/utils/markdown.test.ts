import { describe, expect, it } from 'vitest';
import { renderMarkdown } from './markdown';

describe('renderMarkdown blockquotes (#615)', () => {
  it('renders multi-paragraph blockquotes with bare > lines as a single blockquote and preserves hard line breaks', () => {
    const input = [
      '> First paragraph inside a blockquote.',
      '>',
      '> Second paragraph inside the same blockquote.',
      '>',
      '> Closing line 1  ',
      '> Closing line 2',
    ].join('\n');

    const html = renderMarkdown(input);

    expect(html.match(/<blockquote>/g)?.length).toBe(1);
    expect(html.match(/<\/blockquote>/g)?.length).toBe(1);
    expect(html).not.toContain('&gt;');
    expect(html).toContain('<p>First paragraph inside a blockquote.</p>');
    expect(html).toContain('<p>Second paragraph inside the same blockquote.</p>');
    expect(html).toContain('<p>Closing line 1<br>Closing line 2</p>');
  });

  it('supports nested blockquotes and inline formatting inside quotes', () => {
    const input = ['> Outer **bold**', '>', '> > Nested quote'].join('\n');
    const html = renderMarkdown(input);

    expect(html.match(/<blockquote>/g)?.length).toBe(2);
    expect(html).toContain('<strong>bold</strong>');
    expect(html).toContain('<blockquote><p>Nested quote</p></blockquote>');
  });
});
