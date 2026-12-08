import type { GitStatusResponse } from './types';
import { t } from '../i18n';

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
  subtitleEl: HTMLElement;
} {
  let titleRow = summaryEl.querySelector<HTMLElement>('.git-panel-summary-title-row');
  let titleEl = summaryEl.querySelector<HTMLElement>('.git-panel-summary-title');
  let pillsEl = summaryEl.querySelector<HTMLElement>('.git-panel-summary-pills');
  let subtitleEl = summaryEl.querySelector<HTMLElement>('.git-panel-summary-subtitle');

  if (!titleRow || !titleEl || !pillsEl || !subtitleEl) {
    summaryEl.replaceChildren();
    titleRow = document.createElement('div');
    titleRow.className = 'git-panel-summary-title-row';

    titleEl = document.createElement('span');
    titleEl.className = 'git-panel-summary-title';

    pillsEl = document.createElement('span');
    pillsEl.className = 'git-panel-summary-pills';

    titleRow.append(titleEl, pillsEl);

    subtitleEl = document.createElement('div');
    subtitleEl.className = 'git-panel-summary-subtitle';

    summaryEl.append(titleRow, subtitleEl);
  }

  return { titleEl, pillsEl, subtitleEl };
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
  const { titleEl, pillsEl, subtitleEl } = ensureSummaryNodes(summaryEl);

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

  if (status.repoRoot) {
    const normalized = status.repoRoot.replace(/\\/g, '/');
    const repoName =
      status.label || normalized.slice(normalized.lastIndexOf('/') + 1) || status.repoRoot;
    subtitleEl.hidden = false;
    if (subtitleEl.textContent !== repoName) subtitleEl.textContent = repoName;
    subtitleEl.title = status.repoRoot;
  } else {
    subtitleEl.hidden = true;
    subtitleEl.textContent = '';
  }
}
