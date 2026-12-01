import { checkFilePaths, registerFilePaths } from '../../api/client';
import type { FilePathInfo } from '../../types';
import type { ImageAnnotationOptions } from '../fileViewer/imageAnnotationLayer';
import { t } from '../i18n';
import { showDropToast } from '../terminal';
import type { AppServerControlComposerDraftAttachment } from './appServerControlAttachments';

export async function openAppServerControlDraftAttachment(
  sessionId: string,
  attachment: AppServerControlComposerDraftAttachment,
  imageAnnotation?: ImageAnnotationOptions,
): Promise<void> {
  const path = attachment.uploadedPath;
  if (!path) {
    imageAnnotation?.closed?.();
    showDropToast(t('fileViewer.fileNotFound'));
    return;
  }

  try {
    await registerFilePaths(sessionId, [path]);
    const { data } = await checkFilePaths([path], sessionId);
    const info = data?.results[path] as FilePathInfo | null | undefined;
    if (!info?.exists) {
      imageAnnotation?.closed?.();
      showDropToast(t('fileViewer.fileNotFound'));
      return;
    }

    const fileViewer = await import('../fileViewer');
    await fileViewer.openFile(path, info, undefined, 'push', imageAnnotation);
  } catch {
    imageAnnotation?.closed?.();
    showDropToast(t('fileViewer.fileNotFound'));
  }
}
