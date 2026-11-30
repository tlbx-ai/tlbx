import MarkdownIt from 'markdown-it';
import { renderMarkdownLists } from './markdownLists';

export interface MarkdownRenderOptions {
  preserveRawWindowsPaths?: boolean;
  paginateTables?: boolean;
}

// Reuse the composer's installed delimiter parser for balanced, nested marks.
// All other inline rules stay disabled; HTML/link/image safety remains below.
const emphasisParser = new MarkdownIt('zero', { html: false }).enable('emphasis');
const hardBreakParser = new MarkdownIt('zero', { html: false });
hardBreakParser.inline.ruler.before('text', 'tlbx_hard_break', (state, silent) => {
  if (state.src[state.pos] !== '\\' || state.src[state.pos + 1] !== '\n') return false;
  if (!silent) state.push('hardbreak', 'br', 0);
  state.pos += 2;
  return true;
});

function escapeMarkdownHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

type MarkdownStructuredTableSource = 'markdown' | 'csv';

function isSafeMarkdownHref(url: string): boolean {
  return /^(https?:\/\/|mailto:)/i.test(url);
}

function isSafeMarkdownImageSrc(url: string): boolean {
  return /^(https?:\/\/|\/)/i.test(url);
}

function formatMarkdownImages(escapedText: string): string {
  return escapedText.replace(
    /!\[([^\]]*)\]\(([^)]+)\)/g,
    (_match, altText: string, url: string) => {
      const trimmedUrl = url.trim();
      if (!isSafeMarkdownImageSrc(trimmedUrl)) {
        return altText || '';
      }

      const caption = altText.trim();
      return `<figure class="agent-markdown-figure"><img class="agent-markdown-image" src="${trimmedUrl}" alt="${caption}" loading="lazy" decoding="async"${caption ? '' : ' aria-hidden="true"'}>${caption ? `<figcaption class="agent-markdown-figcaption">${caption}</figcaption>` : ''}</figure>`;
    },
  );
}

function formatMarkdownLinks(escapedText: string): string {
  return escapedText.replace(/\[([^\]]+)\]\(([^)]+)\)/g, (_match, text: string, url: string) => {
    const trimmedUrl = url.trim();
    if (!isSafeMarkdownHref(trimmedUrl)) {
      return text;
    }

    return `<a href="${trimmedUrl}" target="_blank" rel="noopener noreferrer">${text}</a>`;
  });
}

function formatMarkdownEmphasis(text: string): string {
  return emphasisParser
    .parseInline(text, {})
    .flatMap((token) => token.children ?? [])
    .map((token) => {
      switch (token.type) {
        case 'strong_open':
          return '<strong>';
        case 'strong_close':
          return '</strong>';
        case 'em_open':
          return '<em>';
        case 'em_close':
          return '</em>';
        default:
          return token.content; // Already HTML-escaped or generated safe markup.
      }
    })
    .join('');
}

function markdownEscapeAt(text: string, index: number): string | null {
  if (text[index] !== '\\') return null;
  const entity = ['&gt;', '&lt;', '&quot;', '&#39;', '&amp;'].find((value) =>
    text.startsWith(value, index + 1),
  );
  if (entity) return entity;
  const char = text[index + 1];
  return char && '\\`*{}[]()#+-.!_|>~'.includes(char) ? char : null;
}

function markdownBacktickPositions(line: string): Map<number, number[]> {
  const positions = new Map<number, number[]>();
  for (let index = 0; index < line.length;) {
    if (line[index] !== '`') {
      index += 1;
      continue;
    }
    const start = index;
    while (line[index] === '`') index += 1;
    const length = index - start;
    const starts = positions.get(length) ?? [];
    starts.push(start);
    positions.set(length, starts);
  }
  return positions;
}

function rawWindowsPathEnd(line: string, index: number): number | null {
  if (
    !/[a-z]/i.test(line[index] ?? '') ||
    line[index + 1] !== ':' ||
    line[index + 2] !== '\\' ||
    line[index + 3] === '\\' ||
    (index > 0 && /\w/.test(line[index - 1] ?? ''))
  )
    return null;
  let end = index + 3;
  while (end < line.length && !/[\s<>:"|?*]/.test(line[end] ?? '')) end += 1;
  return end > index + 3 ? end : null;
}

function markdownLiteralAt(
  line: string,
  index: number,
  options: MarkdownRenderOptions,
): { text: string; end: number } | null {
  const pathEnd = options.preserveRawWindowsPaths ? rawWindowsPathEnd(line, index) : null;
  if (pathEnd !== null) return { text: line.slice(index, pathEnd), end: pathEnd };
  const escaped = markdownEscapeAt(line, index);
  return escaped === null ? null : { text: escaped, end: index + escaped.length + 1 };
}

function renderMarkdownCodeSpan(code: string): string {
  const padded = code.startsWith(' ') && code.endsWith(' ') && code.trim().length > 0;
  return `<code>${padded ? code.slice(1, -1) : code}</code>`;
}

function protectMarkdownInlineLine(
  line: string,
  preserve: (literal: string) => string,
  options: MarkdownRenderOptions,
  preserveSource = false,
): string {
  // Index every full run, including escaped ones: backslashes are literal inside
  // code. Each length's cursor only advances, so unmatched openers never rescan
  // the suffix. Both indexing and matching are linear in the input length.
  const positions = markdownBacktickPositions(line);
  const cursors = new Map<number, number>();
  const output: string[] = [];
  for (let index = 0; index < line.length;) {
    const literal = markdownLiteralAt(line, index, options);
    if (literal !== null) {
      output.push(preserve(preserveSource ? line.slice(index, literal.end) : literal.text));
      index = literal.end;
      continue;
    }
    if (line[index] !== '`') {
      output.push(line[index] ?? '');
      index += 1;
      continue;
    }
    let end = index;
    while (line[end] === '`') end += 1;
    const length = end - index;
    const starts = positions.get(length) ?? [];
    let cursor = cursors.get(length) ?? 0;
    while (cursor < starts.length && (starts[cursor] ?? 0) <= index) cursor += 1;
    cursors.set(length, cursor);
    const close = starts[cursor];
    if (close === undefined) {
      output.push(line.slice(index, end));
      index = end;
      continue;
    }
    output.push(
      preserve(
        preserveSource
          ? line.slice(index, close + length)
          : renderMarkdownCodeSpan(line.slice(end, close)),
      ),
    );
    index = close + length;
  }
  return output.join('');
}

function formatMarkdownHardBreaks(text: string, options: MarkdownRenderOptions): string {
  if (!text.includes('\\\n')) return text;
  const literals: string[] = [];
  let prefix = '\uE000tlbx-break:';
  while (text.includes(prefix)) prefix += ':';
  const protectedText = text
    .split('\n')
    .map((line) =>
      protectMarkdownInlineLine(
        line,
        (literal) => {
          literals.push(literal);
          return `${prefix}${literals.length - 1}\uE001`;
        },
        options,
        true,
      ),
    )
    .join('\n');
  const html = hardBreakParser
    .parseInline(protectedText, {})
    .flatMap((token) => token.children ?? [])
    .map((token) => (token.type === 'hardbreak' ? '<br>' : token.content))
    .join('');
  return html.replace(
    new RegExp(`${prefix}(\\d+)\uE001`, 'g'),
    (_match, index: string) => literals[Number(index)] ?? '',
  );
}

/** Input is already HTML-escaped. Literal escapes and code never become markup. */
function formatMarkdownInline(
  text: string,
  options: MarkdownRenderOptions = {},
  tableCell = false,
): string {
  if (!/[\\`*_[\]!<>&]/.test(text)) return text;
  const literals: string[] = [];
  let prefix = '\uE000tlbx-inline:';
  while (text.includes(prefix)) prefix += ':';
  let html = text
    .split('\n')
    .map((line) =>
      protectMarkdownInlineLine(
        line,
        (literal) => {
          literals.push(literal);
          // An escaped underscore is still a word character. A nonword token
          // boundary would turn the remaining underscores of \__init_\_ into
          // emphasis. Other escaped punctuation must retain its nonword boundary.
          return literal === '_'
            ? `X${prefix}word:${literals.length - 1}\uE001X`
            : `${prefix}${literals.length - 1}\uE001`;
        },
        options,
      ),
    )
    .join('\n');
  // Code and escaped literal tags are already protected. Only this exact safe
  // table-cell tag becomes markup; attributes and all other HTML stay escaped.
  if (tableCell) html = html.replace(/&lt;br[ \t]*\/?&gt;/gi, '<br>');
  html = formatMarkdownEmphasis(html);
  html = formatMarkdownLinks(formatMarkdownImages(html));
  return html.replace(
    new RegExp(`X${prefix}word:(\\d+)\uE001X|${prefix}(\\d+)\uE001`, 'g'),
    (_match, wordIndex: string | undefined, index: string | undefined) =>
      literals[Number(wordIndex ?? index)] ?? '',
  );
}

function isMarkdownTableSeparator(line: string): boolean {
  const cells = splitMarkdownTableRow(line);
  return line.includes('|') && cells.length > 0 && cells.every((cell) => /^:?-{3,}:?$/.test(cell));
}

function isMarkdownTableRow(line: string): boolean {
  const trimmed = line.trim();
  return trimmed.includes('|') && trimmed !== '|';
}

function splitMarkdownTableRow(line: string): string[] {
  const source = line.trim();
  const cells: string[] = [];
  let cell = '';
  let trailingDelimiter = false;
  for (let index = 0; index < source.length; index += 1) {
    const char = source[index] ?? '';
    trailingDelimiter = false;
    // GFM table escaping removes exactly the backslash immediately before a
    // pipe, including inside code spans. Other backslashes belong to the cell.
    if (char === '\\' && source[index + 1] === '|') {
      cell += '|';
      index += 1;
    } else if (char === '|') {
      cells.push(cell.trim());
      cell = '';
      trailingDelimiter = true;
    } else cell += char;
  }
  cells.push(cell.trim());
  if (source.startsWith('|')) cells.shift();
  if (trailingDelimiter) cells.pop();
  return cells;
}

function countUnquotedDelimitedSeparators(line: string, delimiter: string): number {
  let count = 0;
  let inQuotes = false;

  for (let index = 0; index < line.length; index += 1) {
    const value = line[index];
    if (value === '"') {
      if (inQuotes && line[index + 1] === '"') {
        index += 1;
        continue;
      }

      inQuotes = !inQuotes;
      continue;
    }

    if (!inQuotes && value === delimiter) {
      count += 1;
    }
  }

  return count;
}

function finalizeDelimitedMarkdownRow(row: string[]): string[] {
  return row.map((cell) => cell.trim());
}

function parseDelimitedMarkdownRows(source: string, delimiter: string): string[][] | null {
  const normalized = source.replace(/\r\n/g, '\n').replace(/\r/g, '\n');
  const rows: string[][] = [];
  let row: string[] = [];
  let cell = '';
  let inQuotes = false;

  for (let index = 0; index < normalized.length; index += 1) {
    const value = normalized[index] ?? '';
    if (inQuotes) {
      if (value === '"') {
        if (normalized[index + 1] === '"') {
          cell += '"';
          index += 1;
        } else {
          inQuotes = false;
        }
      } else {
        cell += value;
      }
      continue;
    }

    if (value === '"') {
      inQuotes = true;
      continue;
    }

    if (value === delimiter) {
      row.push(cell);
      cell = '';
      continue;
    }

    if (value === '\n') {
      row.push(cell);
      rows.push(finalizeDelimitedMarkdownRow(row));
      row = [];
      cell = '';
      continue;
    }

    cell += value;
  }

  if (inQuotes) {
    return null;
  }

  row.push(cell);
  rows.push(finalizeDelimitedMarkdownRow(row));

  while (rows.length > 0 && rows[rows.length - 1]?.every((value) => value.length === 0)) {
    rows.pop();
  }

  return rows.filter((candidate) => candidate.some((value) => value.length > 0));
}

function detectDelimitedMarkdownRows(source: string): string[][] | null {
  const normalized = source.replace(/\r\n/g, '\n').replace(/\r/g, '\n');
  const sampleLine =
    normalized
      .split('\n')
      .map((line) => line.trim())
      .find((line) => line.length > 0) ?? '';
  const delimiterCandidates = [',', ';', '\t'] as const;
  const rankedCandidates = [...delimiterCandidates].sort(
    (left, right) =>
      countUnquotedDelimitedSeparators(sampleLine, right) -
      countUnquotedDelimitedSeparators(sampleLine, left),
  );

  let bestRows: string[][] | null = null;
  let bestScore = -1;

  for (const delimiter of rankedCandidates) {
    const parsed = parseDelimitedMarkdownRows(normalized, delimiter);
    if (!parsed || parsed.length < 2) {
      continue;
    }

    const headerWidth = parsed[0]?.length ?? 0;
    if (headerWidth === 0) {
      continue;
    }

    const widthPenalty = parsed.reduce((sum, row) => sum + Math.abs(row.length - headerWidth), 0);
    const score = headerWidth * 100 + parsed.length * 10 - widthPenalty;
    if (score > bestScore) {
      bestRows = parsed;
      bestScore = score;
    }
  }

  return bestRows;
}

function normalizeStructuredTableRows(rows: readonly string[][]): {
  headers: string[];
  rows: string[][];
  alignments: Array<'left' | 'center' | 'right' | ''>;
} {
  const headerCells = rows[0] ?? [];
  const bodyRows = rows.slice(1);
  const columnCount = Math.max(headerCells.length, ...bodyRows.map((row) => row.length), 0);
  const headers = Array.from(
    { length: columnCount },
    (_, cellIndex) => headerCells[cellIndex] ?? '',
  );
  const normalizedRows = bodyRows.map((row) =>
    Array.from({ length: columnCount }, (_, cellIndex) => row[cellIndex] ?? ''),
  );

  return {
    headers,
    rows: normalizedRows,
    alignments: Array.from({ length: columnCount }, () => ''),
  };
}

function parseMarkdownTableAlignments(line: string): Array<'left' | 'center' | 'right' | ''> {
  return splitMarkdownTableRow(line).map((cell) => {
    const trimmed = cell.trim();
    const left = trimmed.startsWith(':');
    const right = trimmed.endsWith(':');
    if (left && right) {
      return 'center';
    }
    if (right) {
      return 'right';
    }
    if (left) {
      return 'left';
    }
    return '';
  });
}

type MarkdownTableColumnKind = 'key' | 'numeric' | 'notes' | 'text';

function normalizeMarkdownTableHeader(cell: string): string {
  return cell.trim().toLowerCase().replace(/\s+/g, ' ');
}

function looksNumericMarkdownTableCell(cell: string): boolean {
  const trimmed = cell.trim();
  if (!trimmed) {
    return true;
  }

  return /^[<>~]?[+-]?\d[\d.,]*(?:\s?(?:ms|s|%|x|kb|mb|gb|tb|bps|ops|q|px))?$/i.test(trimmed);
}

function parseMarkdownTableNumericValue(cell: string): number | null {
  const trimmed = cell.trim();
  if (!trimmed) {
    return 0;
  }

  const match = trimmed.match(/[+-]?\d[\d.,]*/);
  if (!match) {
    return null;
  }

  let numeric = match[0];
  if (numeric.includes(',') && !numeric.includes('.')) {
    const parts = numeric.split(',');
    numeric =
      parts.length === 2 && parts[1]?.length && parts[1].length <= 2
        ? `${parts[0]}.${parts[1]}`
        : parts.join('');
  } else {
    numeric = numeric.replace(/,/g, '');
  }

  const value = Number.parseFloat(numeric);
  return Number.isFinite(value) ? value : null;
}

function inferMarkdownTableColumnKinds(
  headers: readonly string[],
  rows: readonly string[][],
  alignments: ReadonlyArray<'left' | 'center' | 'right' | ''>,
): MarkdownTableColumnKind[] {
  return headers.map((header, index) => {
    const normalizedHeader = normalizeMarkdownTableHeader(header);
    const cells = rows.map((row) => row[index] ?? '').filter((cell) => cell.trim().length > 0);
    const numericLike = cells.length > 0 && cells.every(looksNumericMarkdownTableCell);

    if (
      /^(notes?|details?|summary|reason|risk|benefit|description|output|message|comment|hinweis|hinweise|beschreibung|befund|verbesserung|kommentar|bemerkung|zusammenfassung)s?$/.test(
        normalizedHeader,
      )
    ) {
      return 'notes';
    }

    if (
      alignments[index] === 'right' ||
      numericLike ||
      /(?:p\d+|tokens?|scrollback|queue|cpu|paint|attach|target|regressed|score|count|size|latency|burst)/.test(
        normalizedHeader,
      )
    ) {
      return 'numeric';
    }

    if (
      /^(lane|metric|surface|render mode|step|item|session|worker|thread)$/.test(normalizedHeader)
    ) {
      return 'key';
    }

    return 'text';
  });
}

function shortMarkdownTableHeaderLabel(header: string, kind: MarkdownTableColumnKind): string {
  const normalizedHeader = normalizeMarkdownTableHeader(header);
  const explicit = new Map<string, string>([
    ['last token burst', 'Burst'],
    ['scrollback', 'Scroll'],
    ['cpu peak', 'CPU'],
    ['first paint', 'Paint'],
    ['attach p95', 'Attach'],
    ['last good build', 'Baseline'],
    ['regressed by', 'Delta'],
    ['render mode', 'Mode'],
  ]);

  const mapped = explicit.get(normalizedHeader);
  if (mapped) {
    return mapped;
  }

  if (kind === 'notes') {
    return 'Notes';
  }

  if (kind === 'numeric' && normalizedHeader.length > 10) {
    return header
      .split(/\s+/)
      .map((part) => part[0] ?? '')
      .join('')
      .toUpperCase();
  }

  const compact = header.trim();
  return compact.length <= 10 ? compact : (compact.split(/\s+/)[0] ?? compact);
}

function renderMarkdownTableHeaderContent(
  header: string,
  kind: MarkdownTableColumnKind,
  dense: boolean,
): string {
  if (!dense) {
    return header;
  }

  const shortLabel = shortMarkdownTableHeaderLabel(header, kind);
  return `<span class="agent-markdown-th-short">${shortLabel}</span>`;
}

function renderStructuredMarkdownTable(args: {
  headers: readonly string[];
  rows: readonly string[][];
  alignments: ReadonlyArray<'left' | 'center' | 'right' | ''>;
  source: MarkdownStructuredTableSource;
  options?: MarkdownRenderOptions;
}): string {
  const { headers, rows, alignments, source } = args;
  const columnKinds = inferMarkdownTableColumnKinds(headers, rows, alignments);
  const isDense = headers.length >= 7;
  const denseAttr = isDense ? ' data-table-density="dense"' : '';
  const sourceAttr = source === 'csv' ? ' data-table-source="csv"' : '';
  const pageSize = Math.max(1, Math.min(50, Math.floor(300 / Math.max(1, headers.length))));
  const paged =
    args.options?.paginateTables === true &&
    (rows.length > 100 || rows.length * headers.length > 600);
  const dataAttr = paged
    ? ` data-table-rows="${escapeMarkdownHtml(
        JSON.stringify({
          rows,
          alignments,
          source,
          pageSize,
          options: args.options,
        }),
      )}"`
    : '';
  const visibleRows = paged ? rows.slice(0, pageSize) : rows;
  const formatCell = (cell: string): string =>
    source === 'markdown' ? formatMarkdownInline(cell, args.options, true) : cell;

  return `<div class="agent-markdown-table-wrap"><table class="agent-markdown-table"${denseAttr}${sourceAttr}${dataAttr}><thead><tr>${headers
    .map((cell, cellIndex) => {
      const alignment = alignments[cellIndex] || '';
      const alignAttr = alignment ? ` data-align="${alignment}"` : '';
      const kindAttr = ` data-col-kind="${columnKinds[cellIndex] ?? 'text'}"`;
      return `<th${alignAttr}${kindAttr} title="${cell}" aria-label="${cell}">${renderMarkdownTableHeaderContent(
        formatCell(cell),
        columnKinds[cellIndex] ?? 'text',
        isDense,
      )}</th>`;
    })
    .join('')}</tr></thead><tbody>${visibleRows
    .map(
      (row) =>
        `<tr>${row
          .map((cell, cellIndex) => {
            const alignment = alignments[cellIndex] || '';
            const alignAttr = alignment ? ` data-align="${alignment}"` : '';
            const kind = columnKinds[cellIndex] ?? 'text';
            const kindAttr = ` data-col-kind="${kind}"`;
            return `<td${alignAttr}${kindAttr}>${formatCell(cell)}</td>`;
          })
          .join('')}</tr>`,
    )
    .join('')}</tbody></table></div>`;
}

type MarkdownTableSortDirection = 'none' | 'ascending' | 'descending';

interface PagedMarkdownTable {
  rows: string[][];
  alignments: string[];
  source: MarkdownStructuredTableSource;
  pageSize: number;
  options?: MarkdownRenderOptions;
  page: number;
  rendered: boolean;
  indexes: number[];
  text?: string[][];
  first: HTMLButtonElement;
  last: HTMLButtonElement;
  previous: HTMLButtonElement;
  next: HTMLButtonElement;
  status: HTMLSpanElement;
  onRowsRendered: ((body: HTMLTableSectionElement) => void) | undefined;
}
const pagedMarkdownTables = new WeakMap<HTMLTableElement, PagedMarkdownTable>();

function renderPagedMarkdownTable(table: HTMLTableElement, model: PagedMarkdownTable): void {
  const body = table.tBodies.item(0);
  if (!body) return;
  model.page = Math.max(
    0,
    Math.min(model.page, Math.ceil(model.indexes.length / model.pageSize) - 1),
  );
  const start = model.page * model.pageSize;
  const replaceRows = model.rendered;
  model.rendered = true;
  // The first page is already formatted, enriched and wired in the initial markup.
  if (replaceRows)
    body.innerHTML = model.indexes
      .slice(start, start + model.pageSize)
      .map(
        (index) =>
          `<tr data-markdown-table-original-index="${index}">${(model.rows[index] ?? [])
            .map((cell, column) => {
              const alignment = model.alignments[column] ?? '';
              const kind = table.tHead?.rows.item(0)?.cells.item(column)?.dataset.colKind ?? 'text';
              const html =
                model.source === 'markdown'
                  ? formatMarkdownInline(cell, model.options, true)
                  : cell;
              return `<td data-align="${alignment}" data-col-kind="${kind}">${html}</td>`;
            })
            .join('')}</tr>`,
      )
      .join('');
  model.first.disabled = start === 0;
  model.last.disabled = start + model.pageSize >= model.indexes.length;
  model.previous.disabled = start === 0;
  model.next.disabled = start + model.pageSize >= model.indexes.length;
  model.status.textContent = `${model.indexes.length ? start + 1 : 0}–${Math.min(start + model.pageSize, model.indexes.length)} / ${model.indexes.length}`;
  if (replaceRows) model.onRowsRendered?.(body);
}

function applyPagedMarkdownTableState(
  table: HTMLTableElement,
  model: PagedMarkdownTable,
  filters: readonly string[],
  sortColumn: number,
  direction: MarkdownTableSortDirection,
): void {
  model.page = 0;
  if (sortColumn >= 0 || filters.some(Boolean)) {
    // Parse cell text only on an explicit sort/filter, never while seeking history.
    model.text ??= model.rows.map((row) =>
      row.map((cell) => {
        const html =
          model.source === 'markdown' ? formatMarkdownInline(cell, model.options, true) : cell;
        return html
          .replace(/<[^>]*>/g, ' ')
          .replace(/&lt;/g, '<')
          .replace(/&gt;/g, '>')
          .replace(/&quot;/g, '"')
          .replace(/&#39;/g, "'")
          .replace(/&amp;/g, '&')
          .trim();
      }),
    );
  }
  model.indexes = model.rows
    .map((_, index) => index)
    .filter((index) =>
      filters.every(
        (query, column) =>
          !query || (model.text?.[index]?.[column] ?? '').toLocaleLowerCase().includes(query),
      ),
    );
  if (sortColumn >= 0 && direction !== 'none') {
    const kind =
      (table.tHead?.rows.item(0)?.cells.item(sortColumn)?.dataset.colKind as
        MarkdownTableColumnKind | undefined) ?? 'text';
    model.indexes.sort((left, right) => {
      const comparison = compareMarkdownTableCellValues(
        model.text?.[left]?.[sortColumn] ?? '',
        model.text?.[right]?.[sortColumn] ?? '',
        kind,
      );
      return comparison ? comparison * (direction === 'descending' ? -1 : 1) : left - right;
    });
  }
  renderPagedMarkdownTable(table, model);
}

function wirePagedMarkdownTable(
  table: HTMLTableElement,
  wrap: HTMLElement,
  labels: MarkdownTableUiLabels,
  onRowsRendered?: (body: HTMLTableSectionElement) => void,
): void {
  const data = table.dataset.tableRows;
  if (!data) return;
  const source = JSON.parse(data) as Pick<
    PagedMarkdownTable,
    'rows' | 'alignments' | 'source' | 'pageSize' | 'options'
  >;
  delete table.dataset.tableRows;
  const pager = document.createElement('div');
  pager.className = 'agent-markdown-table-pagination';
  const first = document.createElement('button');
  const last = document.createElement('button');
  const previous = document.createElement('button');
  const next = document.createElement('button');
  const status = document.createElement('span');
  first.type = last.type = previous.type = next.type = 'button';
  first.textContent = '«';
  last.textContent = '»';
  first.setAttribute('aria-label', labels.firstPage);
  last.setAttribute('aria-label', labels.lastPage);
  previous.textContent = '‹';
  next.textContent = '›';
  previous.setAttribute('aria-label', labels.previousPage);
  next.setAttribute('aria-label', labels.nextPage);
  status.setAttribute('aria-live', 'polite');
  const model: PagedMarkdownTable = {
    ...source,
    page: 0,
    rendered: false,
    indexes: [],
    first,
    last,
    previous,
    next,
    status,
    onRowsRendered,
  };
  pagedMarkdownTables.set(table, model);
  first.addEventListener('click', () => {
    model.page = 0;
    renderPagedMarkdownTable(table, model);
  });
  last.addEventListener('click', () => {
    model.page = Math.ceil(model.indexes.length / model.pageSize) - 1;
    renderPagedMarkdownTable(table, model);
  });
  previous.addEventListener('click', () => {
    model.page -= 1;
    renderPagedMarkdownTable(table, model);
  });
  next.addEventListener('click', () => {
    model.page += 1;
    renderPagedMarkdownTable(table, model);
  });
  pager.append(first, previous, status, next, last);
  wrap.appendChild(pager);
}

export type MarkdownTableUiLabels = {
  firstPage: string;
  lastPage: string;
  previousPage: string;
  nextPage: string;
  clearSort: (column: string) => string;
  filterByColumn: (column: string) => string;
  filterPlaceholder: string;
  sortAscending: (column: string) => string;
  sortDescending: (column: string) => string;
};

const defaultMarkdownTableUiLabels: MarkdownTableUiLabels = {
  firstPage: 'First table rows',
  lastPage: 'Last table rows',
  previousPage: 'Previous table rows',
  nextPage: 'Next table rows',
  clearSort: (column) => `Clear sorting for ${column}`,
  filterByColumn: (column) => `Filter ${column}`,
  filterPlaceholder: 'Filter',
  sortAscending: (column) => `Sort ${column} ascending`,
  sortDescending: (column) => `Sort ${column} descending`,
};

function compareMarkdownTableCellValues(
  left: string,
  right: string,
  kind: MarkdownTableColumnKind,
): number {
  if (
    kind === 'numeric' ||
    (looksNumericMarkdownTableCell(left) && looksNumericMarkdownTableCell(right))
  ) {
    const leftValue = parseMarkdownTableNumericValue(left);
    const rightValue = parseMarkdownTableNumericValue(right);
    if (leftValue !== null && rightValue !== null && leftValue !== rightValue) {
      return leftValue - rightValue;
    }
  }

  return left.localeCompare(right, undefined, {
    numeric: true,
    sensitivity: 'base',
  });
}

function getMarkdownTableCellText(row: HTMLTableRowElement, columnIndex: number): string {
  const cell = row.cells.item(columnIndex);
  return cell ? cell.textContent.trim() : '';
}

function updateMarkdownTableSortButtonState(
  header: HTMLTableCellElement,
  button: HTMLButtonElement | null,
  labels: MarkdownTableUiLabels,
): void {
  const column =
    (header.getAttribute('aria-label') ?? '').trim() || header.textContent.trim() || 'Column';
  const direction =
    (header.dataset.sortDirection as MarkdownTableSortDirection | undefined) ?? 'none';
  const indicator = button?.querySelector<HTMLElement>('.agent-markdown-table-sort-indicator');

  header.setAttribute(
    'aria-sort',
    direction === 'ascending' ? 'ascending' : direction === 'descending' ? 'descending' : 'none',
  );

  if (button) {
    if (direction === 'ascending') {
      button.title = labels.sortDescending(column);
      button.setAttribute('aria-label', labels.sortDescending(column));
    } else if (direction === 'descending') {
      button.title = labels.clearSort(column);
      button.setAttribute('aria-label', labels.clearSort(column));
    } else {
      button.title = labels.sortAscending(column);
      button.setAttribute('aria-label', labels.sortAscending(column));
    }
  }

  if (indicator) {
    indicator.textContent =
      direction === 'ascending' ? '↑' : direction === 'descending' ? '↓' : '↕';
  }
}

function applyMarkdownTableState(table: HTMLTableElement, labels: MarkdownTableUiLabels): void {
  const headerRow = table.tHead?.rows.item(0);
  const body = table.tBodies.item(0);
  if (!headerRow || !body) {
    return;
  }

  const headers = Array.from(headerRow.cells);
  const filters = headers.map((header) =>
    (header.dataset.filterValue ?? '').trim().toLocaleLowerCase(),
  );
  const sortColumn = Number.parseInt(table.dataset.sortColumn ?? '-1', 10);
  const sortDirection =
    (table.dataset.sortDirection as MarkdownTableSortDirection | undefined) ?? 'none';
  const paged = pagedMarkdownTables.get(table);
  if (paged) {
    applyPagedMarkdownTableState(table, paged, filters, sortColumn, sortDirection);
  } else {
    const rows = Array.from(body.rows);
    const sortedRows =
      sortColumn >= 0 && sortDirection !== 'none'
        ? [...rows].sort((left, right) => {
            const header = headers[sortColumn];
            const kind = (header?.dataset.colKind as MarkdownTableColumnKind | undefined) ?? 'text';
            const direction = sortDirection === 'descending' ? -1 : 1;
            const comparison = compareMarkdownTableCellValues(
              getMarkdownTableCellText(left, sortColumn),
              getMarkdownTableCellText(right, sortColumn),
              kind,
            );
            if (comparison !== 0) {
              return comparison * direction;
            }

            return (
              Number.parseInt(left.dataset.markdownTableOriginalIndex ?? '0', 10) -
              Number.parseInt(right.dataset.markdownTableOriginalIndex ?? '0', 10)
            );
          })
        : [...rows].sort(
            (left, right) =>
              Number.parseInt(left.dataset.markdownTableOriginalIndex ?? '0', 10) -
              Number.parseInt(right.dataset.markdownTableOriginalIndex ?? '0', 10),
          );

    body.append(...sortedRows);

    for (const row of sortedRows) {
      const visible = filters.every((query, columnIndex) => {
        if (!query) {
          return true;
        }

        return getMarkdownTableCellText(row, columnIndex).toLocaleLowerCase().includes(query);
      });
      row.hidden = !visible;
    }
  }

  headers.forEach((header, columnIndex) => {
    header.dataset.sortDirection =
      columnIndex === sortColumn && sortDirection !== 'none' ? sortDirection : 'none';
    updateMarkdownTableSortButtonState(
      header,
      header.querySelector<HTMLButtonElement>('.agent-markdown-table-sort'),
      labels,
    );
  });
}

function cycleMarkdownTableSortDirection(
  current: MarkdownTableSortDirection,
): MarkdownTableSortDirection {
  if (current === 'none') {
    return 'ascending';
  }

  if (current === 'ascending') {
    return 'descending';
  }

  return 'none';
}

const MARKDOWN_TABLE_INTERACTIVE_MIN_ROWS = 10;

export function wireMarkdownTables(
  container: ParentNode,
  labels: Partial<MarkdownTableUiLabels> = {},
  onRowsRendered?: (body: HTMLTableSectionElement) => void,
): void {
  const isElementContainer = typeof Element !== 'undefined' && container instanceof Element;
  const isDocumentContainer = typeof Document !== 'undefined' && container instanceof Document;
  const isFragmentContainer =
    typeof DocumentFragment !== 'undefined' && container instanceof DocumentFragment;
  if (!(isElementContainer || isDocumentContainer || isFragmentContainer)) {
    return;
  }

  const resolvedLabels: MarkdownTableUiLabels = {
    ...defaultMarkdownTableUiLabels,
    ...labels,
  };

  const wraps = Array.from(container.querySelectorAll<HTMLElement>('.agent-markdown-table-wrap'));
  wraps.forEach((wrap) => {
    if (wrap.dataset.tableEnhanced === 'true') {
      return;
    }

    const table = wrap.querySelector<HTMLTableElement>('table.agent-markdown-table');
    const headerRow = table?.tHead?.rows.item(0);
    const body = table?.tBodies.item(0);
    if (
      !table ||
      !headerRow ||
      !body ||
      (body.rows.length < MARKDOWN_TABLE_INTERACTIVE_MIN_ROWS && !table.dataset.tableRows)
    ) {
      return;
    }

    wirePagedMarkdownTable(table, wrap, resolvedLabels, onRowsRendered);
    wrap.dataset.tableEnhanced = 'true';
    table.dataset.sortColumn = '-1';
    table.dataset.sortDirection = 'none';

    Array.from(body.rows).forEach((row, rowIndex) => {
      row.dataset.markdownTableOriginalIndex = String(rowIndex);
    });

    Array.from(headerRow.cells).forEach((header, columnIndex) => {
      const headerText =
        (header.getAttribute('aria-label') ?? '').trim() ||
        header.textContent.trim() ||
        `Column ${columnIndex + 1}`;
      const existingContent = header.innerHTML;
      header.dataset.filterValue = '';
      header.dataset.sortDirection = 'none';
      header.dataset.colIndex = String(columnIndex);

      const shell = document.createElement('div');
      shell.className = 'agent-markdown-table-header-shell';

      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'agent-markdown-table-sort';
      button.dataset.columnIndex = String(columnIndex);

      const label = document.createElement('span');
      label.className = 'agent-markdown-table-header-label';
      label.innerHTML = existingContent;
      button.appendChild(label);

      const indicator = document.createElement('span');
      indicator.className = 'agent-markdown-table-sort-indicator';
      indicator.setAttribute('aria-hidden', 'true');
      button.appendChild(indicator);

      const filter = document.createElement('input');
      filter.type = 'search';
      filter.size = 8;
      filter.className = 'agent-markdown-table-filter';
      filter.placeholder = resolvedLabels.filterPlaceholder;
      filter.autocomplete = 'off';
      filter.spellcheck = false;
      filter.dataset.columnIndex = String(columnIndex);
      filter.setAttribute('aria-label', resolvedLabels.filterByColumn(headerText));
      filter.title = resolvedLabels.filterByColumn(headerText);

      button.addEventListener('click', () => {
        const currentColumn = Number.parseInt(table.dataset.sortColumn ?? '-1', 10);
        const currentDirection =
          (table.dataset.sortDirection as MarkdownTableSortDirection | undefined) ?? 'none';
        const nextDirection =
          currentColumn === columnIndex
            ? cycleMarkdownTableSortDirection(currentDirection)
            : ('ascending' as MarkdownTableSortDirection);

        table.dataset.sortColumn = nextDirection === 'none' ? '-1' : String(columnIndex);
        table.dataset.sortDirection = nextDirection;
        applyMarkdownTableState(table, resolvedLabels);
      });

      filter.addEventListener('input', () => {
        header.dataset.filterValue = filter.value.trim();
        applyMarkdownTableState(table, resolvedLabels);
      });

      shell.append(button, filter);
      header.replaceChildren(shell);
      updateMarkdownTableSortButtonState(header, button, resolvedLabels);
    });

    applyMarkdownTableState(table, resolvedLabels);
  });
}

function renderMarkdownTables(
  text: string,
  preserve: (html: string) => string,
  options: MarkdownRenderOptions,
): string {
  const lines = text.split('\n');
  const rendered: string[] = [];

  for (let index = 0; index < lines.length; index += 1) {
    const line = lines[index] ?? '';
    const separator = lines[index + 1] ?? '';
    if (!isMarkdownTableRow(line) || !isMarkdownTableSeparator(separator)) {
      rendered.push(line);
      continue;
    }

    const headerCells = splitMarkdownTableRow(line);
    const alignments = parseMarkdownTableAlignments(separator);
    const bodyRows: string[][] = [];
    index += 2;

    while (index < lines.length && isMarkdownTableRow(lines[index] ?? '')) {
      bodyRows.push(splitMarkdownTableRow(lines[index] ?? ''));
      index += 1;
    }
    index -= 1;

    const columnCount = Math.max(
      headerCells.length,
      ...bodyRows.map((row) => row.length),
      alignments.length,
    );
    const normalizedHeaders = Array.from({ length: columnCount }, (_, cellIndex) => {
      return headerCells[cellIndex] ?? '';
    });
    const normalizedRows = bodyRows.map((row) =>
      Array.from({ length: columnCount }, (_, cellIndex) => row[cellIndex] ?? ''),
    );
    rendered.push(
      preserve(
        renderStructuredMarkdownTable({
          headers: normalizedHeaders,
          rows: normalizedRows,
          alignments,
          source: 'markdown',
          options,
        }),
      ),
    );
  }

  return rendered.join('\n');
}

function renderDelimitedMarkdownBlock(
  source: string,
  options: MarkdownRenderOptions,
): string | null {
  const rows = detectDelimitedMarkdownRows(source);
  if (!rows) {
    return null;
  }

  const normalized = normalizeStructuredTableRows(rows.map((row) => row.map(escapeMarkdownHtml)));
  if (normalized.headers.length === 0 || normalized.rows.length === 0) {
    return null;
  }

  return renderStructuredMarkdownTable({
    headers: normalized.headers,
    rows: normalized.rows,
    alignments: normalized.alignments,
    source: 'csv',
    options,
  });
}

function isCsvMarkdownFenceLanguage(language: string): boolean {
  const normalized = language.trim().toLowerCase();
  return normalized === 'csv' || normalized === 'text/csv';
}

function isBlockLevelMarkdownLine(line: string): boolean {
  return (
    /^@@MIDTERMMD\d+@@$/.test(line) ||
    /^<(?:h\d|ul|ol|li|pre|blockquote|hr|table|thead|tbody|tr|th|td|figure|img|figcaption|div)\b/.test(
      line,
    )
  );
}

function createMarkdownGapMarker(blankLineCount: number): string {
  const normalized = Math.max(1, blankLineCount);
  return `<div class="agent-markdown-gap" style="--agent-markdown-gap-lines:${normalized}" aria-hidden="true"></div>`;
}

function wrapMarkdownParagraphs(text: string): string {
  const lines = text.split('\n');
  const rendered: string[] = [];
  const paragraphLines: string[] = [];
  let pendingBlankLines = 0;

  const flushParagraph = () => {
    if (paragraphLines.length === 0) {
      return;
    }

    if (pendingBlankLines > 0 && rendered.length > 0) {
      rendered.push(createMarkdownGapMarker(pendingBlankLines));
      pendingBlankLines = 0;
    }

    rendered.push(`<p>${paragraphLines.join('<br>')}</p>`);
    paragraphLines.length = 0;
  };

  for (const rawLine of lines) {
    const line = rawLine.trim();
    if (!line) {
      flushParagraph();
      pendingBlankLines += 1;
      continue;
    }

    if (isBlockLevelMarkdownLine(line)) {
      flushParagraph();
      if (pendingBlankLines > 0 && rendered.length > 0) {
        rendered.push(createMarkdownGapMarker(pendingBlankLines));
        pendingBlankLines = 0;
      }
      rendered.push(line);
      continue;
    }

    if (pendingBlankLines > 0 && rendered.length > 0 && paragraphLines.length === 0) {
      rendered.push(createMarkdownGapMarker(pendingBlankLines));
      pendingBlankLines = 0;
    }

    paragraphLines.push(line);
  }

  flushParagraph();
  return rendered.join('\n');
}

function renderMarkdownBlockquotes(
  text: string,
  pushBlock: (html: string) => string,
  options: MarkdownRenderOptions,
): string {
  const lines = text.split('\n');
  const output: string[] = [];
  let index = 0;

  while (index < lines.length) {
    const firstMatch = lines[index]?.match(/^ {0,3}&gt;(?: ?(.*))$/);
    if (!firstMatch) {
      output.push(lines[index] ?? '');
      index += 1;
      continue;
    }

    const innerLines: string[] = [];
    while (index < lines.length) {
      const match = lines[index]?.match(/^ {0,3}&gt;(?: ?(.*))$/);
      if (!match) break;
      innerLines.push(match[1] ?? '');
      index += 1;
    }

    const renderedInner = renderMarkdownEscapedBody(innerLines.join('\n'), pushBlock, options);
    output.push(pushBlock(`<blockquote>${renderedInner}</blockquote>`));
  }

  return output.join('\n');
}

function renderMarkdownEscapedBody(
  escapedText: string,
  pushBlock: (html: string) => string,
  options: MarkdownRenderOptions,
): string {
  let html = renderMarkdownTables(escapedText, pushBlock, options);
  html = renderMarkdownBlockquotes(html, pushBlock, options);

  // Consume hard breaks before block wrappers, so list/quote continuations stay
  // inside their block instead of leaving a visible marker before a closing tag.
  html = formatMarkdownHardBreaks(html, options);
  html = html.replace(/^#### (.+)$/gm, '<h4>$1</h4>');
  html = html.replace(/^### (.+)$/gm, '<h3>$1</h3>');
  html = html.replace(/^## (.+)$/gm, '<h2>$1</h2>');
  html = html.replace(/^# (.+)$/gm, '<h1>$1</h1>');

  html = html.replace(/^---$/gm, '<hr>');
  html = html.replace(/^\*\*\*$/gm, '<hr>');

  html = renderMarkdownLists(html);
  html = formatMarkdownInline(html, options);

  return wrapMarkdownParagraphs(html);
}

export function renderMarkdown(text: string, options: MarkdownRenderOptions = {}): string {
  const codeBlocks: string[] = [];
  const pushBlock = (blockHtml: string): string => {
    const token = `@@MIDTERMMD${codeBlocks.length}@@`;
    codeBlocks.push(blockHtml);
    return token;
  };
  const normalized = text.replace(/\r\n?/g, '\n');
  const withoutCodeBlocks = normalized.replace(
    /```([\w.+/-]*)\n([\s\S]*?)```/g,
    (_match: string, language: string, code: string) => {
      const csvTable = isCsvMarkdownFenceLanguage(language)
        ? renderDelimitedMarkdownBlock(code.trim(), options)
        : null;
      if (csvTable) {
        return pushBlock(csvTable);
      }
      const languageAttr = language ? ` data-language="${escapeMarkdownHtml(language)}"` : '';
      return pushBlock(
        `<pre class="agent-markdown-pre"><code${languageAttr}>${escapeMarkdownHtml(
          code.trim(),
        )}</code></pre>`,
      );
    },
  );

  let html = renderMarkdownEscapedBody(escapeMarkdownHtml(withoutCodeBlocks), pushBlock, options);

  // Replace placeholders in reverse index order so nested blocks (e.g., code or
  // nested blockquotes inside outer blockquotes) expand completely.
  for (let index = codeBlocks.length - 1; index >= 0; index -= 1) {
    const codeBlock = codeBlocks[index];
    if (!codeBlock) {
      continue;
    }

    html = html.replace(`@@MIDTERMMD${index}@@`, codeBlock);
  }

  return html;
}

export function renderMarkdownFragment(text: string, options: MarkdownRenderOptions = {}): string {
  const html = renderMarkdown(text, options).trim();
  const singleParagraph = html.match(/^<p>([\s\S]*)<\/p>$/);
  if (singleParagraph) {
    return singleParagraph[1] ?? '';
  }

  return html;
}
