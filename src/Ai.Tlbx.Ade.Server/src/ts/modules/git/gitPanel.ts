/**
 * Git Panel
 *
 * Lightweight, memory-efficient changed-files sidebar using keyed DOM
 * reconciliation. Clicking a file opens its lazy-loaded diff in the File Browser
 * without retaining full diffs or unbounded file lists in sidebar state/DOM.
 */

import type { GitFileEntry, GitStatusReadResult, GitStatusResponse } from './types';
import { fetchGitStatusResult } from './gitApi';
import { acceptGitRead, createGitReadUi, markGitReadFailure, type GitReadUi } from './gitReadState';
import { getTotalChangeCount, hasSummaryChanged, patchSummaryElement } from './gitPanelSummary';
import { fileStatusPresentation } from './fileStatus';
import { reconcileKeyedChildren } from '../../utils/domReconcile';
import { t } from '../i18n';
import { repositoryFilePath } from '../fileViewer/pathDetails';
import { openFolderInFileBrowser, openGitDiffInFileBrowser } from '../fileBrowser';

type SectionId = 'conflicts' | 'staged' | 'changes' | 'untracked';
type FileScope = 'worktree' | 'staged';

interface SectionModel {
  id: SectionId;
  title: string;
  scope: FileScope;
  files: GitFileEntry[];
  totalCount: number;
}

interface GitPanelState {
  sessionId: string;
  repoRoot?: string | undefined;
  container: HTMLElement;
  status: GitStatusResponse | null;
  read: GitReadUi;
  collapsedSections: Set<SectionId>;
  sectionLimits: Map<SectionId, number>;
  maxFilesRequested: number;
  activeFileKey: string | null;
  fetchController: AbortController | null;
  // Owned shell elements for in-place patching without HTML template rebuilding
  shellEl: HTMLElement | null;
  readStateEl: HTMLElement | null;
  summaryEl: HTMLElement | null;
  contentEl: HTMLElement | null;
  sectionsEl: HTMLElement | null;
  emptyEl: HTMLElement | null;
}

const INITIAL_SECTION_LIMIT = 100;
const SECTION_PAGE_STEP = 100;
const MAX_SERVER_FILES = 1000;

const panelStates = new Map<string, GitPanelState>();
// Only one panel may own a shared dock body, including while fetches are pending.
const activePanels = new WeakMap<HTMLElement, GitPanelState>();

if (typeof document !== 'undefined') {
  document.addEventListener('tlbx-locale-changed', () => {
    for (const state of panelStates.values()) {
      if (activePanels.get(state.container) !== state) continue;
      renderPanel(state);
    }
  });
}

function getPanelKey(sessionId: string, repoRoot?: string): string {
  return repoRoot ? `${sessionId}|${repoRoot}` : sessionId;
}

function hasGitRepoStatus(status: GitStatusResponse | null): status is GitStatusResponse {
  return Boolean(status && (status.repoRoot || status.branch));
}

function createPanelState(
  container: HTMLElement,
  sessionId: string,
  repoRoot?: string,
): GitPanelState {
  return {
    sessionId,
    repoRoot,
    container,
    status: null,
    read: createGitReadUi(),
    collapsedSections: new Set<SectionId>(),
    sectionLimits: new Map<SectionId, number>(),
    maxFilesRequested: INITIAL_SECTION_LIMIT * 2,
    activeFileKey: null,
    fetchController: null,
    shellEl: null,
    readStateEl: null,
    summaryEl: null,
    contentEl: null,
    sectionsEl: null,
    emptyEl: null,
  };
}

function disposePanelState(state: GitPanelState): void {
  state.fetchController?.abort();
  state.fetchController = null;
  state.status = null;
  state.activeFileKey = null;
  state.shellEl = null;
  state.readStateEl = null;
  state.summaryEl = null;
  state.contentEl = null;
  state.sectionsEl = null;
  state.emptyEl = null;
}

export function suspendGitPanel(container: HTMLElement): void {
  const state = activePanels.get(container);
  activePanels.delete(container);
  if (state) {
    panelStates.delete(getPanelKey(state.sessionId, state.repoRoot));
    disposePanelState(state);
  }
  container.replaceChildren();
}

export function updateGitStatus(sessionId: string, status: GitStatusResponse): void {
  const explicit = panelStates.get(getPanelKey(sessionId, status.repoRoot));
  const implicit = panelStates.get(sessionId);
  const match = implicit?.status?.repoRoot === status.repoRoot ? implicit : undefined;
  for (const state of new Set([explicit, match])) {
    if (!state) continue;
    const open = activePanels.get(state.container) === state;
    if (!open) continue;
    if (status.filesOmitted) {
      if (hasSummaryChanged(state.status, status)) {
        void refreshPanelRead(state);
      }
      continue;
    }
    state.read.sequence++;
    applyPanelRead(state, { ok: true, status });
  }
}

export async function refreshGitPanel(sessionId: string, repoRoot?: string): Promise<void> {
  const state = panelStates.get(getPanelKey(sessionId, repoRoot));
  if (state && activePanels.get(state.container) === state) {
    await refreshPanelRead(state, true);
  }
}

export function updateGitConnection(connected: boolean): void {
  for (const state of panelStates.values()) {
    if (activePanels.get(state.container) !== state) continue;
    if (connected) {
      void refreshPanelRead(state);
    } else {
      state.read.sequence++;
      state.fetchController?.abort();
      markGitReadFailure(state.read, state.status, t('git.offlineStatus'));
      renderPanel(state);
    }
  }
}

export function updateGitRepoBindings(sessionId: string, roots: string[]): void {
  for (const state of panelStates.values()) {
    if (state.sessionId !== sessionId || !state.repoRoot || roots.includes(state.repoRoot)) {
      continue;
    }
    if (activePanels.get(state.container) !== state) continue;
    state.read.sequence++;
    state.fetchController?.abort();
    markGitReadFailure(state.read, state.status, t('git.repositoryUnbound'));
    renderPanel(state);
  }
}

export async function renderGitPanelInto(
  container: HTMLElement,
  sessionId: string,
  repoRoot?: string,
): Promise<void> {
  const previous = activePanels.get(container);
  const key = getPanelKey(sessionId, repoRoot);
  if (previous && getPanelKey(previous.sessionId, previous.repoRoot) !== key) {
    panelStates.delete(getPanelKey(previous.sessionId, previous.repoRoot));
    disposePanelState(previous);
    container.replaceChildren();
  }

  let state = panelStates.get(key);
  if (!state) {
    state = createPanelState(container, sessionId, repoRoot);
    panelStates.set(key, state);
  } else {
    state.container = container;
    state.repoRoot = repoRoot;
  }

  activePanels.set(container, state);
  await refreshPanelRead(state);
}

export function destroyGitPanel(sessionId: string): void {
  for (const key of Array.from(panelStates.keys())) {
    if (key === sessionId || key.startsWith(`${sessionId}|`)) {
      const state = panelStates.get(key);
      if (state) {
        if (activePanels.get(state.container) === state) {
          activePanels.delete(state.container);
          state.container.replaceChildren();
        }
        disposePanelState(state);
      }
      panelStates.delete(key);
    }
  }
}

async function refreshPanelRead(state: GitPanelState, forceRefresh = false): Promise<void> {
  const sequence = ++state.read.sequence;
  state.fetchController?.abort();
  const controller = new AbortController();
  state.fetchController = controller;
  if (!state.status) {
    state.read.phase = 'loading';
    renderPanel(state);
  }

  const result = await fetchGitStatusResult(
    state.sessionId,
    state.repoRoot,
    state.maxFilesRequested,
    controller.signal,
    forceRefresh,
  );
  if (controller.signal.aborted || state.read.sequence !== sequence) return;
  if (activePanels.get(state.container) !== state) return;
  applyPanelRead(state, result);
}

function applyPanelRead(state: GitPanelState, result: GitStatusReadResult): void {
  state.status = acceptGitRead(state.read, result, state.status);
  renderPanel(state);
}

function ensureShell(state: GitPanelState): void {
  if (state.shellEl && state.shellEl.parentElement === state.container) return;

  const shellEl = document.createElement('div');
  shellEl.className = 'git-panel-shell git-panel-lightweight';

  const readStateEl = document.createElement('div');
  readStateEl.className = 'git-read-state-host';
  readStateEl.hidden = true;

  const summaryEl = document.createElement('div');
  summaryEl.className = 'git-panel-summary';
  summaryEl.hidden = true;

  const contentEl = document.createElement('div');
  contentEl.className = 'git-panel-content';

  const sectionsEl = document.createElement('div');
  sectionsEl.className = 'git-panel-sections';

  const emptyEl = document.createElement('div');
  emptyEl.className = 'git-panel-fill';
  emptyEl.hidden = true;

  contentEl.append(sectionsEl, emptyEl);
  shellEl.append(readStateEl, summaryEl, contentEl);
  state.container.replaceChildren(shellEl);

  state.shellEl = shellEl;
  state.readStateEl = readStateEl;
  state.summaryEl = summaryEl;
  state.contentEl = contentEl;
  state.sectionsEl = sectionsEl;
  state.emptyEl = emptyEl;
}

function patchReadStateBanner(host: HTMLElement, state: GitPanelState): void {
  const ui = state.read;
  if (ui.phase === 'ready' || ui.phase === 'no-repo') {
    delete host.dataset.phase;
    host.hidden = true;
    host.replaceChildren();
    return;
  }

  host.hidden = false;
  if (ui.phase === 'loading') {
    if (host.dataset.phase === 'loading') return;
    host.dataset.phase = 'loading';
    const banner = document.createElement('div');
    banner.className = 'git-read-state';
    banner.dataset.readState = 'loading';
    banner.setAttribute('role', 'status');
    banner.setAttribute('aria-live', 'polite');
    banner.textContent = t('git.loadingStatus');
    host.replaceChildren(banner);
    return;
  }

  host.dataset.phase = ui.phase;
  const banner = document.createElement('div');
  banner.className = 'git-read-state';
  banner.dataset.readState = ui.phase;
  banner.setAttribute('role', 'alert');

  const msg = document.createElement('span');
  msg.textContent = ui.message;
  banner.append(msg);

  if (ui.phase === 'stale') {
    const prev = document.createElement('span');
    prev.textContent =
      t('git.showingPreviousStatus') +
      (ui.lastReceived ? ` · ${new Date(ui.lastReceived).toLocaleTimeString()}` : '');
    banner.append(prev);
  }

  const retryBtn = document.createElement('button');
  retryBtn.type = 'button';
  retryBtn.className = 'git-action-button';
  retryBtn.textContent = t('git.retryStatus');
  retryBtn.addEventListener('click', () => {
    void refreshPanelRead(state);
  });
  banner.append(retryBtn);

  host.replaceChildren(banner);
}

function patchEmptyState(
  emptyEl: HTMLElement,
  mainText: string,
  hintText = '',
  clean = false,
): void {
  emptyEl.hidden = false;
  emptyEl.className = `git-panel-fill ${clean ? 'git-panel-clean' : 'git-panel-empty'}`;
  const key = `${mainText}|${hintText}`;
  if (emptyEl.dataset.emptyKey === key) return;
  emptyEl.dataset.emptyKey = key;

  const copy = document.createElement('div');
  copy.className = 'git-panel-empty-copy';
  const main = document.createElement('p');
  main.textContent = mainText;
  copy.append(main);
  if (hintText) {
    const hint = document.createElement('p');
    hint.className = 'git-panel-hint';
    hint.textContent = hintText;
    copy.append(hint);
  }
  emptyEl.replaceChildren(copy);
}

function tallyLoc(files: GitFileEntry[]): { add: number; del: number } {
  let add = 0;
  let del = 0;
  for (const file of files) {
    add += file.additions;
    del += file.deletions;
  }
  return { add, del };
}

function buildSections(status: GitStatusResponse): SectionModel[] {
  const sections: SectionModel[] = [];
  const conflictedTotal = status.conflictedCount ?? status.conflicted.length;
  const stagedTotal = status.stagedCount ?? status.staged.length;
  const modifiedTotal = status.modifiedCount ?? status.modified.length;
  const untrackedTotal = status.untrackedCount ?? status.untracked.length;

  if (conflictedTotal > 0) {
    sections.push({
      id: 'conflicts',
      title: t('git.conflicts'),
      scope: 'worktree',
      files: status.conflicted,
      totalCount: conflictedTotal,
    });
  }
  if (stagedTotal > 0) {
    sections.push({
      id: 'staged',
      title: t('git.stagedChanges'),
      scope: 'staged',
      files: status.staged,
      totalCount: stagedTotal,
    });
  }
  if (modifiedTotal > 0) {
    sections.push({
      id: 'changes',
      title: t('git.changes'),
      scope: 'worktree',
      files: status.modified,
      totalCount: modifiedTotal,
    });
  }
  if (untrackedTotal > 0) {
    sections.push({
      id: 'untracked',
      title: t('git.untracked'),
      scope: 'worktree',
      files: status.untracked,
      totalCount: untrackedTotal,
    });
  }
  return sections;
}

function renderPanel(state: GitPanelState): void {
  if (activePanels.get(state.container) !== state) return;
  ensureShell(state);

  const { shellEl, readStateEl, summaryEl, sectionsEl, emptyEl, status } = state;
  if (!shellEl || !readStateEl || !summaryEl || !sectionsEl || !emptyEl) return;

  shellEl.dataset.gitPhase = state.read.phase;
  patchReadStateBanner(readStateEl, state);

  if (!hasGitRepoStatus(status)) {
    summaryEl.hidden = true;
    sectionsEl.hidden = true;
    sectionsEl.replaceChildren();
    if (state.read.phase === 'no-repo') {
      patchEmptyState(emptyEl, t('git.notARepo'), t('git.notARepoHint'), false);
    } else {
      emptyEl.hidden = true;
    }
    return;
  }

  summaryEl.hidden = false;
  patchSummaryElement(summaryEl, status);

  const sections = buildSections(status);
  if (sections.length === 0 || getTotalChangeCount(status) === 0) {
    sectionsEl.hidden = true;
    sectionsEl.replaceChildren();
    patchEmptyState(emptyEl, t('git.workingTreeClean'), '', true);
    return;
  }

  emptyEl.hidden = true;
  sectionsEl.hidden = false;

  reconcileKeyedChildren<SectionModel, HTMLDivElement>(sectionsEl, sections, {
    key: (section) => section.id,
    create: (section) => createSectionElement(state, section),
    patch: (sectionEl, section) => {
      patchSectionElement(state, sectionEl, section);
    },
  });
}

function createSectionElement(state: GitPanelState, section: SectionModel): HTMLDivElement {
  const sectionEl = document.createElement('div');
  sectionEl.className = 'git-section';
  sectionEl.dataset.section = section.id;

  const headerBtn = document.createElement('button');
  headerBtn.type = 'button';
  headerBtn.className = 'git-section-header';
  headerBtn.addEventListener('click', () => {
    const id = sectionEl.dataset.section as SectionId;
    if (state.collapsedSections.has(id)) state.collapsedSections.delete(id);
    else state.collapsedSections.add(id);
    renderPanel(state);
  });

  const chevron = document.createElement('span');
  chevron.className = 'git-section-chevron';
  chevron.setAttribute('aria-hidden', 'true');

  const title = document.createElement('span');
  title.className = 'git-section-title';

  const count = document.createElement('span');
  count.className = 'git-section-count';

  const loc = document.createElement('span');
  loc.className = 'git-section-loc';
  const locAdd = document.createElement('span');
  locAdd.className = 'git-loc-add';
  const locDel = document.createElement('span');
  locDel.className = 'git-loc-del';
  loc.append(locAdd, document.createTextNode(' '), locDel);

  headerBtn.append(chevron, title, count, loc);

  const bodyEl = document.createElement('div');
  bodyEl.className = 'git-section-body';
  bodyEl.setAttribute('role', 'list');

  const listEl = document.createElement('div');
  listEl.className = 'git-file-list';

  const moreBtn = document.createElement('button');
  moreBtn.type = 'button';
  moreBtn.className = 'git-show-more-btn';
  moreBtn.hidden = true;
  moreBtn.addEventListener('click', () => {
    const id = sectionEl.dataset.section as SectionId;
    const currentLimit = state.sectionLimits.get(id) ?? INITIAL_SECTION_LIMIT;
    const nextLimit = currentLimit + SECTION_PAGE_STEP;
    state.sectionLimits.set(id, nextLimit);
    if (nextLimit > state.maxFilesRequested && state.maxFilesRequested < MAX_SERVER_FILES) {
      state.maxFilesRequested = Math.min(MAX_SERVER_FILES, nextLimit);
      void refreshPanelRead(state);
    } else {
      renderPanel(state);
    }
  });

  bodyEl.append(listEl, moreBtn);
  sectionEl.append(headerBtn, bodyEl);
  return sectionEl;
}

function patchSectionHeader(
  headerBtn: HTMLButtonElement,
  section: SectionModel,
  expanded: boolean,
): void {
  headerBtn.setAttribute('aria-expanded', String(expanded));

  const chevron = headerBtn.querySelector<HTMLElement>('.git-section-chevron');
  const titleEl = headerBtn.querySelector<HTMLElement>('.git-section-title');
  const countEl = headerBtn.querySelector<HTMLElement>('.git-section-count');
  const locEl = headerBtn.querySelector<HTMLElement>('.git-section-loc');

  if (chevron) chevron.textContent = expanded ? '\u25BE' : '\u25B8';
  if (titleEl && titleEl.textContent !== section.title) titleEl.textContent = section.title;
  const countText = String(section.totalCount);
  if (countEl && countEl.textContent !== countText) countEl.textContent = countText;

  if (!locEl) return;
  if (section.id === 'untracked') {
    locEl.hidden = true;
    return;
  }
  locEl.hidden = false;
  const loc = tallyLoc(section.files);
  const addEl = locEl.querySelector<HTMLElement>('.git-loc-add');
  const delEl = locEl.querySelector<HTMLElement>('.git-loc-del');
  const addText = `+${loc.add}`;
  const delText = `-${loc.del}`;
  if (addEl && addEl.textContent !== addText) addEl.textContent = addText;
  if (delEl && delEl.textContent !== delText) delEl.textContent = delText;
}

function patchSectionMoreButton(
  moreBtn: HTMLButtonElement,
  state: GitPanelState,
  section: SectionModel,
  visibleCount: number,
): void {
  const remaining = Math.max(0, section.totalCount - visibleCount);
  if (remaining <= 0) {
    moreBtn.hidden = true;
    moreBtn.disabled = false;
    return;
  }

  const canLoadMore =
    visibleCount < section.files.length || state.maxFilesRequested < MAX_SERVER_FILES;
  moreBtn.hidden = false;
  moreBtn.disabled = !canLoadMore;
  const label = canLoadMore
    ? `${t('fileViewer.loadMore')} (+${Math.min(SECTION_PAGE_STEP, remaining)} / ${remaining})`
    : `+${remaining}`;
  if (moreBtn.textContent !== label) moreBtn.textContent = label;
}

function patchSectionElement(
  state: GitPanelState,
  sectionEl: HTMLDivElement,
  section: SectionModel,
): void {
  const expanded = !state.collapsedSections.has(section.id);
  sectionEl.classList.toggle('git-section-expanded', expanded);

  const headerBtn = sectionEl.firstElementChild as HTMLButtonElement | null;
  const bodyEl = sectionEl.children[1] as HTMLDivElement | undefined;
  if (!headerBtn || !bodyEl) return;

  patchSectionHeader(headerBtn, section, expanded);
  bodyEl.hidden = !expanded;
  bodyEl.setAttribute('aria-label', section.title);

  const listEl = bodyEl.querySelector<HTMLElement>('.git-file-list');
  const moreBtn = bodyEl.querySelector<HTMLButtonElement>('.git-show-more-btn');
  if (!listEl || !moreBtn) return;

  if (!expanded) {
    if (listEl.childElementCount > 0) listEl.replaceChildren();
    moreBtn.hidden = true;
    return;
  }

  const limit = state.sectionLimits.get(section.id) ?? INITIAL_SECTION_LIMIT;
  const visibleFiles = section.files.slice(0, limit);
  const repoRoot = state.status?.repoRoot ?? state.repoRoot ?? '';

  reconcileKeyedChildren<GitFileEntry, HTMLButtonElement>(listEl, visibleFiles, {
    key: (file) => `${section.scope}:${file.path}`,
    create: () => createFileRowElement(state),
    patch: (rowEl, file) => {
      patchFileRowElement(state, rowEl, file, section.scope, repoRoot);
    },
  });

  patchSectionMoreButton(moreBtn, state, section, visibleFiles.length);
}

interface RowBinding {
  file: GitFileEntry;
  scope: FileScope;
  repoRoot: string;
}

const rowBindings = new WeakMap<HTMLButtonElement, RowBinding>();

function createFileRowElement(state: GitPanelState): HTMLButtonElement {
  const row = document.createElement('button');
  row.type = 'button';
  row.className = 'git-file-row';
  row.setAttribute('role', 'listitem');

  const pathWrap = document.createElement('span');
  pathWrap.className = 'git-file-row-path';

  const nameEl = document.createElement('span');
  nameEl.className = 'git-file-row-name';

  const dirEl = document.createElement('span');
  dirEl.className = 'git-file-row-dir';

  pathWrap.append(nameEl, dirEl);

  const locEl = document.createElement('span');
  locEl.className = 'git-file-loc';

  const badgeEl = document.createElement('span');
  badgeEl.className = 'git-file-indicator';
  badgeEl.setAttribute('role', 'img');

  row.append(pathWrap, locEl, badgeEl);

  row.addEventListener('click', () => {
    const binding = rowBindings.get(row);
    if (!binding) return;
    handleOpenFileDiff(state, binding);
  });

  return row;
}

function patchFileRowElement(
  state: GitPanelState,
  row: HTMLButtonElement,
  file: GitFileEntry,
  scope: FileScope,
  repoRoot: string,
): void {
  rowBindings.set(row, { file, scope, repoRoot });

  const fileKey = `${scope}:${file.path}`;
  row.classList.toggle('git-tree-file-selected', state.activeFileKey === fileKey);

  const fullPath = repositoryFilePath(repoRoot, file.path);
  if (row.title !== fullPath) row.title = fullPath;

  const slashIdx = file.path.lastIndexOf('/');
  const fileName = slashIdx >= 0 ? file.path.slice(slashIdx + 1) : file.path;
  const dirPath = slashIdx >= 0 ? file.path.slice(0, slashIdx) : '';

  const nameEl = row.querySelector<HTMLElement>('.git-file-row-name');
  const dirEl = row.querySelector<HTMLElement>('.git-file-row-dir');
  if (nameEl && nameEl.textContent !== fileName) nameEl.textContent = fileName;
  if (dirEl) {
    dirEl.hidden = !dirPath;
    if (dirEl.textContent !== dirPath) dirEl.textContent = dirPath;
  }

  const locEl = row.querySelector<HTMLElement>('.git-file-loc');
  if (locEl) {
    if (file.status === 'untracked') {
      const text = t('git.newFile');
      if (locEl.dataset.locKey !== text) {
        locEl.dataset.locKey = text;
        locEl.textContent = text;
      }
    } else {
      const locKey = `+${file.additions}|-${file.deletions}`;
      if (locEl.dataset.locKey !== locKey) {
        locEl.dataset.locKey = locKey;
        const addSpan = document.createElement('span');
        addSpan.className = 'git-loc-add';
        addSpan.textContent = `+${file.additions}`;
        const delSpan = document.createElement('span');
        delSpan.className = 'git-loc-del';
        delSpan.textContent = `-${file.deletions}`;
        locEl.replaceChildren(addSpan, document.createTextNode(' '), delSpan);
      }
    }
  }

  const badgeEl = row.querySelector<HTMLElement>('.git-file-indicator');
  if (badgeEl) {
    const presentation = fileStatusPresentation(file.status);
    if (presentation) {
      badgeEl.hidden = false;
      if (badgeEl.textContent !== presentation.letter) badgeEl.textContent = presentation.letter;
      badgeEl.dataset.gitStatus = presentation.status;
      badgeEl.title = presentation.label;
      badgeEl.setAttribute('aria-label', presentation.label);
    } else {
      badgeEl.hidden = true;
      badgeEl.textContent = '';
    }
  }
}

function handleOpenFileDiff(state: GitPanelState, binding: RowBinding): void {
  state.activeFileKey = `${binding.scope}:${binding.file.path}`;
  renderPanel(state);

  const dock = document.getElementById('git-dock');
  if (dock?.dataset.gitOverlay === 'true') {
    void import('./gitDock').then(({ closeGitDock }) => {
      closeGitDock();
    });
  }

  if (binding.file.path.endsWith('/')) {
    const dirPath = repositoryFilePath(binding.repoRoot, binding.file.path.slice(0, -1));
    void openFolderInFileBrowser(state.sessionId, dirPath);
    return;
  }

  void openGitDiffInFileBrowser(state.sessionId, {
    repoRoot: binding.repoRoot,
    path: binding.file.path,
    scope: binding.scope,
    status: binding.file.status,
    originalPath: binding.file.originalPath,
  });
}
