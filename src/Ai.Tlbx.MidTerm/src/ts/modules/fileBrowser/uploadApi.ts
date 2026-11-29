import { t } from '../i18n';

export interface UploadedFileEntry {
  name: string;
  path: string;
  size: number;
}

export interface FileUploadResult {
  directory: string;
  uploaded: UploadedFileEntry[];
  errors: string[];
}

export async function uploadFilesToDirectory(
  directory: string,
  sessionId: string,
  files: FileList | File[],
): Promise<FileUploadResult> {
  const list = Array.from(files);
  if (list.length === 0) {
    return { directory, uploaded: [], errors: [] };
  }
  const formData = new FormData();
  for (const file of list) {
    formData.append('files', file, file.name);
  }
  const params = new URLSearchParams({ directory, sessionId });
  const response = await fetch(`/api/files/upload?${params}`, {
    method: 'POST',
    body: formData,
  });
  if (!response.ok) {
    let message: string | null = null;
    try {
      const payload = (await response.json()) as { message?: unknown };
      if (typeof payload.message === 'string' && payload.message.trim()) {
        message = payload.message.trim();
      }
    } catch {
      /* Ignore parse failure. */
    }
    throw new Error(message ?? t('fileBrowser.uploadFailed'));
  }
  return (await response.json()) as FileUploadResult;
}
