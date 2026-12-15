import type { Session } from '../../api/types';

export function isAdHocSession(session: Pick<Session, 'isAdHoc'>): boolean {
  if (typeof session.isAdHoc === 'boolean') {
    return session.isAdHoc;
  }

  return true;
}

export function resolveSessionLaunchOrigin(_session: Pick<Session, 'isAdHoc'>): 'adhoc' {
  return 'adhoc';
}

export function shouldShowAdHocBookmarkAction(
  session: Pick<Session, 'isAdHoc' | 'bookmarkId' | 'appServerControlOnly'>,
  machineId: string | null,
  showBookmarks: boolean,
  allowAdHocSessionBookmarks: boolean,
): boolean {
  if (!showBookmarks) {
    return false;
  }

  if (!isAdHocSession(session)) {
    return false;
  }

  if (machineId !== null && session.appServerControlOnly) {
    return false;
  }

  return allowAdHocSessionBookmarks || !!session.bookmarkId?.trim();
}
