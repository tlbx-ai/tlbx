/**
 * History Module
 *
 * Exports command history functionality.
 * Backend-persisted via /api/history endpoints.
 */

export {
  initHistoryDropdown,
  toggleHistoryDropdown,
  openHistoryDropdown,
  closeHistoryDropdown,
  refreshHistory,
  type LaunchEntry,
} from './historyDropdown';

export {
  fetchHistory,
  fetchPeerHistory,
  toggleStar,
  removeHistoryEntry,
  createHistoryEntry,
  createPeerHistoryEntry,
  patchPeerHistoryEntry,
} from './historyApi';
export { animateBookmarkSaveSuccess, getBookmarkSurfaceType } from './bookmarkSession';
export {
  closeSessionInputHistoryMenu,
  initSessionInputHistoryMenus,
  toggleSessionInputHistoryMenu,
} from './sessionInputHistoryMenu';
