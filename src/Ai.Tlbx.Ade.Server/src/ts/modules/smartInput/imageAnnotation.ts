import { t } from '../i18n';

// An origin-local URL keeps the canvas exportable even in an opaque preview sandbox.
export async function loadAnnotationImageUrl(src: string, signal: AbortSignal): Promise<string> {
  signal.throwIfAborted();
  const response = await fetch(src, { signal });
  if (!response.ok) throw new Error(t('smartInput.richImageFailed'));
  const blob = await response.blob();
  signal.throwIfAborted();
  return URL.createObjectURL(blob);
}
