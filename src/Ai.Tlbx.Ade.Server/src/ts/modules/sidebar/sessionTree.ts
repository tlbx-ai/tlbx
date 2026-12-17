import type { Session } from '../../types';

export interface HierarchicalSessionEntry<T extends { id: string; session: Session }> {
  entry: T;
  depth: number;
  childCount: number;
  isExpanded: boolean;
  isCompactChild: boolean;
}

function collectActiveAncestors<T extends { id: string; session: Session }>(
  byId: ReadonlyMap<string, T>,
  activeSessionId: string | null,
): Set<string> {
  const ancestors = new Set<string>();
  if (!activeSessionId || !byId.has(activeSessionId)) {
    return ancestors;
  }
  let cursor = byId.get(activeSessionId)?.session.parentSessionId ?? null;
  const seen = new Set<string>([activeSessionId]);
  while (cursor && !seen.has(cursor) && byId.has(cursor)) {
    seen.add(cursor);
    ancestors.add(cursor);
    cursor = byId.get(cursor)?.session.parentSessionId ?? null;
  }
  return ancestors;
}

export function filterSessionsWithAncestors<T extends { id: string; session: Session }>(
  entries: ReadonlyArray<T>,
  matches: (entry: T) => boolean,
): T[] {
  const byId = new Map<string, T>();
  for (const entry of entries) {
    byId.set(entry.id, entry);
  }
  const includedIds = new Set<string>();
  for (const entry of entries) {
    if (!matches(entry)) continue;
    includedIds.add(entry.id);
    let parentId = entry.session.parentSessionId;
    while (parentId && !includedIds.has(parentId) && byId.has(parentId)) {
      includedIds.add(parentId);
      parentId = byId.get(parentId)?.session.parentSessionId ?? null;
    }
  }
  return entries.filter((entry) => includedIds.has(entry.id));
}

export function buildHierarchicalSessionEntries<T extends { id: string; session: Session }>(
  entries: ReadonlyArray<T>,
  collapsedParentIds: ReadonlySet<string>,
  activeSessionId: string | null,
  forceExpandAll = false,
): HierarchicalSessionEntry<T>[] {
  const byId = new Map<string, T>();
  for (const entry of entries) {
    byId.set(entry.id, entry);
  }

  const childrenByParent = new Map<string, T[]>();
  const roots: T[] = [];
  for (const entry of entries) {
    const parentId = entry.session.parentSessionId;
    if (parentId && parentId !== entry.id && byId.has(parentId)) {
      const list = childrenByParent.get(parentId) ?? [];
      list.push(entry);
      childrenByParent.set(parentId, list);
    } else {
      roots.push(entry);
    }
  }

  const activeAncestors = collectActiveAncestors(byId, activeSessionId);
  const result: HierarchicalSessionEntry<T>[] = [];
  const handled = new Set<string>();

  function markSubtreeHandled(entryId: string): void {
    for (const child of childrenByParent.get(entryId) ?? []) {
      if (handled.has(child.id)) continue;
      handled.add(child.id);
      markSubtreeHandled(child.id);
    }
  }

  function visit(entry: T, depth: number): void {
    if (handled.has(entry.id)) return;
    handled.add(entry.id);

    const children = childrenByParent.get(entry.id) ?? [];
    const childCount = children.length;
    const isExpanded =
      childCount > 0 &&
      (forceExpandAll || activeAncestors.has(entry.id) || !collapsedParentIds.has(entry.id));

    result.push({
      entry,
      depth,
      childCount,
      isExpanded,
      isCompactChild: depth > 0 || entry.session.isBackground,
    });

    if (isExpanded) {
      for (const child of children) {
        visit(child, depth + 1);
      }
    } else {
      markSubtreeHandled(entry.id);
    }
  }

  for (const root of roots) {
    visit(root, 0);
  }
  for (const entry of entries) {
    if (!handled.has(entry.id)) {
      visit(entry, 0);
    }
  }

  return result;
}

export function syncSidebarSessionTreeChrome<T extends { id: string; session: Session }>(
  item: HTMLElement,
  tree: HierarchicalSessionEntry<T>,
  onToggleParent: (parentSessionId: string) => void,
): void {
  item.classList.toggle('session-item-background-child', tree.isCompactChild);
  if (tree.depth > 0) {
    item.style.setProperty('--session-tree-depth', String(tree.depth));
  } else {
    item.style.removeProperty('--session-tree-depth');
  }

  const titleRow = item.querySelector<HTMLElement>('.session-title-row');
  if (!titleRow) return;

  let toggleBtn = titleRow.querySelector<HTMLButtonElement>('.session-tree-toggle');
  if (tree.childCount === 0) {
    toggleBtn?.remove();
    return;
  }

  if (!toggleBtn) {
    toggleBtn = document.createElement('button');
    toggleBtn.type = 'button';
    toggleBtn.className = 'session-tree-toggle';
    toggleBtn.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      const sessionId = toggleBtn?.dataset.parentSessionId;
      if (sessionId) onToggleParent(sessionId);
    });
    titleRow.prepend(toggleBtn);
  }

  toggleBtn.dataset.parentSessionId = tree.entry.id;
  toggleBtn.classList.toggle('expanded', tree.isExpanded);
  toggleBtn.setAttribute('aria-expanded', tree.isExpanded ? 'true' : 'false');
  const label = tree.isExpanded
    ? `Collapse ${tree.childCount} sub-session${tree.childCount === 1 ? '' : 's'}`
    : `Expand ${tree.childCount} sub-session${tree.childCount === 1 ? '' : 's'}`;
  toggleBtn.title = label;
  toggleBtn.setAttribute('aria-label', label);
  toggleBtn.innerHTML =
    `<span class="session-tree-chevron" aria-hidden="true">${tree.isExpanded ? '▾' : '▸'}</span>` +
    `<span class="session-tree-count">${tree.childCount}</span>`;
}
