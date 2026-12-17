import { escapeHtml } from '../utils/dom';
import { t } from './i18n';
import { parsePathBreadcrumbs, pastedAddress, type LauncherBreadcrumbSegment } from './filePaths';
import { fileBrowserIcon } from './fileBrowser/icons';

export function addressBarHtml(): string {
  return `<div class="sl-address-bar" data-role="address-bar">
    <div class="sl-breadcrumbs" data-role="breadcrumbs"></div>
    <input type="text" class="sl-path-input" data-role="path" aria-label="${escapeHtml(t('fileBrowser.address'))}" spellcheck="false" autocomplete="off" autocapitalize="off" hidden />
    <button type="button" class="sl-edit-path" title="${escapeHtml(t('fileBrowser.editAddress'))}" aria-label="${escapeHtml(t('fileBrowser.editAddress'))}">${fileBrowserIcon('editPath', 14)}</button>
  </div>`;
}

function isWindowsBreadcrumbPath(
  currentPath: string,
  segments: LauncherBreadcrumbSegment[],
): boolean {
  const sample = currentPath || segments[0]?.fullPath || '';
  if (sample.startsWith('/')) return false;
  if (/^[a-z]:(?:[\\/]|$)/i.test(sample) || sample.startsWith('\\\\')) return true;
  return sample.includes('\\');
}

export function buildBreadcrumbsHtml(
  currentPath: string,
  locations?: LauncherBreadcrumbSegment[],
): string {
  const segments = locations ?? parsePathBreadcrumbs(currentPath);
  if (segments.length === 0) {
    return `<span class="sl-crumb-placeholder">${escapeHtml(t('sessionLauncher.loading'))}</span>`;
  }

  const windows = isWindowsBreadcrumbPath(currentPath, segments);
  const separator = windows ? '\\' : '/';
  const hasPosixRoot = !windows && (segments[0]?.label === '/' || segments[0]?.fullPath === '/');

  return segments
    .map((segment, index) => {
      const label =
        index === 0 && /^[a-z]:[\\/]?$/i.test(segment.fullPath)
          ? segment.fullPath.slice(0, 2).toUpperCase()
          : segment.label;
      const isLast = index === segments.length - 1;
      const showSep = index > 0 && !(index === 1 && hasPosixRoot);
      const sep = showSep
        ? `<span class="sl-crumb-sep" aria-hidden="true">${separator}</span>`
        : '';
      return `${sep}<button type="button" class="sl-crumb${isLast ? ' current' : ''}" ${isLast ? 'aria-current="location"' : ''} data-crumb-path="${escapeHtml(segment.fullPath)}" title="${escapeHtml(segment.fullPath)}">${escapeHtml(label)}</button>`;
    })
    .join('');
}

function requirePart<T extends HTMLElement>(element: T | null): T {
  if (!element) throw new Error('Missing address control');
  return element;
}

export function bindAddressBar(root: HTMLElement, open: (path: string) => void, edit?: () => void) {
  const input = requirePart(root.querySelector<HTMLInputElement>('.sl-path-input'));
  const crumbs = requirePart(root.querySelector<HTMLElement>('.sl-breadcrumbs'));
  const pencil = requirePart(root.querySelector<HTMLButtonElement>('.sl-edit-path'));
  let current = '';
  function show(path: string, locations?: LauncherBreadcrumbSegment[]): void {
    current = path;
    setEditing(false);
    input.setCustomValidity('');
    input.value = root.title = path;
    if (crumbs.dataset.path !== path || locations) {
      crumbs.dataset.path = path;
      crumbs.innerHTML = buildBreadcrumbsHtml(path, locations);
    }
    requestAnimationFrame(() => {
      crumbs.scrollLeft = crumbs.scrollWidth;
    });
  }
  function setEditing(active: boolean): void {
    crumbs.hidden = pencil.hidden = active;
    input.hidden = !active;
  }
  function focus(): void {
    if (edit) edit();
    setEditing(true);
    input.focus();
    input.select();
  }
  root.addEventListener('click', (event) => {
    const target = event.target as Element;
    const path = target.closest<HTMLElement>('[data-crumb-path]')?.dataset.crumbPath;
    if (path) open(path);
    else if (target !== input) focus();
  });
  function paste(event: ClipboardEvent): void {
    if (event.defaultPrevented || event.clipboardData?.files.length) return;
    if (
      event.target !== input &&
      event.target instanceof Element &&
      event.target.closest('input, textarea, [contenteditable]')
    )
      return;
    const path = pastedAddress(event.clipboardData?.getData('text/plain') ?? '');
    if (!path) return;
    event.preventDefault();
    if (input.hidden) focus();
    input.value = path;
    open(path);
  }
  input.addEventListener('paste', paste);
  if (!edit) {
    input.addEventListener('keydown', (event) => {
      if (event.isComposing || event.key === 'Tab') return;
      event.stopPropagation();
      if (event.key === 'Escape' || event.key === 'Enter') {
        event.preventDefault();
        if (event.key === 'Enter') open(input.value.trim());
        else {
          show(current);
          pencil.focus();
        }
      }
    });
    input.addEventListener('blur', () => {
      if (input.value === current) show(current);
    });
  }
  return { show, focus, input, setEditing, paste };
}

export function createAddressBar(open: (path: string) => void) {
  const template = document.createElement('template');
  template.innerHTML = addressBarHtml();
  const root = template.content.firstElementChild as HTMLElement;
  return { root, ...bindAddressBar(root, open) };
}

export function sessionHereButton(directory: () => string | null): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'sl-icon-btn file-session-here';
  button.innerHTML = fileBrowserIcon('sessionHere', 16);
  button.title = t('fileBrowser.sessionHere');
  button.setAttribute('aria-label', button.title);
  button.addEventListener('click', () => {
    const path = directory();
    if (path) startSessionHere(path);
  });
  return button;
}

export function startSessionHere(path: string): void {
  document.dispatchEvent(new CustomEvent('tlbx-session-here', { detail: path }));
}
