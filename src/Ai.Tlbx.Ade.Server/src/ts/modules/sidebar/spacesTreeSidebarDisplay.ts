import type { Session } from '../../types';
import { isDesktopWorkspaceVisible } from './desktop';
import { dom } from '../../state';
import { getSessionHarnessChipLabel } from '../sessionSurface';
import { getSessionDisplayInfo } from './sessionList';

interface SidebarSessionStructuralClassState {
  active: boolean;
  reorderable: boolean;
  child: boolean;
  inLayout: boolean;
}

export function syncSidebarSessionStructuralClasses(
  item: HTMLElement,
  state: SidebarSessionStructuralClassState,
): void {
  // The keyed row owns transient interaction classes (menu/drag). Update only
  // the structural classes derived from session state so hot patches preserve them.
  item.classList.add('session-item', 'two-line', 'spaces-tree-session-item');
  item.tabIndex = 0;
  item.classList.toggle('active', state.active && !isDesktopWorkspaceVisible());
  item.classList.toggle('spaces-tree-session-item-reorderable', state.reorderable);
  item.classList.toggle('tmux-child', state.child);
  item.classList.toggle('in-layout', state.inLayout);
}

export function syncSidebarSessionDisplayText(session: Session): boolean {
  const host = dom.sessionList;
  if (!host) {
    return false;
  }

  const items = Array.from(
    host.querySelectorAll<HTMLElement>('.session-item[data-session-id]'),
  ).filter((item) => item.dataset.sessionId === session.id);

  if (items.length === 0) {
    return true;
  }

  const displayInfo = getSessionDisplayInfo(session);
  const chipLabel = getSessionHarnessChipLabel(session);
  const primaryTitle = normalizeSessionText(session.topic) ?? displayInfo.primary;

  for (const item of items) {
    const title = item.querySelector<HTMLElement>('.session-title');
    const titleRow = item.querySelector<HTMLElement>('.session-title-row');
    if (!title || !titleRow) {
      return false;
    }

    let chip = titleRow.querySelector<HTMLElement>('.session-harness-chip');
    if (!chip) {
      chip = document.createElement('span');
      chip.className = 'session-harness-chip';
      titleRow.appendChild(chip);
    } else if (chip !== titleRow.lastElementChild) {
      titleRow.appendChild(chip);
    }
    if (chip.textContent !== chipLabel) {
      chip.textContent = chipLabel;
    }

    if (title.textContent !== primaryTitle) {
      title.textContent = primaryTitle;
    }
    if (title.title !== primaryTitle) {
      title.title = primaryTitle;
    }

    item.querySelector<HTMLElement>('.session-subtitle')?.remove();
    item.querySelector<HTMLElement>('.session-topic')?.remove();

    if (session.notes !== undefined) {
      syncSidebarSessionNotes(item, session.notes);
    }
  }

  return true;
}

function syncSidebarSessionNotes(item: HTMLElement, value: string | null | undefined): void {
  const notes = normalizeSessionText(value);
  const notesInput = item.querySelector<HTMLTextAreaElement>('.session-notes-input');
  if (notesInput && document.activeElement !== notesInput && notesInput.value !== (notes ?? '')) {
    notesInput.value = notes ?? '';
  }
  item
    .querySelector<HTMLButtonElement>('.session-notes-toggle')
    ?.classList.toggle('has-notes', notes !== null);
}

function normalizeSessionText(value: string | null | undefined): string | null {
  const normalized = value?.trim();
  return normalized ? normalized : null;
}

export function syncSidebarActiveSessionState(activeSessionId: string | null): boolean {
  const host = dom.sessionList;
  if (!host) {
    return false;
  }

  const items = host.querySelectorAll<HTMLElement>('.session-item[data-session-id]');
  for (const item of items) {
    const isActive = !isDesktopWorkspaceVisible() && item.dataset.sessionId === activeSessionId;
    item.classList.toggle('active', isActive);
    item.setAttribute('aria-current', isActive ? 'true' : 'false');
  }

  return true;
}
