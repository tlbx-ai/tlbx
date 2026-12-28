import type { LaunchEntry } from '../history/historyDropdown';
import { removeHistoryEntry, reorderHistory } from '../history/historyApi';
import {
  deletePeerHistoryEntry,
  reorderPeerHistoryEntries,
  type ScopeBoxPeerInfo,
} from './launcherApi';
import { rememberBookmarkOrder } from './launcherCache';
import { LOCAL_TARGET_ID } from './launcherTargets';
import type { LauncherBookmarkItem } from './launcherRender';

export interface BookmarkPaneControllerOptions {
  bookmarksPaneEl: HTMLElement;
  collectAllBookmarkItems: () => LauncherBookmarkItem[];
  getLocalHistoryEntries: () => LaunchEntry[];
  setLocalHistoryEntries: (entries: LaunchEntry[]) => void;
  getScopeBoxPeers: () => ReadonlyArray<ScopeBoxPeerInfo>;
  remoteBookmarksByPeer: Map<string, LaunchEntry[]>;
  onOrderChanged: (orderedKeys: string[]) => void;
  onRenderBookmarks: () => void;
  onLaunchBookmark: (item: LauncherBookmarkItem) => void;
}

export function bindLauncherBookmarksPane(opts: BookmarkPaneControllerOptions): void {
  const { bookmarksPaneEl } = opts;
  let draggedKey: string | null = null;

  function clearDragIndicators(): void {
    for (const row of bookmarksPaneEl.querySelectorAll('.sl-bookmark-row')) {
      row.classList.remove('dragging', 'drag-over-above', 'drag-over-below');
    }
  }

  function applyOrder(newOrderedKeys: string[]): void {
    opts.onOrderChanged(newOrderedKeys);
    rememberBookmarkOrder(newOrderedKeys);

    const localOrderIds = newOrderedKeys
      .filter((key) => key.startsWith(`${LOCAL_TARGET_ID}:`))
      .map((key) => key.slice(LOCAL_TARGET_ID.length + 1));
    if (localOrderIds.length > 0) {
      const rank = new Map<string, number>();
      localOrderIds.forEach((id, idx) => rank.set(id, idx));
      const allLocal = opts.getLocalHistoryEntries();
      const starred = allLocal
        .filter((entry) => entry.isStarred)
        .sort((a, b) => (rank.get(a.id) ?? 9999) - (rank.get(b.id) ?? 9999));
      const unstarred = allLocal.filter((entry) => !entry.isStarred);
      const nextLocal = [...starred, ...unstarred];
      opts.setLocalHistoryEntries(nextLocal);
      void reorderHistory(nextLocal.map((entry) => entry.id)).catch(() => {});
    }

    for (const peer of opts.getScopeBoxPeers()) {
      const prefix = `peer:${peer.nodeId}:`;
      const peerOrderIds = newOrderedKeys
        .filter((key) => key.startsWith(prefix))
        .map((key) => key.slice(prefix.length));
      if (peerOrderIds.length === 0) continue;
      const existing = opts.remoteBookmarksByPeer.get(peer.nodeId);
      if (!existing || existing.length === 0) continue;
      const rank = new Map<string, number>();
      peerOrderIds.forEach((id, idx) => rank.set(id, idx));
      const starred = existing
        .filter((entry) => entry.isStarred)
        .sort((a, b) => (rank.get(a.id) ?? 9999) - (rank.get(b.id) ?? 9999));
      const unstarred = existing.filter((entry) => !entry.isStarred);
      const reordered = [...starred, ...unstarred];
      opts.remoteBookmarksByPeer.set(peer.nodeId, reordered);
      void reorderPeerHistoryEntries(
        peer.nodeId,
        reordered.map((entry) => entry.id),
      );
    }

    opts.onRenderBookmarks();
  }

  bookmarksPaneEl.addEventListener('dragstart', (event) => {
    const target = event.target as HTMLElement | null;
    if (target?.closest('[data-delete-bookmark-key]')) {
      event.preventDefault();
      return;
    }
    const row = target?.closest<HTMLElement>('.sl-bookmark-row[data-bookmark-key]');
    const key = row?.dataset.bookmarkKey;
    if (!row || !key) return;
    draggedKey = key;
    row.classList.add('dragging');
    if (event.dataTransfer) {
      event.dataTransfer.effectAllowed = 'move';
      event.dataTransfer.setData('text/plain', key);
    }
  });

  bookmarksPaneEl.addEventListener('dragover', (event) => {
    if (!draggedKey) return;
    const row = (event.target as HTMLElement | null)?.closest<HTMLElement>(
      '.sl-bookmark-row[data-bookmark-key]',
    );
    if (!row || row.dataset.bookmarkKey === draggedKey) return;
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'move';
    const rect = row.getBoundingClientRect();
    const placeAbove = event.clientY < rect.top + rect.height / 2;
    for (const other of bookmarksPaneEl.querySelectorAll('.sl-bookmark-row')) {
      if (other !== row) other.classList.remove('drag-over-above', 'drag-over-below');
    }
    row.classList.toggle('drag-over-above', placeAbove);
    row.classList.toggle('drag-over-below', !placeAbove);
  });

  bookmarksPaneEl.addEventListener('dragleave', (event) => {
    const row = (event.target as HTMLElement | null)?.closest<HTMLElement>('.sl-bookmark-row');
    if (row && !row.contains(event.relatedTarget as Node | null)) {
      row.classList.remove('drag-over-above', 'drag-over-below');
    }
  });

  bookmarksPaneEl.addEventListener('drop', (event) => {
    if (!draggedKey) return;
    const targetRow = (event.target as HTMLElement | null)?.closest<HTMLElement>(
      '.sl-bookmark-row[data-bookmark-key]',
    );
    const targetKey = targetRow?.dataset.bookmarkKey;
    const sourceKey = draggedKey;
    draggedKey = null;
    if (!targetRow || !targetKey || targetKey === sourceKey) {
      clearDragIndicators();
      return;
    }
    event.preventDefault();
    const placeAbove = targetRow.classList.contains('drag-over-above');
    const currentKeys = Array.from(
      bookmarksPaneEl.querySelectorAll<HTMLElement>('.sl-bookmark-row[data-bookmark-key]'),
    )
      .map((el) => el.dataset.bookmarkKey ?? '')
      .filter((k) => k.length > 0 && k !== sourceKey);
    const targetIndex = currentKeys.indexOf(targetKey);
    if (targetIndex < 0) {
      clearDragIndicators();
      return;
    }
    const insertIndex = placeAbove ? targetIndex : targetIndex + 1;
    currentKeys.splice(insertIndex, 0, sourceKey);
    clearDragIndicators();
    applyOrder(currentKeys);
  });

  bookmarksPaneEl.addEventListener('dragend', () => {
    draggedKey = null;
    clearDragIndicators();
  });

  bookmarksPaneEl.addEventListener('click', (event) => {
    const target = event.target as HTMLElement | null;
    const deleteBtn = target?.closest<HTMLElement>('[data-delete-bookmark-key]');
    const deleteKey = deleteBtn?.dataset.deleteBookmarkKey;
    if (deleteKey) {
      event.stopPropagation();
      const item = opts
        .collectAllBookmarkItems()
        .find((candidate) => `${candidate.originTargetId}:${candidate.entry.id}` === deleteKey);
      if (!item) return;
      const removePromise = item.peerNodeId
        ? deletePeerHistoryEntry(item.peerNodeId, item.entry.id)
        : removeHistoryEntry(item.entry.id);
      void removePromise
        .then(() => {
          if (item.peerNodeId) {
            const prev = opts.remoteBookmarksByPeer.get(item.peerNodeId) ?? [];
            opts.remoteBookmarksByPeer.set(
              item.peerNodeId,
              prev.filter((entry) => entry.id !== item.entry.id),
            );
          } else {
            opts.setLocalHistoryEntries(
              opts.getLocalHistoryEntries().filter((entry) => entry.id !== item.entry.id),
            );
          }
          opts.onRenderBookmarks();
        })
        .catch(() => {});
      return;
    }

    const launchBtnEl = target?.closest<HTMLElement>('[data-launch-bookmark-key]');
    const bookmarkKey = launchBtnEl?.dataset.launchBookmarkKey;
    if (!bookmarkKey) return;
    const item = opts
      .collectAllBookmarkItems()
      .find((candidate) => `${candidate.originTargetId}:${candidate.entry.id}` === bookmarkKey);
    if (!item) return;
    opts.onLaunchBookmark(item);
  });
}
