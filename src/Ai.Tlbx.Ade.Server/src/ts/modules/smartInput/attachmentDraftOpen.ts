import { checkFilePaths, registerFilePaths } from '../../api/client';
import type { FilePathInfo } from '../../types';
import { beginFileOpen } from '../fileViewer/loadState';
import { t } from '../i18n';
import { showDropToast } from '../terminal';
import type { AppServerControlComposerDraftAttachment } from './appServerControlAttachments';

export async function openAppServerControlDraftAttachment(
  sessionId: string,
  attachment: AppServerControlComposerDraftAttachment,
  draft: readonly AppServerControlComposerDraftAttachment[],
): Promise<void> {
  const path = attachment.uploadedPath;
  if (!path) {
    showDropToast(t('fileViewer.fileNotFound'));
    return;
  }

  const request = beginFileOpen(sessionId);
  try {
    await registerFilePaths(sessionId, [path]);
    const { data } = await checkFilePaths([path], sessionId);
    const info = data?.results[path] as FilePathInfo | null | undefined;
    if (!info?.exists) {
      showDropToast(t('fileViewer.fileNotFound'));
      return;
    }

    const fileViewer = await import('../fileViewer');
    const images =
      attachment.kind === 'image'
        ? [
            ...new Set(
              draft.flatMap((item) =>
                item.kind === 'image' && item.uploadedPath ? [item.uploadedPath] : [],
              ),
            ),
          ]
        : [];
    await fileViewer.openFile(path, info, request, 'push', images);
  } catch {
    showDropToast(t('fileViewer.fileNotFound'));
  }
}
