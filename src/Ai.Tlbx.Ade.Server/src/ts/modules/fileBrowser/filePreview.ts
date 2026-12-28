import { createAudioView, createOfficeView } from '../fileViewer/mediaView';
import { createPdfView } from '../fileViewer/pdfView';
/**
 * File Browser Preview Panel
 *
 * Shows file content preview in the right panel.
 * Reuses rendering functions from fileViewer module.
 */

import { createLogger } from '../logging';
import { t } from '../i18n';
import type { FileTreeEntry } from './treeApi';
import { escapeHtml } from '../../utils';
import {
  formatSize,
  isImageFile,
  formatViewerHeaderSubtitle,
  buildViewUrl,
  createLineNumberedViewer,
  formatBinaryDump,
} from '../fileViewer/rendering';
import {
  copyFileToClipboard,
  downloadFile,
  loadBinaryPreviewPage,
  resolveFilePreviewKind,
} from '../fileViewer/shared';
import { treeImagePaths, selectTreeImage } from './treeView';
import { createImageView } from '../fileViewer/imageView';
import { FileEditState, releaseFileEdits, trackFileEdits } from '../fileViewer/editState';
import { checkFilePath } from '../fileViewer/navigationApi';
import { FileViewLoad } from '../fileViewer/loadState';
import { readFileDocument, writeFileDocument, type FileDocument } from '../fileViewer/documentApi';
import { createFileSaveStatus } from '../fileViewer/saveStatus';
import { createDocumentNotice } from '../fileViewer/documentNotice';
import { createTextView, getDocumentViewMode } from '../fileViewer/textView';
import { pathDetailsButton, repositoryFilePath } from '../fileViewer/pathDetails';
import { fetchDiffView } from '../git/gitApi';
import { renderPatchFile } from '../git/gitDiffView';
import type { GitDiffFileView, GitDiffViewResponse } from '../git/types';

export interface GitDiffPreviewTarget {
  repoRoot: string;
  path: string;
  scope: 'worktree' | 'staged';
  status: string;
  originalPath?: string | undefined;
}

const DIFF_WRAP_KEY = 'tlbx-git-diff-wrap';

function readDiffWrap(): boolean {
  try {
    return localStorage.getItem(DIFF_WRAP_KEY) === 'true';
  } catch {
    return false;
  }
}

const log = createLogger('filePreview');
const previewLoads = new WeakMap<HTMLElement, FileViewLoad>();
const requestedEditors = new WeakMap<HTMLElement, string>();

/** Select edit mode after an explicit Files-tab handoff, including a pending load. */
export function openPreviewEditor(container: HTMLElement, path: string): void {
  const button = container.querySelector<HTMLButtonElement>(
    '.file-document-mode[data-mode="edit"]',
  );
  if (button) button.click();
  else requestedEditors.set(container, path);
}

function formatBinaryPreviewMetadata(entry: FileTreeEntry): string {
  const parts = [entry.mimeType || t('fileViewer.binaryFile')];
  if (entry.size != null) {
    parts.push(formatSize(entry.size));
  }
  return parts.join(' | ');
}

/**
 * Keep the preview toolbar as the only header. New preview types should reuse
 * this shell and put extra metadata into the subtitle instead of adding a
 * renderer-specific bar above the body.
 */
function createPreviewShell(
  entry: FileTreeEntry,
  subtitleMetadata?: string | null,
): {
  shell: HTMLDivElement;
  body: HTMLDivElement;
  actions: HTMLDivElement;
} {
  const shell = document.createElement('div');
  shell.className = 'preview-text-shell';

  const toolbar = document.createElement('div');
  toolbar.className = 'preview-toolbar';

  const meta = document.createElement('div');
  meta.className = 'preview-toolbar-meta';

  const name = document.createElement('span');
  name.className = 'preview-toolbar-name';
  name.textContent = entry.name;
  name.title = entry.fullPath;
  meta.appendChild(name);

  const subtitle = document.createElement('span');
  subtitle.className = 'preview-toolbar-subtitle';
  subtitle.textContent = formatViewerHeaderSubtitle(entry.fullPath, subtitleMetadata);
  subtitle.title = entry.fullPath;
  meta.appendChild(subtitle);

  const actions = document.createElement('div');
  actions.className = 'preview-toolbar-actions';

  const maximizeIcon = `<svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
    <path d="M2 2h5v1H3v4H2V2zm7 0h5v5h-1V3H9V2zM3 9v4h4v1H2V9h1zm10 0v5H9v-1h4V9h1z" />
  </svg>`;
  const restoreIcon = `<svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
    <path d="M6 2v4H2V5h3V2h1zm4 0h1v3h3v1h-4V2zM2 10h4v4H5v-3H2v-1zm8 0h4v1h-3v3h-1v-4z" />
  </svg>`;
  const maximizeBtn = createPreviewIconButton(
    'preview-toolbar-action-btn preview-maximize-btn',
    t('fileViewer.maximize'),
    maximizeIcon,
  );
  maximizeBtn.setAttribute('aria-pressed', 'false');
  const setMaximized = (maximized: boolean): void => {
    shell.classList.toggle('is-maximized', maximized);
    const label = maximized ? t('fileViewer.restoreSize') : t('fileViewer.maximize');
    maximizeBtn.title = label;
    maximizeBtn.setAttribute('aria-label', label);
    maximizeBtn.setAttribute('aria-pressed', String(maximized));
    maximizeBtn.innerHTML = maximized ? restoreIcon : maximizeIcon;
  };
  maximizeBtn.addEventListener('click', () => {
    setMaximized(!shell.classList.contains('is-maximized'));
  });
  const onKeyDown = (event: KeyboardEvent): void => {
    if (!shell.isConnected) {
      document.removeEventListener('keydown', onKeyDown);
      return;
    }
    if (event.key === 'Escape' && shell.classList.contains('is-maximized')) {
      event.preventDefault();
      setMaximized(false);
    }
  };
  document.addEventListener('keydown', onKeyDown);
  actions.appendChild(maximizeBtn);

  const body = document.createElement('div');
  body.className = 'preview-text-body';

  toolbar.appendChild(meta);
  toolbar.appendChild(actions);
  shell.appendChild(toolbar);
  shell.appendChild(body);

  return { shell, body, actions };
}

function createPreviewIconButton(
  className: string,
  title: string,
  svgMarkup: string,
): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = `btn-icon ${className}`;
  button.title = title;
  button.setAttribute('aria-label', title);
  button.innerHTML = svgMarkup;
  return button;
}

function appendPreviewFileActions(
  actions: HTMLDivElement,
  entry: FileTreeEntry,
  sessionId: string,
  getCurrentText?: (() => string) | null,
): void {
  const downloadBtn = createPreviewIconButton(
    'preview-toolbar-action-btn',
    t('fileViewer.download'),
    `<svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
      <path d="M8 12l-4-4h2.5V3h3v5H12L8 12z" />
      <path d="M2 13h12v1H2v-1z" />
    </svg>`,
  );
  downloadBtn.addEventListener('click', () => {
    downloadFile(entry.fullPath, sessionId);
  });

  const copyBtn = createPreviewIconButton(
    'preview-toolbar-action-btn',
    t('trust.copy'),
    `<svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
      <path d="M5 2h7a2 2 0 0 1 2 2v7h-1V4a1 1 0 0 0-1-1H5V2z" />
      <path d="M3 5h7a2 2 0 0 1 2 2v6a2 2 0 0 1-2 2H3a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2zm0 1a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h7a1 1 0 0 0 1-1V7a1 1 0 0 0-1-1H3z" />
    </svg>`,
  );
  copyBtn.addEventListener('click', () => {
    const imageCopy = actions
      .closest('.preview-text-shell')
      ?.querySelector<HTMLButtonElement>('.file-viewer-image-copy');
    if (imageCopy) {
      imageCopy.click();
      return;
    }
    void copyFileToClipboard({
      path: entry.fullPath,
      sessionId,
      mimeType: entry.mimeType,
      size: entry.size ?? null,
      isText: entry.isText ?? null,
      currentText: getCurrentText?.() ?? null,
    });
  });

  const menu = document.createElement('details');
  menu.className = 'file-preview-actions-menu';
  const summary = document.createElement('summary');
  summary.textContent = '⋯';
  summary.title = t('fileBrowser.actions');
  summary.setAttribute('aria-label', summary.title);
  const items = document.createElement('div');
  for (const [button, label] of [
    [copyBtn, t('trust.copy')],
    [downloadBtn, t('fileViewer.download')],
  ] as const) {
    button.classList.remove('btn-icon');
    button.append(document.createTextNode(label));
    items.append(button);
  }
  const details = pathDetailsButton(() => [entry.fullPath]);
  items.append(details);
  // Close and focus the menu before a button opens a dialog, so the dialog owns focus.
  items.addEventListener(
    'click',
    (event) => {
      if (event.target instanceof HTMLElement && event.target.closest('button')) {
        menu.open = false;
        summary.focus();
      }
    },
    true,
  );
  menu.append(summary, items);
  actions.append(menu);
}

export function renderPreview(
  container: HTMLElement,
  entry: FileTreeEntry,
  sessionId: string,
): void {
  container.dataset.previewMode = 'file';
  requestedEditors.delete(container);
  previewLoads.get(container)?.abort();
  const load = new FileViewLoad(entry.fullPath, sessionId, container);
  previewLoads.set(container, load);
  releaseFileEdits(container);
  container.innerHTML = '';

  if (entry.isDirectory) {
    container.innerHTML = `<div class="preview-empty">${t('fileBrowser.selectFile')}</div>`;
    return;
  }

  if (entry.isText == null && !isImageFile(entry.name, entry.mimeType ?? undefined)) {
    container.textContent = t('fileViewer.loading');
    void checkFilePath(load).then((info) => {
      if (!load.isActive()) return;
      if (!info?.exists || info.isDirectory) {
        container.textContent = t('fileViewer.fileNotFound');
        return;
      }
      container.replaceChildren();
      showPreview(container, { ...entry, ...info }, sessionId, load);
    });
    return;
  }
  showPreview(container, entry, sessionId, load);
}

function showPreview(
  container: HTMLElement,
  entry: FileTreeEntry,
  sessionId: string,
  load: FileViewLoad,
): void {
  const mime = entry.mimeType ?? '';
  const viewUrl = buildViewUrl(entry.fullPath, sessionId);
  const previewKind = resolveFilePreviewKind(entry.fullPath, mime, entry.isText);

  if (previewKind === 'image') {
    const { shell, body, actions } = createPreviewShell(entry);
    appendPreviewFileActions(actions, entry, sessionId);
    body.appendChild(
      createImageView(
        viewUrl,
        entry.name,
        load,
        treeImagePaths(sessionId, entry.fullPath),
        (path) => {
          selectTreeImage(sessionId, path);
        },
      ),
    );
    container.appendChild(shell);
    return;
  }

  if (previewKind === 'video') {
    const { shell, body, actions } = createPreviewShell(entry);
    appendPreviewFileActions(actions, entry, sessionId);
    body.innerHTML = `<video class="preview-video" controls src="${escapeHtml(viewUrl)}"></video>`;
    container.appendChild(shell);
    return;
  }

  if (
    previewKind === 'audio' ||
    previewKind === 'docx' ||
    previewKind === 'xlsx' ||
    previewKind === 'pptx'
  ) {
    const { shell, body, actions } = createPreviewShell(entry);
    appendPreviewFileActions(actions, entry, sessionId);
    body.replaceChildren(
      previewKind === 'audio'
        ? createAudioView(viewUrl, load.signal)
        : createOfficeView(previewKind, viewUrl, 'preview-pdf', load.signal, entry.size),
    );
    container.appendChild(shell);
    return;
  }

  if (previewKind === 'pdf') {
    const { shell, body, actions } = createPreviewShell(entry);
    appendPreviewFileActions(actions, entry, sessionId);
    body.replaceChildren(createPdfView(viewUrl, 'preview-pdf', load.signal));
    container.appendChild(shell);
    return;
  }

  if (previewKind === 'text') {
    container.innerHTML = `<div class="preview-loading">${t('fileBrowser.loading')}</div>`;
    void fetchAndRenderText(load, entry, sessionId);
    return;
  }

  container.innerHTML = `<div class="preview-loading">${t('fileBrowser.loading')}</div>`;
  void fetchAndRenderBinary(load, viewUrl, entry, sessionId);
}

async function fetchAndRenderText(
  load: FileViewLoad,
  entry: FileTreeEntry,
  sessionId: string,
): Promise<void> {
  const container = load.container;
  try {
    const document = await readFileDocument(entry.fullPath, sessionId, false, load.signal);
    if (!load.isActive()) return;
    renderTextContent(container, entry, sessionId, document, load);
  } catch (e) {
    if (!load.isActive()) return;
    log.error(() => `Failed to load preview: ${String(e)}`);
    container.innerHTML = `<div class="preview-error">${t('fileBrowser.failedToLoad')}</div>`;
  }
}

async function fetchAndRenderBinary(
  load: FileViewLoad,
  url: string,
  entry: FileTreeEntry,
  sessionId: string,
): Promise<void> {
  const container = load.container;
  try {
    const { shell, body, actions } = createPreviewShell(entry, formatBinaryPreviewMetadata(entry));
    appendPreviewFileActions(actions, entry, sessionId);
    const stack = document.createElement('div');
    stack.className = 'file-viewer-code-stack';
    const initialPage = await loadBinaryPreviewPage({
      viewUrl: url,
      fileSize: entry.size ?? null,
      signal: load.signal,
    });
    if (!load.isActive()) return;
    const viewer = createLineNumberedViewer(
      formatBinaryDump(initialPage.bytes, initialPage.startOffset),
      ['file-viewer-binary-shell'],
    );
    viewer.pre.classList.add('file-viewer-binary-text');

    let nextOffset = initialPage.endOffsetExclusive;
    stack.appendChild(viewer.root);

    if (initialPage.hasMore) {
      const loadMoreBtn = document.createElement('button');
      loadMoreBtn.className = 'file-viewer-load-more';
      loadMoreBtn.textContent =
        entry.size != null
          ? `${t('fileViewer.loadMore')} (${formatSize(entry.size)})`
          : t('fileViewer.loadMore');
      loadMoreBtn.addEventListener('click', () => {
        loadMoreBtn.textContent = t('fileViewer.loading');
        loadMoreBtn.disabled = true;
        void loadBinaryPreviewPage({
          viewUrl: url,
          startOffset: nextOffset,
          fileSize: entry.size ?? null,
          signal: load.signal,
        })
          .then((page) => {
            if (!load.isActive()) return;
            viewer.setText(formatBinaryDump(page.bytes, page.startOffset));
            nextOffset = page.endOffsetExclusive;
            if (page.hasMore) {
              loadMoreBtn.textContent =
                entry.size != null
                  ? `${t('fileViewer.loadMore')} (${formatSize(entry.size)})`
                  : t('fileViewer.loadMore');
              loadMoreBtn.disabled = false;
            } else {
              loadMoreBtn.remove();
            }
          })
          .catch((error: unknown) => {
            if (!load.isActive()) return;
            log.error(() => `Failed to load binary preview page: ${String(error)}`);
            loadMoreBtn.textContent =
              entry.size != null
                ? `${t('fileViewer.loadMore')} (${formatSize(entry.size)})`
                : t('fileViewer.loadMore');
            loadMoreBtn.disabled = false;
          });
      });
      stack.appendChild(loadMoreBtn);
    }

    body.appendChild(stack);

    container.innerHTML = '';
    container.appendChild(shell);
  } catch (e) {
    if (!load.isActive()) return;
    log.error(() => `Failed to load preview: ${String(e)}`);
    container.innerHTML = `<div class="preview-error">${t('fileBrowser.failedToLoad')}</div>`;
  }
}

function renderTextContent(
  container: HTMLElement,
  entry: FileTreeEntry,
  sessionId: string,
  snapshot: FileDocument,
  load: FileViewLoad,
  previousOffsets: number[] = [],
): void {
  const requestedEditor = requestedEditors.get(container) === entry.fullPath;
  requestedEditors.delete(container);
  const previousMode = requestedEditor ? 'edit' : getDocumentViewMode(container);
  let version = snapshot.version;
  const { shell, body, actions } = createPreviewShell(entry);
  const edit = new FileEditState(
    entry.fullPath,
    snapshot.content,
    async (content, reviewedVersion) => {
      const saved = await writeFileDocument(
        entry.fullPath,
        sessionId,
        content,
        reviewedVersion ?? version,
      );
      version = saved.version;
      snapshot = {
        ...snapshot,
        size: saved.size,
        encoding: saved.encoding,
        lineEnding: saved.lineEnding,
      };
      body.querySelector('.file-document-notice')?.replaceWith(createNotice());
    },
  );
  trackFileEdits(container, edit, sessionId);
  appendPreviewFileActions(actions, entry, sessionId, () => edit.content);
  const saveCurrentText = async (): Promise<void> => {
    if (!edit.dirty || edit.saving) return;
    try {
      await edit.save();
    } catch (error) {
      log.error(() => `Save failed for ${entry.fullPath}: ${String(error)}`);
    }
  };
  const view = createTextView({
    path: entry.fullPath,
    edit,
    readOnly: snapshot.readOnly,
    mode: previousMode,
    save: saveCurrentText,
  });
  const modeControls = view.root.querySelector('.file-document-modes');
  if (modeControls) actions.prepend(modeControls);
  const saveBtn = document.createElement('button');
  saveBtn.type = 'button';
  saveBtn.className = 'preview-save-btn';
  const updateSave = (): void => {
    saveBtn.disabled = !edit.dirty || edit.saving || snapshot.readOnly;
    saveBtn.hidden = !edit.dirty && !edit.saving;
    saveBtn.textContent = t(edit.saving ? 'modal.saving' : 'fileViewer.save');
  };
  edit.subscribe(updateSave);
  updateSave();
  saveBtn.addEventListener('click', () => {
    void saveCurrentText();
  });
  actions.append(saveBtn);
  const status = createFileSaveStatus(edit, {
    readLatest: () => readFileDocument(entry.fullPath, sessionId, true, load.signal),
    active: () => load.isActive(),
    replace: (latest) => {
      version = latest.version;
      snapshot = latest;
      edit.replaceFromDisk(latest.content);
      view.setReadOnly(latest.readOnly);
      body.querySelector('.file-document-notice')?.replaceWith(createNotice());
    },
  });
  const createNotice = (): HTMLElement =>
    createDocumentNotice(snapshot, {
      read: (full, offset) =>
        readFileDocument(entry.fullPath, sessionId, full, load.signal, offset),
      active: () => load.isActive(),
      previousOffsets,
      display: (next, history) => {
        renderTextContent(container, entry, sessionId, next, load, history);
      },
    });
  body.append(createNotice(), status, view.root);
  container.replaceChildren(shell);
  if (requestedEditor)
    container.querySelector<HTMLTextAreaElement>('textarea')?.focus({ preventScroll: true });
}

export function clearPreview(container: HTMLElement): void {
  delete container.dataset.previewMode;
  requestedEditors.delete(container);
  previewLoads.get(container)?.abort();
  previewLoads.delete(container);
  releaseFileEdits(container);
  container.innerHTML = `<div class="preview-empty">${t('fileBrowser.selectFile')}</div>`;
}

/**
 * Render a lazy-loaded, on-demand Git diff inside the File Browser preview pane.
 * Aborting or replacing the preview immediately releases all diff data from memory.
 */
export function renderGitDiffPreview(
  container: HTMLElement,
  target: GitDiffPreviewTarget,
  sessionId: string,
  onSwitchToFile?: (editMode: boolean) => void,
): void {
  container.dataset.previewMode = 'git-diff';
  requestedEditors.delete(container);
  previewLoads.get(container)?.abort();
  const fullPath = repositoryFilePath(target.repoRoot, target.path);
  const load = new FileViewLoad(fullPath, sessionId, container);
  previewLoads.set(container, load);
  releaseFileEdits(container);
  container.replaceChildren();

  const fileName = target.path.slice(target.path.lastIndexOf('/') + 1) || target.path;
  const scopeLabel = t(target.scope === 'staged' ? 'git.stagedScope' : 'git.worktreeScope');
  const syntheticEntry: FileTreeEntry = {
    name: fileName,
    fullPath,
    isDirectory: false,
    size: null,
    mimeType: '',
    isText: true,
    gitStatus: target.status,
  };

  let sideBySide = false;
  let wrapLines = readDiffWrap();
  let activeDiff: GitDiffViewResponse | null = null;

  const { shell, body, actions } = createPreviewShell(syntheticEntry, scopeLabel);
  shell.classList.add('preview-git-diff-shell');
  shell.dataset.diffWrap = String(wrapLines);

  const modes = document.createElement('div');
  modes.className = 'file-document-modes';
  modes.setAttribute('role', 'group');
  modes.setAttribute('aria-label', t('fileViewer.displayMode'));

  const diffModeBtn = document.createElement('button');
  diffModeBtn.type = 'button';
  diffModeBtn.className = 'file-document-mode';
  diffModeBtn.dataset.mode = 'diff';
  diffModeBtn.textContent = 'Diff';
  diffModeBtn.setAttribute('aria-pressed', 'true');
  modes.append(diffModeBtn);

  if (target.status !== 'deleted' && onSwitchToFile) {
    const previewModeBtn = document.createElement('button');
    previewModeBtn.type = 'button';
    previewModeBtn.className = 'file-document-mode';
    previewModeBtn.dataset.mode = 'preview';
    previewModeBtn.textContent = t('fileViewer.modePreview');
    previewModeBtn.setAttribute('aria-pressed', 'false');
    previewModeBtn.addEventListener('click', () => {
      onSwitchToFile(false);
    });

    const editModeBtn = document.createElement('button');
    editModeBtn.type = 'button';
    editModeBtn.className = 'file-document-mode';
    editModeBtn.dataset.mode = 'edit';
    editModeBtn.textContent = t('fileViewer.modeEdit');
    editModeBtn.setAttribute('aria-pressed', 'false');
    editModeBtn.addEventListener('click', () => {
      onSwitchToFile(true);
    });
    modes.append(previewModeBtn, editModeBtn);
  }
  actions.prepend(modes);

  const sideBtn = document.createElement('button');
  sideBtn.type = 'button';
  sideBtn.className = 'file-document-mode git-diff-toggle-btn';
  sideBtn.textContent = t('git.sideBySide');
  sideBtn.setAttribute('aria-pressed', 'false');
  sideBtn.addEventListener('click', () => {
    sideBySide = !sideBySide;
    sideBtn.setAttribute('aria-pressed', String(sideBySide));
    if (activeDiff) renderDiffBody(activeDiff);
  });

  const wrapBtn = document.createElement('button');
  wrapBtn.type = 'button';
  wrapBtn.className = 'file-document-mode git-diff-toggle-btn';
  wrapBtn.textContent = t('git.wrapLines');
  wrapBtn.setAttribute('aria-pressed', String(wrapLines));
  wrapBtn.addEventListener('click', () => {
    wrapLines = !wrapLines;
    shell.dataset.diffWrap = String(wrapLines);
    wrapBtn.setAttribute('aria-pressed', String(wrapLines));
    try {
      localStorage.setItem(DIFF_WRAP_KEY, String(wrapLines));
    } catch {
      /* Ignore storage errors. */
    }
  });

  const refreshBtn = createPreviewIconButton(
    'preview-toolbar-action-btn',
    t('fileViewer.refresh'),
    `<svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
      <path d="M13.5 8a5.5 5.5 0 1 1-1.61-3.89L10.5 5.5H14V2l-1.36 1.36A7 7 0 1 0 15 8h-1.5z" />
    </svg>`,
  );
  refreshBtn.addEventListener('click', () => {
    void loadDiff();
  });

  actions.append(sideBtn, wrapBtn, refreshBtn);
  if (target.status !== 'deleted') {
    appendPreviewFileActions(actions, syntheticEntry, sessionId);
  }

  const diffContainer = document.createElement('div');
  diffContainer.className = 'preview-git-diff-body';
  body.append(diffContainer);
  container.replaceChildren(shell);

  load.signal.addEventListener(
    'abort',
    () => {
      activeDiff = null;
    },
    { once: true },
  );

  const renderDiffBody = (diff: GitDiffViewResponse): void => {
    const file: GitDiffFileView = diff.files.find((c) => c.path === target.path) ??
      diff.files[0] ?? {
        path: target.path,
        originalPath: target.originalPath,
        status: target.status,
        additions: 0,
        deletions: 0,
        isBinary: false,
        isTruncated: false,
        hunks: [],
      };

    const statsHtml =
      file.hasLineStats === false || file.isBinary
        ? ''
        : `<span class="git-file-loc"><span class="git-loc-add">+${file.additions}</span> <span class="git-loc-del">-${file.deletions}</span></span>`;
    const renamedHtml = file.originalPath
      ? `<div class="git-inspector-subtitle">${escapeHtml(t('git.renamedFrom'))}: ${escapeHtml(file.originalPath)}</div>`
      : '';

    diffContainer.innerHTML = `<div class="preview-git-diff-summary">
      <div class="git-inspector-title-row">
        <span class="git-summary-pill" data-git-scope="${target.scope}">${escapeHtml(scopeLabel)}</span>
        ${statsHtml}
      </div>
      ${renamedHtml}
    </div>
    ${renderPatchFile(file, {
      hideFileHeader: true,
      sideBySide,
      staged: target.scope === 'staged',
    })}`;
  };

  const loadDiff = async (): Promise<void> => {
    diffContainer.innerHTML = `<div class="preview-loading">${t('git.loadingDiff')}</div>`;
    const diff = await fetchDiffView(
      sessionId,
      target.repoRoot,
      target.path,
      target.scope,
      load.signal,
    );
    if (!load.isActive()) return;
    if (!diff) {
      activeDiff = null;
      diffContainer.innerHTML = `<div class="preview-error">${t('git.diffUnavailable')}</div>`;
      return;
    }
    activeDiff = diff;
    renderDiffBody(diff);
  };

  void loadDiff();
}
