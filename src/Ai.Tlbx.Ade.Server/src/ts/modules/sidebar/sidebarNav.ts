import type { MidTermSettingsPublic } from '../../api/types';
import { closeHistoryDropdown } from '../history';

export function syncSidebarNavButtons(settings: MidTermSettingsPublic | null | undefined): void {
  if (settings?.showBookmarks === false) {
    closeHistoryDropdown();
  }
}
