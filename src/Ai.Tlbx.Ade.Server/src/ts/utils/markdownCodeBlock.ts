const CODE_WRAP_GEAR_SVG =
  '<svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true"><path fill="currentColor" d="M6.8 1.5h2.4l.4 1.6c.4.1.8.3 1.1.5l1.5-.8 1.7 1.7-.8 1.5c.2.3.4.7.5 1.1l1.6.4v2.4l-1.6.4c-.1.4-.3.8-.5 1.1l.8 1.5-1.7 1.7-1.5-.8c-.3.2-.7.4-1.1.5l-.4 1.6H6.8l-.4-1.6c-.4-.1-.8-.3-1.1-.5l-1.5.8-1.7-1.7.8-1.5c-.2-.3-.4-.7-.5-1.1L.8 9.2V6.8l1.6-.4c.1-.4.3-.8.5-1.1l-.8-1.5 1.7-1.7 1.5.8c.3-.2.7-.4 1.1-.5l.4-1.6ZM8 5.5a2.5 2.5 0 1 0 0 5 2.5 2.5 0 0 0 0-5Z"/></svg>';

export function renderMarkdownCodeBlock(escapedCode: string, languageAttr: string): string {
  return `<div class="agent-markdown-codeblock" data-code-wrap="on"><button type="button" class="agent-markdown-codeblock-gear" data-action="toggle-code-wrap" aria-label="Word wrap" aria-pressed="true" title="Word wrap: on">${CODE_WRAP_GEAR_SVG}</button><pre class="agent-markdown-pre"><code${languageAttr}>${escapedCode}</code></pre></div>`;
}

const boundMarkdownCodeRoots = new WeakSet<Document | HTMLElement>();

export function bindMarkdownCodeBlockControls(root: Document | HTMLElement): void {
  if (boundMarkdownCodeRoots.has(root)) {
    return;
  }
  boundMarkdownCodeRoots.add(root);
  root.addEventListener('click', (event: Event) => {
    const target = event.target;
    if (!(target instanceof Element)) {
      return;
    }
    const button = target.closest<HTMLButtonElement>(
      'button.agent-markdown-codeblock-gear[data-action="toggle-code-wrap"]',
    );
    if (!button) {
      return;
    }
    const block = button.closest<HTMLElement>('.agent-markdown-codeblock');
    if (!block) {
      return;
    }
    const nextWrapped = block.dataset.codeWrap === 'off';
    block.dataset.codeWrap = nextWrapped ? 'on' : 'off';
    button.setAttribute('aria-pressed', nextWrapped ? 'true' : 'false');
    button.title = nextWrapped ? 'Word wrap: on' : 'Word wrap: off';
  });
}
