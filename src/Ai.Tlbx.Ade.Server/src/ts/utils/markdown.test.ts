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

describe('renderMarkdown ordered list numbering', () => {
  it('preserves ordered-list start numbers across intervening paragraphs and nested bullet lists', () => {
    const input = [
      '1. **First item:**',
      'Continuation paragraph.',
      '',
      '2. **Second item:**',
      '   - Nested bullet A',
      '   - Nested bullet B',
      '',
      '3. **Third item:**',
      'Another continuation.',
      '',
      '4. **Fourth item:**',
      '',
      '5. **Fifth item:**',
      '',
      '6. **Sixth item:**',
    ].join('\n');

    const html = renderMarkdown(input);

    expect(html).toContain('<ol><li><strong>First item:</strong></li></ol>');
    expect(html).toContain('<ol start="2" style="--ol-start:1"><li><strong>Second item:</strong>');
    expect(html).toContain('<ol start="3" style="--ol-start:2"><li><strong>Third item:</strong></li></ol>');
    expect(html).toContain('<ol start="4" style="--ol-start:3"><li><strong>Fourth item:</strong></li></ol>');
    expect(html).toContain('<ol start="5" style="--ol-start:4"><li><strong>Fifth item:</strong></li></ol>');
    expect(html).toContain('<ol start="6" style="--ol-start:5"><li><strong>Sixth item:</strong></li></ol>');
  });

  it('wraps fenced code blocks with default word wrap and a subtle hover gear toggle', () => {
    const html = renderMarkdown('```text\nThis is a very long email draft line without manual breaks.\n```');

    expect(html).toContain('<div class="agent-markdown-codeblock" data-code-wrap="on">');
    expect(html).toContain('class="agent-markdown-codeblock-gear"');
    expect(html).toContain('data-action="toggle-code-wrap"');
    expect(html).toContain('aria-pressed="true"');
    expect(html).toContain('<pre class="agent-markdown-pre"><code data-language="text">');
  });
});
