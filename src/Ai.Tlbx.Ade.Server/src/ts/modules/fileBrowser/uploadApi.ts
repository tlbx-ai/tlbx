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

export interface FileUploadProgress {
  fileName: string;
  fileIndex: number;
  fileCount: number;
  uploadedBytes: number;
  totalBytes: number;
}

export interface FileUploadOptions {
  signal?: AbortSignal;
  onProgress?: (progress: FileUploadProgress) => void;
}

interface UploadInitResponse {
  uploadId: string;
  chunkSize: number;
}

const FALLBACK_CHUNK_SIZE = 4 * 1024 * 1024;

async function readErrorMessage(response: Response): Promise<string> {
  try {
    const payload = (await response.json()) as { message?: unknown };
    if (typeof payload.message === 'string' && payload.message.trim()) {
      return payload.message.trim();
    }
  } catch {
    /* Ignore parse failure. */
  }
  return t('fileBrowser.uploadFailed');
}

async function abortUploadSession(uploadId: string, sessionId: string): Promise<void> {
  const params = new URLSearchParams({ sessionId });
  try {
    await fetch(`/api/files/upload/${encodeURIComponent(uploadId)}?${params}`, {
      method: 'DELETE',
      keepalive: true,
    });
  } catch {
    /* Best-effort cleanup of abandoned upload session. */
  }
}

async function uploadSingleFile(
  directory: string,
  sessionId: string,
  file: File,
  onChunkUploaded: (fileBytesUploaded: number) => void,
  signal?: AbortSignal,
): Promise<UploadedFileEntry> {
  const sessionParams = new URLSearchParams({ sessionId });
  const initResponse = await fetch(`/api/files/upload/init?${sessionParams}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      directory,
      fileName: file.name,
      totalSize: file.size,
    }),
    signal: signal ?? null,
  });
  if (!initResponse.ok) {
    throw new Error(await readErrorMessage(initResponse));
  }

  const init = (await initResponse.json()) as UploadInitResponse;
  const uploadId = init.uploadId;
  const chunkSize =
    Number.isFinite(init.chunkSize) && init.chunkSize > 0 ? init.chunkSize : FALLBACK_CHUNK_SIZE;

  try {
    let offset = 0;
    while (offset < file.size) {
      const end = Math.min(offset + chunkSize, file.size);
      const slice = file.slice(offset, end);
      const chunkParams = new URLSearchParams({
        offset: String(offset),
        sessionId,
      });
      const chunkResponse = await fetch(
        `/api/files/upload/${encodeURIComponent(uploadId)}/chunk?${chunkParams}`,
        {
          method: 'PUT',
          headers: { 'Content-Type': 'application/octet-stream' },
          body: slice,
          signal: signal ?? null,
        },
      );
      if (!chunkResponse.ok) {
        throw new Error(await readErrorMessage(chunkResponse));
      }
      offset = end;
      onChunkUploaded(offset);
    }

    const completeResponse = await fetch(
      `/api/files/upload/${encodeURIComponent(uploadId)}/complete?${sessionParams}`,
      {
        method: 'POST',
        signal: signal ?? null,
      },
    );
    if (!completeResponse.ok) {
      throw new Error(await readErrorMessage(completeResponse));
    }
    if (file.size === 0) {
      onChunkUploaded(0);
    }
    return (await completeResponse.json()) as UploadedFileEntry;
  } catch (error) {
    void abortUploadSession(uploadId, sessionId);
    throw error;
  }
}

export async function uploadFilesToDirectory(
  directory: string,
  sessionId: string,
  files: FileList | File[],
  options?: FileUploadOptions,
): Promise<FileUploadResult> {
  const list = Array.from(files);
  if (list.length === 0) {
    return { directory, uploaded: [], errors: [] };
  }

  const totalBytes = list.reduce((sum, file) => sum + file.size, 0);
  const uploaded: UploadedFileEntry[] = [];
  const errors: string[] = [];
  let completedBytes = 0;

  for (let index = 0; index < list.length; index++) {
    const file = list[index];
    if (!file) continue;
    options?.onProgress?.({
      fileName: file.name,
      fileIndex: index,
      fileCount: list.length,
      uploadedBytes: completedBytes,
      totalBytes,
    });
    try {
      const entry = await uploadSingleFile(
        directory,
        sessionId,
        file,
        (fileBytes) => {
          options?.onProgress?.({
            fileName: file.name,
            fileIndex: index,
            fileCount: list.length,
            uploadedBytes: completedBytes + fileBytes,
            totalBytes,
          });
        },
        options?.signal,
      );
      uploaded.push(entry);
    } catch (reason: unknown) {
      if (options?.signal?.aborted) {
        throw reason;
      }
      const message = reason instanceof Error ? reason.message : t('fileBrowser.uploadFailed');
      errors.push(`${file.name}: ${message}`);
    }
    completedBytes += file.size;
  }

  return { directory, uploaded, errors };
}
