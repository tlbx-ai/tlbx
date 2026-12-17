import type { GitDiffFileView, GitDiffLine } from './types';
import { escapeHtml } from '../../utils';
import { t } from '../i18n';

export interface GitDiffOptions {
  sideBySide?: boolean;
  staged?: boolean;
  historical?: boolean;
  hideFileHeader?: boolean;
}

function renderNewFileMetadata(file: GitDiffFileView): string {
  if (!file.isNewFile) return '';
  const size = file.sizeBytes == null ? '' : `${new Intl.NumberFormat().format(file.sizeBytes)} B`;
  const detail = [size, file.mimeType, file.encoding].filter(Boolean).join(' · ');
  return `<div class="git-new-file-metadata">
    <p>${t('git.newFileHint')}</p>
    ${detail ? `<p>${escapeHtml(detail)}</p>` : ''}
  </div>`;
}

export function renderPatchFile(file: GitDiffFileView, options: GitDiffOptions = {}): string {
  const body = file.isBinary
    ? `<div class="git-patch-empty">${t(file.isNewFile ? 'git.newFileBinary' : 'git.binaryChanged')}</div>`
    : file.hunks.length === 0
      ? `<div class="git-patch-empty">${t(file.isNewFile ? 'git.newFileEmpty' : 'git.noPatch')}</div>`
      : file.hunks
          .map((hunk) => {
            const lines = options.sideBySide
              ? renderSideRows(hunk.lines)
              : hunk.lines.map((line) => renderDiffLine(line)).join('');
            const lastLine = hunk.lines.reduce(
              (maximum, line) => Math.max(maximum, line.oldLine ?? 0, line.newLine ?? 0),
              0,
            );
            const gutterWidth = Math.max(3, String(lastLine).length + 1);
            return `<section class="git-diff-hunk-block" style="--git-diff-number-width:${gutterWidth}ch">
          <div class="git-diff-hunk-header"><span>${escapeHtml(hunk.header)}</span></div>
          ${renderSideLabels(options)}
          <pre class="git-diff-lines" tabindex="0" role="region" aria-label="${escapeHtml(`${t('git.diffHunk')}: ${file.path} ${hunk.header}`)}"><code class="git-diff-table${options.sideBySide ? ' git-diff-table-side' : ''}">${lines}</code></pre>
        </section>`;
          })
          .join('');

  const truncatedHtml = file.isTruncated
    ? `<div class="git-panel-hint">${t(file.isNewFile ? 'git.newFileTruncated' : 'git.patchTruncated')}</div>`
    : '';

  return `<section class="git-inspector-patch">
    ${renderPatchHeader(file, options)}
    ${renderNewFileMetadata(file)}
    ${body}
    ${truncatedHtml}
  </section>`;
}

function renderDiffLine(line: GitDiffLine, side?: 'old' | 'new'): string {
  const changeLine = line.kind === 'add' || line.kind === 'del' || line.kind === 'context';
  const code = renderCode(line, changeLine);
  const content = changeLine
    ? `${renderNumbers(line, side)}<span class="git-diff-sign">${escapeHtml(line.text.slice(0, 1))}</span><span class="git-diff-code">${code}</span>`
    : `<span class="git-diff-code">${code}</span>`;
  return `<span class="git-diff-line git-diff-line-${escapeHtml(line.kind)}${side ? ' git-diff-cell' : ''}">${content}</span>`;
}

function renderCode(line: GitDiffLine, changeLine: boolean): string {
  return line.segments?.length
    ? line.segments
        .map(
          (segment) =>
            `<span${segment.changed ? ' class="git-diff-word-change"' : ''}>${escapeHtml(segment.text)}</span>`,
        )
        .join('')
    : escapeHtml(changeLine ? line.text.slice(1) : line.text);
}

function renderNumbers(line: GitDiffLine, side?: 'old' | 'new'): string {
  return `${side === 'new' ? '' : `<span class="git-diff-number git-diff-number-old" aria-hidden="true">${line.oldLine ?? ''}</span>`}${side === 'old' ? '' : `<span class="git-diff-number git-diff-number-new" aria-hidden="true">${line.newLine ?? ''}</span>`}`;
}

function renderSideLabels(options: GitDiffOptions): string {
  if (!options.sideBySide) return '';
  const old = options.historical
    ? 'git.previousVersion'
    : options.staged
      ? 'git.headVersion'
      : 'git.indexVersion';
  const current = options.historical
    ? 'git.currentVersion'
    : options.staged
      ? 'git.indexVersion'
      : 'git.workingVersion';
  return `<div class="git-diff-sides-header"><span>${t(old)}</span><span>${t(current)}</span></div>`;
}

function renderSideRows(lines: GitDiffLine[]): string {
  const rows = new Map<
    number,
    {
      old?: GitDiffLine;
      current?: GitDiffLine;
      meta?: GitDiffLine;
    }
  >();
  for (const [index, line] of lines.entries()) {
    const position = line.visualRow ?? index;
    const row = rows.get(position) ?? {};
    if (line.kind === 'del' || line.kind === 'context') row.old = line;
    if (line.kind === 'add' || line.kind === 'context') row.current = line;
    if (line.kind === 'meta') row.meta = line;
    rows.set(position, row);
  }
  return [...rows.values()]
    .map((row) => {
      if (row.meta)
        return `<span class="git-diff-pair git-diff-pair-meta">${renderDiffLine(row.meta)}</span>`;
      const old = !row.old
        ? '<span class="git-diff-cell-empty" aria-hidden="true"></span>'
        : renderDiffLine(row.old, 'old');
      const current = !row.current
        ? '<span class="git-diff-cell-empty" aria-hidden="true"></span>'
        : renderDiffLine(row.current, 'new');
      return `<span class="git-diff-pair">${old}${current}</span>`;
    })
    .join('');
}

function renderPatchHeader(file: GitDiffFileView, options: GitDiffOptions): string {
  if (options.hideFileHeader) return '';
  const subtitle = file.originalPath
    ? `<div class="git-inspector-subtitle">${t('git.renamedFrom')}: ${escapeHtml(file.originalPath)}</div>`
    : '';
  const stats =
    file.hasLineStats === false || file.isBinary
      ? ''
      : `<div class="git-file-loc"><span class="git-loc-add">+${file.additions}</span> <span class="git-loc-del">-${file.deletions}</span></div>`;
  return `<div class="git-inspector-file-header"><div><div class="git-inspector-file-title">${escapeHtml(file.path)}</div>${subtitle}</div>${stats}</div>`;
}
