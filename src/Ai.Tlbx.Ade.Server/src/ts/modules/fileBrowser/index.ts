/**
 * File Browser Module
 *
 * Tree view + file preview for the Files tab.
 * Renders into the session tab panel created by sessionTabs module.
 */

import { createLogger } from '../logging';
import {
  ensureSessionWrapper,
  getTabPanel,
  switchTab,
  getActiveTab,
  onTabActivated,
  onTabDeactivated,
} from '../sessionTabs';
import { addProcessStateListener } from '../process';
import { addGitRepoCacheListener } from '../git';
import {
  applyTreeRoot,
  applyTreeVisibility,
  createTreeView,
  destroyTreeView,
  getTreeSelection,
  hasExpandedFolders,
  setTreeSelection,
  getTreeEntry,
  revealTreeFile,
} from './treeView';
import {
  renderPreview,
  renderGitDiffPreview,
  clearPreview,
  openPreviewEditor,
  type GitDiffPreviewTarget,
} from './filePreview';
import { parsePathBreadcrumbs } from '../filePaths';
import { repositoryFilePath } from '../fileViewer/pathDetails';
import { $activeSessionId, $processStates } from '../../stores';
import { confirmFileNavigation, filePathAffected } from '../fileViewer/editState';
import { beginFileOpen, isFileOpenCurrent } from '../fileViewer/loadState';
import { t } from '../i18n';
import { BrowserNavigation } from './navigation';
import type { FileTreeEntry } from './treeApi';
import { resizeFilePane } from '../fileViewer/paneResize';

const log = createLogger('fileBrowser');

const initializedSessions = new Set<string>();
const sessionCwds = new Map<string, string>();
const previewContainers = new Map<string, HTMLElement>();
const navigators = new Map<string, BrowserNavigation>();
const paneResizers = new Map<string, ReturnType<typeof resizeFilePane>>();

/** Open the current disk file in the session's existing Files tab, never a modal. */
export async function openFileInEditor(sessionId: string, path: string): Promise<boolean> {
  ensureSessionWrapper(sessionId);
  const panel = getTabPanel(sessionId, 'files');
  if (!panel) return false;
  ensureFileBrowserForSession(sessionId, panel);
  switchTab(sessionId, 'files', { forceHidden: true });
  const accepted = await navigators.get(sessionId)?.navigate(path);
  const preview = previewContainers.get(sessionId);
  if (!accepted || !preview) return false;
  openPreviewEditor(preview, preview.dataset.selectedPath ?? path);
  return true;
}

/** Open a directory in the session's existing Files tab. */
export async function openFolderInFileBrowser(sessionId: string, path: string): Promise<boolean> {
  ensureSessionWrapper(sessionId);
  const panel = getTabPanel(sessionId, 'files');
  if (!panel) return false;
  ensureFileBrowserForSession(sessionId, panel);
  switchTab(sessionId, 'files', { forceHidden: true });
  return (await navigators.get(sessionId)?.navigate(path)) ?? false;
}

/**
 * Open the session's Files tab and show a lazy-loaded Git diff for the selected
 * file without preloading or retaining diffs in the Git sidebar.
 */
export async function openGitDiffInFileBrowser(
  sessionId: string,
  target: GitDiffPreviewTarget,
): Promise<boolean> {
  ensureSessionWrapper(sessionId);
  const panel = getTabPanel(sessionId, 'files');
  if (!panel) return false;
  ensureFileBrowserForSession(sessionId, panel);
  switchTab(sessionId, 'files', { forceHidden: true });
  const preview = previewContainers.get(sessionId);
  if (!preview) return false;
  const fullPath = repositoryFilePath(target.repoRoot, target.path);
  if (!(await confirmFileNavigation(preview))) return false;
  const browser = panel.querySelector<HTMLElement>('.file-browser');
  preview.dataset.selectedPath = fullPath;
  if (browser) browser.dataset.filePane = 'detail';
  const layout = panel.querySelector<HTMLElement>('.file-browser-layout');
  if (layout && layout.clientWidth > 768) {
    paneResizers.get(sessionId)?.setWidth(Math.max(220, Math.round(layout.clientWidth * 0.4)));
  }
  renderGitDiffPreview(preview, target, sessionId, (editMode) => {
    if (editMode) {
      void openFileInEditor(sessionId, fullPath);
    } else {
      void navigators.get(sessionId)?.navigate(fullPath);
    }
  });
  return true;
}

export function initFileBrowser(): void {
  // Cold Git status arrives independently from the directory listing.
  addGitRepoCacheListener((sessionId) => {
    void navigators.get(sessionId)?.refresh();
  });
  onTabActivated('files', (sessionId, panel) => {
    ensureFileBrowserForSession(sessionId, panel);
    navigators.get(sessionId)?.setActive(sessionId === $activeSessionId.get());
  });

  onTabDeactivated('files', (sessionId) => {
    navigators.get(sessionId)?.setActive(false);
  });
  $activeSessionId.listen((active) => {
    navigators.forEach((navigation, sessionId) => {
      navigation.setActive(sessionId === active && getActiveTab(sessionId) === 'files');
    });
  });

  addProcessStateListener((sessionId, state) => {
    const cwd = state.foregroundCwd;
    if (cwd && cwd !== sessionCwds.get(sessionId)) {
      sessionCwds.set(sessionId, cwd);
      if (initializedSessions.has(sessionId)) {
        navigators.get(sessionId)?.setCwd(cwd);
      }
    }
  });

  log.info(() => 'File browser initialized');
}

function ensureFileBrowserForSession(sessionId: string, panel: HTMLDivElement): void {
  const treeContainer = panel.querySelector<HTMLElement>('.file-browser-tree');
  const previewContainer = panel.querySelector<HTMLElement>('.file-browser-preview');

  if (!treeContainer) return;
  if (!previewContainer) return;

  if (!initializedSessions.has(sessionId)) {
    initializedSessions.add(sessionId);
    previewContainers.set(sessionId, previewContainer);
    const browser = panel.querySelector<HTMLElement>('.file-browser');
    const detail = panel.querySelector<HTMLElement>('.file-browser-detail');
    setupTreeResize(panel, treeContainer, sessionId);
    let treeScroll = 0;
    let detailScroll: Array<{ element: HTMLElement; top: number; left: number }> = [];
    if (browser && detail) {
      const back = document.createElement('button');
      back.type = 'button';
      back.className = 'file-browser-back';
      back.innerHTML = `<span class="file-preview-close-desktop" aria-hidden="true">×</span><span class="file-preview-close-mobile">← ${t('sessionTabs.files')}</span>`;
      back.title = t('fileBrowser.backToFiles');
      back.setAttribute('aria-label', back.title);
      back.addEventListener('click', () => {
        detailScroll = [previewContainer, ...previewContainer.querySelectorAll<HTMLElement>('*')]
          .filter((element) => element.scrollTop !== 0 || element.scrollLeft !== 0)
          .map((element) => ({ element, top: element.scrollTop, left: element.scrollLeft }));
        browser.dataset.filePane = 'tree';
        treeContainer.scrollTop = treeScroll;
        const selected = treeContainer.querySelector<HTMLElement>('.tree-node.selected');
        if (selected) selected.tabIndex = 0;
        selected?.focus({ preventScroll: true });
      });
      browser.addEventListener('keydown', (event) => {
        if (
          event.key === 'Escape' &&
          browser.dataset.filePane === 'detail' &&
          !event.defaultPrevented &&
          !document.querySelector('.modal-overlay, .file-unsaved-overlay') &&
          !browser.querySelector('details[open]')
        ) {
          event.preventDefault();
          back.click();
        }
      });
      detail.insertBefore(back, previewContainer);
    }

    const selectFile = async (entry: FileTreeEntry, focus = false): Promise<boolean> => {
      navigators.get(sessionId)?.cancelPending();
      const request = beginFileOpen(sessionId);
      const sameFile =
        previewContainer.dataset.previewMode === 'file' &&
        previewContainer.dataset.selectedPath === entry.fullPath;
      if (
        (!sameFile && !(await confirmFileNavigation(previewContainer))) ||
        !isFileOpenCurrent(request)
      )
        return false;
      // Reopening the selected file is a presentation change: retain its draft and DOM.
      if (!sameFile) {
        renderPreview(previewContainer, entry, sessionId);
        previewContainer.dataset.selectedPath = entry.fullPath;
        detailScroll = [];
      }
      treeScroll = treeContainer.scrollTop;
      if (browser) browser.dataset.filePane = 'detail';
      if (focus) {
        previewContainer.tabIndex = -1;
        previewContainer.setAttribute('role', 'region');
        previewContainer.setAttribute('aria-label', t('fileViewer.modePreview'));
        previewContainer.focus({ preventScroll: true });
      }
      requestAnimationFrame(() => {
        for (const position of detailScroll) {
          position.element.scrollTop = position.top;
          position.element.scrollLeft = position.left;
        }
      });
      return true;
    };
    createTreeView(
      treeContainer,
      sessionId,
      selectFile,
      (entry) => {
        void navigators.get(sessionId)?.navigate(entry.fullPath);
      },
      async (result) => {
        const path = previewContainer.dataset.selectedPath;
        await navigators.get(sessionId)?.refresh();
        if (previewContainer.dataset.selectedPath !== path) return;
        if (!path || !['rename', 'move', 'delete'].includes(result.action)) return;
        const changed = result.items.find(
          (item) => item.success && item.sourcePath && filePathAffected(path, [item.sourcePath]),
        );
        if (!changed) return;
        clearPreview(previewContainer);
        delete previewContainer.dataset.selectedPath;
        const entry = changed.path ? getTreeEntry(sessionId, changed.path) : undefined;
        if (entry && !entry.isDirectory) {
          setTreeSelection(sessionId, entry.fullPath);
          await selectFile(entry);
        } else if (browser) browser.dataset.filePane = 'tree';
      },
    );

    if (browser) {
      browser.dataset.filePane = 'tree';
      const navigation = new BrowserNavigation(sessionId, {
        restoredExpansion: () => hasExpandedFolders(sessionId),
        previewDirectory: () => {
          const path = previewContainer.dataset.selectedPath;
          if (!path || browser.dataset.filePane !== 'detail') return null;
          const parts = parsePathBreadcrumbs(path);
          return parts[parts.length - 2]?.fullPath ?? null;
        },
        returnToFiles: () =>
          browser.querySelector<HTMLButtonElement>('.file-browser-back')?.click(),
        refilter: (path, data, signal) => applyTreeVisibility(sessionId, path, data, signal),
        confirm: () => confirmFileNavigation(previewContainer),
        file: async (entry) => {
          if (!(await selectFile(entry))) return false;
          revealTreeFile(sessionId, entry);
          return true;
        },
        apply: (path, data) => {
          applyTreeRoot(sessionId, path, data);
          if (previewContainer.dataset.previewMode === 'git-diff') {
            return;
          }
          clearPreview(previewContainer);
          delete previewContainer.dataset.selectedPath;
          const selected = getTreeSelection(sessionId);
          if (selected) {
            renderPreview(previewContainer, selected, sessionId);
            previewContainer.dataset.selectedPath = selected.fullPath;
          }
          detailScroll = [];
          browser.dataset.filePane = selected && !selected.isDirectory ? 'detail' : 'tree';
        },
      });
      navigators.set(sessionId, navigation);
      navigation.mount(browser);
      browser.addEventListener('paste', (event) => {
        navigation.pasteAddress(event);
      });

      // Close open toolbar dropdowns when clicking elsewhere in the file browser or pressing Escape.
      browser.addEventListener('pointerdown', (event) => {
        const target = event.target as Node | null;
        browser.querySelectorAll<HTMLDetailsElement>('details[open]').forEach((details) => {
          if (!target || !details.contains(target)) {
            details.open = false;
          }
        });
      });

      // Drag-and-drop file upload directly onto the file browser tree.
      let dragDepth = 0;
      const clearDropTarget = (): void => {
        dragDepth = 0;
        treeContainer.classList.remove('file-drop-active');
      };
      treeContainer.addEventListener('dragenter', (event) => {
        if (!event.dataTransfer?.types.includes('Files')) return;
        event.preventDefault();
        dragDepth += 1;
        treeContainer.classList.add('file-drop-active');
      });
      treeContainer.addEventListener('dragover', (event) => {
        if (!event.dataTransfer?.types.includes('Files')) return;
        event.preventDefault();
        event.dataTransfer.dropEffect = 'copy';
      });
      treeContainer.addEventListener('dragleave', () => {
        dragDepth = Math.max(0, dragDepth - 1);
        if (dragDepth === 0) treeContainer.classList.remove('file-drop-active');
      });
      treeContainer.addEventListener('drop', (event) => {
        if (!event.dataTransfer?.files.length) {
          clearDropTarget();
          return;
        }
        event.preventDefault();
        const dropped = event.dataTransfer.files;
        clearDropTarget();
        void navigation.uploadFiles(dropped);
      });
    }

    clearPreview(previewContainer);
  }

  const cwd = sessionCwds.get(sessionId) ?? $processStates.get()[sessionId]?.foregroundCwd ?? null;
  if (cwd) {
    sessionCwds.set(sessionId, cwd);
    const navigator = navigators.get(sessionId);
    if (navigator && (navigator.hasLocation || !navigator.busy)) {
      navigator.setCwd(cwd);
    }
  }
}

function setupTreeResize(panel: HTMLElement, tree: HTMLElement, sessionId: string): void {
  const layout = panel.querySelector<HTMLElement>('.file-browser-layout');
  if (!layout) return;
  const grip = document.createElement('div');
  grip.className = 'file-pane-resize-grip';
  grip.setAttribute('aria-label', t('fileBrowser.resizeTree'));
  tree.id = `file-tree-${sessionId}`;
  grip.setAttribute('aria-controls', tree.id);
  tree.after(grip);
  paneResizers.set(
    sessionId,
    resizeFilePane({
      panel: tree,
      grip,
      key: `tlbx-file-tree-width:${sessionId}`,
      defaultWidth: Math.max(360, Math.round(layout.clientWidth * 0.44)),
      responsiveDefault: () => Math.round(layout.clientWidth * 0.44),
      direction: 1,
      bounds: () => ({
        min: 220,
        max: Math.max(220, Math.min(900, layout.clientWidth - 420)),
        enabled: layout.clientWidth > 768,
      }),
      observe: [layout, tree],
    }),
  );
}

export function destroyFileBrowser(sessionId: string): void {
  paneResizers.get(sessionId)?.dispose();
  paneResizers.delete(sessionId);
  navigators.get(sessionId)?.dispose();
  navigators.delete(sessionId);
  const preview = previewContainers.get(sessionId);
  if (preview) clearPreview(preview);
  previewContainers.delete(sessionId);
  destroyTreeView(sessionId);
  initializedSessions.delete(sessionId);
  sessionCwds.delete(sessionId);
  try {
    localStorage.removeItem(`tlbx-file-tree-width:${sessionId}`);
    localStorage.removeItem(`tlbx-file-view:tree:${sessionId}`);
    localStorage.removeItem(`tlbx-file-view:directory:${sessionId}`);
  } catch {
    /* Ignore storage cleanup errors. */
  }
}
