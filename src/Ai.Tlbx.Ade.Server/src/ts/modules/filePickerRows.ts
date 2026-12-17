import { startSessionHere } from './fileAddress';
import { reconcileKeyedChildren } from '../utils/domReconcile';
import { pickerPart, quickLaunchButton } from './filePicker';
import { fileBrowserIcon, type FileBrowserIconName } from './fileBrowser/icons';
import { t } from './i18n';

interface PickerEntry {
  name: string;
  fullPath: string;
}

export function createPickerRow(mode: 'folder' | 'tree' | 'file'): HTMLElement {
  const row = document.createElement('div');
  row.className = 'sl-folder-row';
  row.setAttribute('role', 'option');
  const icon = document.createElement('span');
  icon.className = 'sl-folder-icon';
  const name = document.createElement('span');
  name.className = 'sl-folder-name';
  if (mode === 'folder') {
    const open = document.createElement('button');
    open.type = 'button';
    open.className = 'sl-folder-open';
    open.append(icon, name);
    row.append(open, quickLaunchButton());
    return row;
  }

  const tree = mode === 'tree';
  row.classList.add(tree ? 'tree-node' : 'file-list-item');
  if (tree)
    row.innerHTML =
      '<span class="tree-indent"></span><button type="button" class="tree-expand" tabindex="-1"></button>';
  icon.classList.add(mode + '-icon');
  name.classList.add(mode + '-name');
  const label = document.createElement('span');
  label.className = 'file-entry-label';
  label.innerHTML =
    '<span class="file-visibility-badge"></span>' +
    (tree ? '<span class="tree-git-badge"></span>' : '');
  label.prepend(name);
  const metadata = document.createElement('span');
  metadata.className = 'file-entry-metadata';
  for (const field of ['type', 'modified', 'size']) {
    const value = document.createElement('span');
    value.className = mode + '-' + field;
    metadata.append(value);
  }
  row.append(icon, label, metadata);
  return row;
}

export function patchPickerRow(
  row: HTMLElement,
  entry: PickerEntry,
  kind: FileBrowserIconName,
): void {
  if (row.dataset.path !== entry.fullPath) row.dataset.path = row.title = entry.fullPath;
  const name = pickerPart(row, '.sl-folder-name');
  if (name.textContent !== entry.name) name.textContent = entry.name;
  const icon = pickerPart(row, '.sl-folder-icon');
  if (icon.dataset.icon !== kind) {
    if (kind === 'folder' || icon.dataset.icon === 'folder')
      updateFolderLaunch(row, kind === 'folder');
    icon.dataset.icon = kind;
    icon.innerHTML = fileBrowserIcon(kind, 15);
  }
}

export function renderPickerFolders(
  host: HTMLElement,
  options: {
    entries: readonly PickerEntry[];
    highlightedIndex: number;
    filterQuery: string;
  },
): void {
  if (!options.entries.length) {
    const empty = document.createElement('div');
    empty.className = 'sl-empty';
    empty.textContent = t(
      options.filterQuery.trim() ? 'sessionLauncher.noFilterMatches' : 'sessionLauncher.empty',
    );
    host.replaceChildren(empty);
    return;
  }
  reconcileKeyedChildren(host, options.entries, {
    key: (entry) => entry.fullPath,
    create: (entry) => {
      const row = createPickerRow('folder');
      const open = pickerPart(row, '.sl-folder-open');
      open.dataset.openPath = open.title = row.dataset.folderPath = entry.fullPath;
      pickerPart(row, '.sl-quick-launch-btn').dataset.quickLaunchPath = entry.fullPath;
      return row;
    },
    patch: (row, entry, index) => {
      patchPickerRow(row, entry, 'folder');
      row.dataset.rowIndex = String(index);
      row.classList.toggle('highlighted', index === options.highlightedIndex);
      row.setAttribute('aria-selected', String(index === options.highlightedIndex));
    },
  });
}

function updateFolderLaunch(row: HTMLElement, folder: boolean): void {
  const label = row.querySelector('.file-entry-label');
  if (!label) return;
  if (!folder) {
    label.querySelector('.sl-quick-launch-btn')?.remove();
    return;
  }
  const button = quickLaunchButton();
  button.addEventListener('keydown', (event) => {
    event.stopPropagation();
  });
  button.addEventListener('dblclick', (event) => {
    event.stopPropagation();
  });
  button.addEventListener('click', (event) => {
    event.stopPropagation();
    if (row.dataset.path) startSessionHere(row.dataset.path);
  });
  label.append(button);
}
