import type { GitStatusResponse } from './types';
import { t } from '../i18n';
import {
  createExternalLinkIcon,
  createGitRemoteProviderIcon,
  parseGitRemotePresentation,
} from './gitRemote';

interface PillSpec {
  className: string;
  text: string;
}

function summarySignature(s: GitStatusResponse): string {
  return [
    s.readState ?? '',
    s.branch,
    s.headHash ?? '',
    s.indexVersion ?? '',
    s.remoteName ?? '',
    s.remoteUrl ?? '',
    s.ahead,
    s.behind,
    s.stashCount,
    s.totalAdditions,
    s.totalDeletions,
    s.stagedCount ?? s.staged.length,
    s.modifiedCount ?? s.modified.length,
    s.untrackedCount ?? s.untracked.length,
    s.conflictedCount ?? s.conflicted.length,
  ].join('|');
}

export function hasSummaryChanged(
  current: GitStatusResponse | null,
  summary: GitStatusResponse,
): boolean {
  return !current || summarySignature(current) !== summarySignature(summary);
}

export function getTotalChangeCount(status: GitStatusResponse): number {
  return (
    (status.conflictedCount ?? status.conflicted.length) +
    (status.stagedCount ?? status.staged.length) +
    (status.modifiedCount ?? status.modified.length) +
    (status.untrackedCount ?? status.untracked.length)
  );
}

function ensureSummaryNodes(summaryEl: HTMLElement): {
  titleEl: HTMLElement;
  pillsEl: HTMLElement;
  metaRowEl: HTMLElement;
  subtitleEl: HTMLElement;
  remoteLinkEl: HTMLAnchorElement;
} {
  let titleRow = summaryEl.querySelector<HTMLElement>('.git-panel-summary-title-row');
  let titleEl = summaryEl.querySelector<HTMLElement>('.git-panel-summary-title');
  let pillsEl = summaryEl.querySelector<HTMLElement>('.git-panel-summary-pills');
  let metaRowEl = summaryEl.querySelector<HTMLElement>('.git-panel-summary-meta');
  let subtitleEl = summaryEl.querySelector<HTMLElement>('.git-panel-summary-subtitle');
  let remoteLinkEl = summaryEl.querySelector<HTMLAnchorElement>('.git-panel-remote-link');

  if (!titleRow || !titleEl || !pillsEl || !metaRowEl || !subtitleEl || !remoteLinkEl) {
    summaryEl.replaceChildren();
    titleRow = document.createElement('div');
    titleRow.className = 'git-panel-summary-title-row';

    titleEl = document.createElement('span');
    titleEl.className = 'git-panel-summary-title';

    pillsEl = document.createElement('span');
    pillsEl.className = 'git-panel-summary-pills';

    titleRow.append(titleEl, pillsEl);

    metaRowEl = document.createElement('div');
    metaRowEl.className = 'git-panel-summary-meta';

    subtitleEl = document.createElement('div');
    subtitleEl.className = 'git-panel-summary-subtitle';

    remoteLinkEl = document.createElement('a');
    remoteLinkEl.className = 'git-panel-remote-link';
    remoteLinkEl.target = '_blank';
    remoteLinkEl.rel = 'noopener noreferrer';
    remoteLinkEl.hidden = true;

    metaRowEl.append(subtitleEl, remoteLinkEl);
    summaryEl.append(titleRow, metaRowEl);
  }

  return { titleEl, pillsEl, metaRowEl, subtitleEl, remoteLinkEl };
}

function buildSummaryPills(status: GitStatusResponse): PillSpec[] {
  const conflictedCount = status.conflictedCount ?? status.conflicted.length;
  const changeCount = getTotalChangeCount(status);
  const pills: PillSpec[] = [];

  if (conflictedCount > 0) {
    pills.push({
      className: 'git-summary-pill git-summary-pill-danger',
      text: `!${conflictedCount}`,
    });
  }
  if (changeCount > 0) {
    pills.push({ className: 'git-summary-pill git-summary-pill-warn', text: `~${changeCount}` });
  }
  if (status.totalAdditions > 0 || status.totalDeletions > 0) {
    pills.push({
      className: 'git-summary-pill git-summary-pill-loc',
      text: `+${status.totalAdditions} -${status.totalDeletions}`,
    });
  }
  if (status.ahead > 0) pills.push({ className: 'git-summary-pill', text: `↑${status.ahead}` });
  if (status.behind > 0) pills.push({ className: 'git-summary-pill', text: `↓${status.behind}` });
  if (status.stashCount > 0) {
    pills.push({ className: 'git-summary-pill', text: `${t('git.stash')} ${status.stashCount}` });
  }
  if (pills.length === 0) {
    pills.push({ className: 'git-summary-pill git-summary-pill-clean', text: t('git.cleanShort') });
  }
  return pills;
}

export function patchSummaryElement(summaryEl: HTMLElement, status: GitStatusResponse): void {
  const { titleEl, pillsEl, metaRowEl, subtitleEl, remoteLinkEl } = ensureSummaryNodes(summaryEl);

  const branchText = status.branch || 'HEAD';
  if (titleEl.textContent !== branchText) titleEl.textContent = branchText;
  titleEl.title = branchText;

  const pillSpecs = buildSummaryPills(status);
  const pillsSignature = pillSpecs.map((p) => `${p.className}:${p.text}`).join('|');
  if (pillsEl.dataset.signature !== pillsSignature) {
    pillsEl.dataset.signature = pillsSignature;
    pillsEl.replaceChildren(
      ...pillSpecs.map((spec) => {
        const span = document.createElement('span');
        span.className = spec.className;
        span.textContent = spec.text;
        return span;
      }),
    );
  }

  let hasSubtitle = false;
  if (status.repoRoot) {
    const normalized = status.repoRoot.replace(/\\/g, '/');
    const repoName =
      status.label || normalized.slice(normalized.lastIndexOf('/') + 1) || status.repoRoot;
    subtitleEl.hidden = false;
    if (subtitleEl.textContent !== repoName) subtitleEl.textContent = repoName;
    subtitleEl.title = status.repoRoot;
    hasSubtitle = true;
  } else {
    subtitleEl.hidden = true;
    subtitleEl.textContent = '';
  }

  const remote = parseGitRemotePresentation(status.remoteUrl);
  if (remote) {
    const remoteSig = `${remote.provider}|${remote.href}|${remote.displayLabel}|${status.remoteName ?? ''}`;
    remoteLinkEl.hidden = false;
    if (remoteLinkEl.dataset.signature !== remoteSig) {
      remoteLinkEl.dataset.signature = remoteSig;
      remoteLinkEl.href = remote.href;
      const remoteNameSuffix = status.remoteName ? ` (${status.remoteName})` : '';
      const tooltip = `${remote.providerLabel}${remoteNameSuffix}: ${remote.href}`;
      remoteLinkEl.title = tooltip;
      remoteLinkEl.setAttribute('aria-label', tooltip);
      const labelSpan = document.createElement('span');
      labelSpan.className = 'git-panel-remote-label';
      labelSpan.textContent = remote.displayLabel;
      remoteLinkEl.replaceChildren(
        createGitRemoteProviderIcon(remote.provider),
        labelSpan,
        createExternalLinkIcon(),
      );
    }
  } else {
    remoteLinkEl.hidden = true;
    delete remoteLinkEl.dataset.signature;
    remoteLinkEl.removeAttribute('href');
    remoteLinkEl.replaceChildren();
  }

  metaRowEl.hidden = !hasSubtitle && !remote;
}
