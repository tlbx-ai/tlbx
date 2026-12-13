import { Workbook, type Cell, type Worksheet } from 'exceljs';
import { officeFrame } from './officeFrame';

function color(argb?: string): string {
  return argb && /^[a-f0-9]{6,8}$/i.test(argb) ? '#' + argb.slice(-6) : '';
}
function display(cell: Cell): string {
  const value = cell.value;
  if (value instanceof Date) return value.toLocaleDateString(undefined, { timeZone: 'UTC' });
  if (typeof value === 'number' && cell.style.numFmt?.endsWith('%'))
    return (value * 100).toLocaleString() + '%';
  if (cell.formula && typeof cell.result === 'undefined') return '=' + cell.formula;
  return cell.text;
}
function formatCell(cell: Cell, td: HTMLTableCellElement): void {
  td.textContent = display(cell);
  td.title = cell.formula ? '=' + cell.formula : td.textContent;
  styleCell(cell, td);
}
function styleCell(cell: Cell, td: HTMLTableCellElement): void {
  const font = cell.style.font;
  if (font?.bold) td.style.fontWeight = 'bold';
  if (font?.italic) td.style.fontStyle = 'italic';
  td.style.color = color(font?.color?.argb);
  if (cell.style.fill?.type === 'pattern')
    td.style.backgroundColor = color(cell.style.fill.fgColor?.argb);
  td.style.textAlign =
    cell.style.alignment?.horizontal || (typeof cell.value === 'number' ? 'right' : 'left');
  if (cell.style.alignment?.wrapText) td.style.whiteSpace = 'pre-wrap';
}
function sheetView(sheet: Worksheet): HTMLElement {
  const table = document.createElement('table');
  table.className = 'grid';
  const cols = Math.max(1, sheet.columnCount);
  const rows = sheet.rowCount;
  if (cols > 1024 || rows * cols > 150000) throw new Error();
  const head = table.createTHead().insertRow();
  head.append(document.createElement('th'));
  for (let c = 1; c <= cols; c++) {
    const th = document.createElement('th');
    const col = sheet.getColumn(c);
    th.textContent = col.letter;
    th.style.minWidth = String(Math.min(80, col.width || 10)) + 'ch';
    head.append(th);
  }
  const merges = new Map<string, [number, number]>();
  for (const range of sheet.model.merges) {
    const [start, end] = range.split(':');
    if (!start || !end) continue;
    const a = sheet.getCell(start),
      b = sheet.getCell(end);
    merges.set(start, [Number(b.row) - Number(a.row) + 1, Number(b.col) - Number(a.col) + 1]);
  }
  const body = table.createTBody();
  for (let r = 1; r <= rows; r++) {
    const row = sheet.getRow(r);
    const tr = body.insertRow();
    if (row.height) tr.style.height = String(row.height) + 'pt';
    const label = document.createElement('th');
    label.textContent = String(r);
    tr.append(label);
    for (let c = 1; c <= cols; c++) {
      const cell = row.getCell(c);
      if (cell.isMerged && cell.master !== cell) continue;
      const td = tr.insertCell();
      const span = merges.get(cell.address);
      if (span) [td.rowSpan, td.colSpan] = span;
      formatCell(cell, td);
    }
  }
  return table;
}
officeFrame(async (bytes, content, bar, error) => {
  const book = new Workbook();
  await book.xlsx.load(bytes);
  const sheets = book.worksheets.filter((sheet) => sheet.state === 'visible');
  if (!sheets.length) throw new Error();
  const picker = document.createElement('select');
  for (const sheet of sheets) picker.add(new Option(sheet.name));
  const show = (): void => {
    const sheet = sheets[picker.selectedIndex];
    if (!sheet) return;
    content.replaceChildren(sheetView(sheet));
    content.parentElement?.scrollTo(0, 0);
  };
  picker.onchange = () => {
    try {
      show();
    } catch {
      content.replaceChildren();
      content.textContent = error;
    }
  };
  bar.append(picker);
  picker.dispatchEvent(new Event('change'));
});
