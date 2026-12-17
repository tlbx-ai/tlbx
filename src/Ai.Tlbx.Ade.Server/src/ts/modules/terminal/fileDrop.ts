/**
 * File Drop Module
 *
 * Handles drag-and-drop file uploads and clipboard image paste.
 * Files are uploaded to the server and the resulting path is inserted into the terminal.
 */

import { requireNativeAgentConsent } from '../appServerControl/nativeAiConsent';
import { $activeSessionId } from '../../stores';
import type { AppServerControlAttachmentReference } from '../../api/types';
import {
  createAppServerControlTurnRequest,
  isAppServerControlActiveSession,
  submitAppServerControlTurn,
} from '../appServerControl/input';
import { isSessionDragActive } from '../sidebar/sessionDrag';
import { pasteToTerminal } from './manager';
import { sanitizeTerminalPasteContent } from './terminalPaste';
import { t } from '../i18n';
import { createLogger } from '../logging';

const log = createLogger('fileDrop');

// =============================================================================
// Constants
// =============================================================================

const TEXT_FILE_SIZE_LIMIT = 40 * 1024; // 40KB
const LONG_TRANSFER_TEXT_THRESHOLD = 1024;
const TRANSFER_OVERLAY_CLASS = 'terminal-transfer-active';

const IMAGE_EXTENSIONS = new Set([
  '.png',
  '.jpg',
  '.jpeg',
  '.gif',
  '.bmp',
  '.webp',
  '.svg',
  '.ico',
  '.tiff',
  '.tif',
  '.heic',
  '.heif',
  '.avif',
]);

const REJECTED_EXTENSIONS = new Set([
  // Documents
  '.pdf',
  '.doc',
  '.docx',
  '.xls',
  '.xlsx',
  '.ppt',
  '.pptx',
  '.odt',
  '.ods',
  '.odp',
  '.rtf',
  // Executables/binaries
  '.exe',
  '.dll',
  '.so',
  '.dylib',
  '.app',
  '.msi',
  '.deb',
  '.rpm',
  '.dmg',
  '.iso',
  // Archives
  '.zip',
  '.tar',
  '.gz',
  '.7z',
  '.rar',
  '.bz2',
  '.xz',
  '.tgz',
  // Binary data
  '.bin',
  '.dat',
  '.db',
  '.sqlite',
  '.sqlite3',
  // Media (non-image)
  '.mp3',
  '.mp4',
  '.wav',
  '.avi',
  '.mov',
  '.mkv',
  '.flac',
  '.ogg',
  '.webm',
]);

export type ClipboardPasteResult = 'image' | 'text' | 'none' | 'unavailable';

export interface ClipboardPasteContext {
  foregroundName?: string | null;
  foregroundCommandLine?: string | null;
}

interface ClipboardImageData {
  blob: Blob;
  type: string;
}

interface TransferOverlayController {
  setLabel: (label: string) => void;
  close: () => void;
}

interface FileDropProcessingState {
  uploadedPaths: string[];
  appServerControlAttachments: AppServerControlAttachmentReference[];
  textSnippets: string[];
}

// =============================================================================
// Helper Functions
// =============================================================================

function getFileExtension(filename: string): string {
  const lastDot = filename.lastIndexOf('.');
  return lastDot >= 0 ? filename.slice(lastDot).toLowerCase() : '';
}

function isImageFile(filename: string): boolean {
  return IMAGE_EXTENSIONS.has(getFileExtension(filename));
}

function isRejectedFile(filename: string): boolean {
  return REJECTED_EXTENSIONS.has(getFileExtension(filename));
}

export function showDropToast(message: string, sticky = false): void {
  const existing = document.querySelector('.drop-toast');
  if (existing) existing.remove();

  const toast = document.createElement('div');
  toast.className = 'drop-toast error';
  if (sticky) toast.classList.add('sticky');
  toast.textContent = message;
  document.body.appendChild(toast);

  if (sticky) {
    toast.addEventListener('click', () => {
      toast.classList.add('hiding');
      setTimeout(() => {
        toast.remove();
      }, 300);
    });
  } else {
    setTimeout(() => {
      toast.classList.add('hiding');
      setTimeout(() => {
        toast.remove();
      }, 300);
    }, 3000);
  }
}

function showHttpsRequiredToast(): void {
  const existing = document.querySelector('.drop-toast');
  if (existing) existing.remove();

  const toast = document.createElement('div');
  toast.className = 'drop-toast error sticky https-warning';

  const icon = document.createElement('span');
  icon.className = 'toast-icon';
  icon.textContent = '🔒';

  const content = document.createElement('div');
  content.className = 'toast-content';

  const title = document.createElement('div');
  title.className = 'toast-title';
  title.textContent = t('fileDrop.httpsRequired');

  const desc = document.createElement('div');
  desc.className = 'toast-desc';
  desc.textContent = t('fileDrop.browserBlocks');

  const link = document.createElement('a');
  link.href = '/trust';
  link.className = 'toast-link';
  link.textContent = t('fileDrop.trustCertificate');

  content.appendChild(title);
  content.appendChild(desc);
  content.appendChild(link);

  const close = document.createElement('button');
  close.className = 'toast-close';
  close.innerHTML = '&times;';
  close.addEventListener('click', (e) => {
    e.stopPropagation();
    toast.classList.add('hiding');
    setTimeout(() => {
      toast.remove();
    }, 300);
  });

  toast.appendChild(icon);
  toast.appendChild(content);
  toast.appendChild(close);
  document.body.appendChild(toast);
}

function getTerminalContainer(sessionId: string): HTMLElement | null {
  const container = document.getElementById(`terminal-${sessionId}`);
  return container instanceof HTMLElement ? container : null;
}

function ensureTransferOverlay(container: HTMLElement): HTMLElement {
  let overlay = container.querySelector<HTMLElement>('.terminal-transfer-overlay');
  if (overlay) {
    return overlay;
  }

  overlay = document.createElement('div');
  overlay.className = 'terminal-transfer-overlay';
  overlay.setAttribute('aria-hidden', 'true');

  const spinner = document.createElement('div');
  spinner.className = 'terminal-transfer-spinner';

  const label = document.createElement('div');
  label.className = 'terminal-transfer-label';

  overlay.appendChild(spinner);
  overlay.appendChild(label);
  container.appendChild(overlay);
  return overlay;
}

function showTransferOverlay(sessionId: string, initialLabel: string): TransferOverlayController {
  const container = getTerminalContainer(sessionId);
  if (!container) {
    return {
      setLabel: () => {},
      close: () => {},
    };
  }

  const overlay = ensureTransferOverlay(container);
  const label = overlay.querySelector<HTMLElement>('.terminal-transfer-label');
  const nextCount = Number(container.dataset.transferCount ?? '0') + 1;
  container.dataset.transferCount = String(nextCount);
  container.classList.add(TRANSFER_OVERLAY_CLASS);

  const setLabel = (text: string): void => {
    if (label) {
      label.textContent = text;
    }
  };

  setLabel(initialLabel);

  return {
    setLabel,
    close: () => {
      const currentCount = Number(container.dataset.transferCount ?? '1');
      const next = Math.max(0, currentCount - 1);
      if (next === 0) {
        delete container.dataset.transferCount;
        container.classList.remove(TRANSFER_OVERLAY_CLASS);
      } else {
        container.dataset.transferCount = String(next);
      }
    },
  };
}

async function readFileAsText(file: File): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => {
      resolve(reader.result as string);
    };
    reader.onerror = () => {
      reject(reader.error ?? new Error('FileReader failed'));
    };
    reader.readAsText(file);
  });
}

/**
 * Sanitize pasted content to:
 * 1. Normalize line endings (CRLF/CR → LF) to prevent interleaved empty lines
 * 2. Strip all escape sequences to prevent "appears then deleted" bugs
 * 3. Remove BPM markers to prevent paste escape attacks
 *
 * BPM markers are re-added by pasteToTerminal() after sanitization.
 */
export function sanitizeCopyContent(text: string): string {
  const lines = text.split('\n');
  const trimmed = lines.map((line) => line.trimEnd());
  const minIndent = trimmed.reduce((min, line) => {
    if (line.length === 0) return min;
    const indent = line.match(/^(\s*)/)?.[0].length ?? 0;
    return Math.min(min, indent);
  }, Infinity);
  if (minIndent > 0 && minIndent < Infinity) {
    return trimmed.map((line) => (line.length > 0 ? line.slice(minIndent) : line)).join('\n');
  }
  return trimmed.join('\n');
}

export function sanitizePasteContent(text: string): string {
  return sanitizeTerminalPasteContent(text);
}

/**
 * Upload a file to the server for the given session
 */
export async function uploadFile(
  sessionId: string,
  file: File,
  source: 'clipboard' | 'fileDrop' | 'upload' = 'upload',
): Promise<string | null> {
  if (isAppServerControlActiveSession(sessionId)) {
    try {
      await requireNativeAgentConsent(sessionId);
    } catch {
      return null;
    }
  }
  const formData = new FormData();
  formData.append('file', file);

  try {
    const query = new URLSearchParams({ source });
    const response = await fetch(
      `/api/sessions/${encodeURIComponent(sessionId)}/upload?${query.toString()}`,
      {
        method: 'POST',
        body: formData,
      },
    );

    if (!response.ok) {
      if (response.status === 401) {
        showDropToast(t('fileDrop.uploadFailedAuth'));
      } else if (response.status === 404) {
        showDropToast(t('fileDrop.uploadFailedSession'));
      } else {
        showDropToast(`${t('fileDrop.uploadFailed')}: ${response.status}`);
      }
      return null;
    }

    const result: unknown = await response.json();
    if (typeof result === 'object' && result !== null && 'path' in result) {
      const maybePath = result.path;
      return typeof maybePath === 'string' ? maybePath : null;
    }
    return null;
  } catch (_error) {
    showDropToast(t('fileDrop.uploadFailedNetwork'));
    return null;
  }
}

function buildClipboardImageFile(imageData: ClipboardImageData): File {
  const ext = imageData.type === 'image/png' ? '.png' : '.jpg';
  const ts = new Date().toISOString().replace(/[:.]/g, '-');
  return new File([imageData.blob], `clipboard_${ts}${ext}`, { type: imageData.type });
}

async function readClipboardImageData(): Promise<ClipboardImageData | null> {
  if (
    typeof navigator.clipboard === 'undefined' ||
    typeof navigator.clipboard.read !== 'function'
  ) {
    return null;
  }

  const items = await navigator.clipboard.read();
  for (const item of items) {
    const imageType = item.types.find((t) => t.startsWith('image/'));
    if (!imageType) continue;
    const blob = await item.getType(imageType);
    return { blob, type: imageType };
  }

  return null;
}

async function pasteClipboardText(sessionId: string): Promise<ClipboardPasteResult> {
  try {
    const text = await navigator.clipboard.readText();
    if (text) {
      const sanitized = sanitizePasteContent(text);
      if (sanitized.length > LONG_TRANSFER_TEXT_THRESHOLD) {
        const overlay = showTransferOverlay(sessionId, t('fileDrop.transferringText'));
        try {
          await pasteToTerminal(sessionId, sanitized);
        } finally {
          overlay.close();
        }
      } else {
        await pasteToTerminal(sessionId, sanitized);
      }
      return 'text';
    }
  } catch {
    showDropToast(t('fileDrop.clipboardUseKeyboard'));
    return 'unavailable';
  }

  return 'none';
}

export async function pasteClipboardImageAsPath(
  sessionId: string,
  imageData: ClipboardImageData,
): Promise<ClipboardPasteResult> {
  const overlay = showTransferOverlay(sessionId, t('fileDrop.uploadingToTerminal'));
  const file = imageData.blob instanceof File ? imageData.blob : buildClipboardImageFile(imageData);
  try {
    const path = await uploadFile(sessionId, file, 'clipboard');
    if (!path) {
      return 'unavailable';
    }

    overlay.setLabel(t('fileDrop.transferringToTerminal'));
    await pasteToTerminal(sessionId, sanitizePasteContent(path), true, 'uploadPath');
    return 'image';
  } finally {
    overlay.close();
  }
}

type ComposerFileDropHandler = (sessionId: string, files: readonly File[]) => Promise<boolean>;

let composerFileDropHandler: ComposerFileDropHandler | null = null;

/**
 * Registers the composer-backed file drop handler so dropped files trigger the
 * unified upload workflow and appear as attachment chips.
 */
export function registerComposerFileDropHandler(handler: ComposerFileDropHandler | null): void {
  composerFileDropHandler = handler;
}

/**
 * Handle file drop - routes to the composer upload workflow when available (ACP
 * sessions and TUI sessions with Smart Input), otherwise uploads/pastes directly
 * into the terminal.
 */
export async function handleFileDrop(files: FileList, targetSessionId?: string): Promise<void> {
  const activeId = targetSessionId || $activeSessionId.get();
  if (!activeId || files.length === 0) return;

  const fileList = Array.from(files);
  if (composerFileDropHandler) {
    const handled = await composerFileDropHandler(activeId, fileList);
    if (handled) {
      return;
    }
  }

  const appServerControlActive = isAppServerControlActiveSession(activeId);
  const needsUpload = fileList.some((file) => isImageFile(file.name) || isRejectedFile(file.name));
  const needsLongTextTransfer = fileList.some(
    (file) =>
      !isImageFile(file.name) &&
      !isRejectedFile(file.name) &&
      file.size > LONG_TRANSFER_TEXT_THRESHOLD,
  );
  const overlay =
    needsUpload || needsLongTextTransfer
      ? showTransferOverlay(
          activeId,
          needsUpload
            ? t(
                appServerControlActive
                  ? 'fileDrop.uploadingToAppServerControl'
                  : 'fileDrop.uploadingToTerminal',
              )
            : t(
                appServerControlActive
                  ? 'fileDrop.transferringTextAppServerControl'
                  : 'fileDrop.transferringText',
              ),
        )
      : null;
  const state: FileDropProcessingState = {
    uploadedPaths: [],
    appServerControlAttachments: [],
    textSnippets: [],
  };

  try {
    for (const file of fileList) {
      await processDroppedFile(file, activeId, appServerControlActive, overlay, state);
    }

    if (appServerControlActive) {
      await flushAppServerControlDropState(activeId, overlay, state);
      return;
    }

    await flushTerminalDropUploads(activeId, overlay, state.uploadedPaths);
  } finally {
    overlay?.close();
  }
}

async function processDroppedFile(
  file: File,
  sessionId: string,
  appServerControlActive: boolean,
  overlay: TransferOverlayController | null,
  state: FileDropProcessingState,
): Promise<void> {
  if (isImageFile(file.name)) {
    await uploadDroppedFile(file, sessionId, appServerControlActive, 'image', state);
    return;
  }

  if (isRejectedFile(file.name)) {
    await uploadDroppedFile(file, sessionId, appServerControlActive, 'file', state);
    return;
  }

  await processDroppedTextFile(file, sessionId, appServerControlActive, overlay, state);
}

async function uploadDroppedFile(
  file: File,
  sessionId: string,
  appServerControlActive: boolean,
  kind: AppServerControlAttachmentReference['kind'],
  state: FileDropProcessingState,
): Promise<void> {
  const path = await uploadFile(sessionId, file, 'fileDrop');
  if (!path) {
    return;
  }

  state.uploadedPaths.push(path);
  if (!appServerControlActive) {
    return;
  }

  state.appServerControlAttachments.push({
    kind,
    path,
    mimeType: file.type || null,
    displayName: file.name,
  });
}

async function processDroppedTextFile(
  file: File,
  sessionId: string,
  appServerControlActive: boolean,
  overlay: TransferOverlayController | null,
  state: FileDropProcessingState,
): Promise<void> {
  if (file.size > TEXT_FILE_SIZE_LIMIT) {
    showDropToast(`${t('fileDrop.fileTooLarge')}: ${file.name}`);
    return;
  }

  try {
    const content = await readFileAsText(file);
    const sanitized = sanitizePasteContent(content);
    if (appServerControlActive) {
      state.textSnippets.push(`File "${file.name}":\n${sanitized}`);
      return;
    }

    overlay?.setLabel(t('fileDrop.transferringText'));
    await pasteToTerminal(sessionId, sanitized, false);
  } catch {
    log.error(() => `Failed to read file: ${file.name}`);
    showDropToast(`${t('fileDrop.failedToRead')}: ${file.name}`);
  }
}

async function flushAppServerControlDropState(
  sessionId: string,
  overlay: TransferOverlayController | null,
  state: FileDropProcessingState,
): Promise<void> {
  const promptText = state.textSnippets.join('\n\n').trim();
  if (promptText.length === 0 && state.appServerControlAttachments.length === 0) {
    return;
  }

  overlay?.setLabel(t('fileDrop.transferringToAppServerControl'));
  await submitAppServerControlTurn(
    sessionId,
    createAppServerControlTurnRequest(promptText, state.appServerControlAttachments, sessionId),
  );
}

async function flushTerminalDropUploads(
  sessionId: string,
  overlay: TransferOverlayController | null,
  uploadedPaths: string[],
): Promise<void> {
  if (uploadedPaths.length === 0) {
    return;
  }

  overlay?.setLabel(t('fileDrop.transferringToTerminal'));
  const joined = sanitizePasteContent(uploadedPaths.join(' '));
  await pasteToTerminal(sessionId, joined, true, 'uploadPath');
}

function isFileDragEvent(e: DragEvent): boolean {
  if (isSessionDragActive()) return false;
  const types = e.dataTransfer?.types;
  return Boolean(types && Array.from(types).includes('Files'));
}

/**
 * Set up full-area drag-and-drop file upload handlers for a session container
 * (works for both terminal TUI containers and ACP agent view panels).
 */
export function setupFileDrop(container: HTMLElement, targetSessionId?: string): void {
  container.classList.add('session-file-dropzone');
  container.dataset.dropText = t('fileDrop.dropToUpload');
  if (targetSessionId) {
    container.dataset.sessionId = targetSessionId;
  }
  if (container.dataset.fileDropBound === 'true') {
    return;
  }
  container.dataset.fileDropBound = 'true';

  let dragDepth = 0;

  const clearDragState = (): void => {
    dragDepth = 0;
    container.classList.remove('drag-over');
  };

  container.addEventListener('dragenter', (e) => {
    if (!isFileDragEvent(e)) return;
    e.preventDefault();
    dragDepth += 1;
    container.dataset.dropText = t('fileDrop.dropToUpload');
    container.classList.add('drag-over');
  });

  container.addEventListener('dragover', (e) => {
    if (!isFileDragEvent(e)) return;
    e.preventDefault();
    e.stopPropagation();
    if (e.dataTransfer) {
      e.dataTransfer.dropEffect = 'copy';
    }
    container.classList.add('drag-over');
  });

  container.addEventListener('dragleave', (e) => {
    if (!isFileDragEvent(e)) return;
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0) {
      container.classList.remove('drag-over');
    }
  });

  container.addEventListener('dragend', clearDragState);

  // Handle drop - only process actual file drops, not session docking
  container.addEventListener('drop', (e) => {
    clearDragState();
    if (isSessionDragActive()) return;

    const files = e.dataTransfer?.files;
    if (!files || files.length === 0) return;

    e.preventDefault();
    e.stopPropagation();
    const sessionId = container.dataset.sessionId || $activeSessionId.get() || undefined;
    void handleFileDrop(files, sessionId);
  });
}

/**
 * Handle clipboard paste with automatic image strategy:
 * - image data is uploaded and pasted as a filesystem path
 * - text paste fallback when clipboard has no image
 */
export async function handleClipboardPaste(
  sessionId: string,
  _context: ClipboardPasteContext = {},
): Promise<ClipboardPasteResult> {
  if (!window.isSecureContext) {
    showHttpsRequiredToast();
    return 'unavailable';
  }

  if (
    typeof navigator.clipboard === 'undefined' ||
    typeof navigator.clipboard.readText !== 'function'
  ) {
    return 'unavailable';
  }

  // Some browsers permit reading plain text but block the richer read API.
  const imageData = await readClipboardImageData().catch(() => null);
  if (imageData) {
    return pasteClipboardImageAsPath(sessionId, imageData);
  }

  return pasteClipboardText(sessionId);
}

/**
 * Handle Alt+V clipboard image paste.
 * Clipboard injection is currently disabled, so image data always falls back
 * to upload-plus-path paste.
 */
export async function handleNativeImagePaste(
  sessionId: string,
  _context: ClipboardPasteContext = {},
): Promise<ClipboardPasteResult> {
  if (!window.isSecureContext) {
    showHttpsRequiredToast();
    return 'unavailable';
  }

  if (
    typeof navigator.clipboard === 'undefined' ||
    typeof navigator.clipboard.read !== 'function'
  ) {
    return 'unavailable';
  }

  try {
    const imageData = await readClipboardImageData();
    if (!imageData) return 'none';
    return await pasteClipboardImageAsPath(sessionId, imageData);
  } catch {
    // A blocked read is not evidence of an empty clipboard. In particular,
    // don't fall back to an Alt+V on the target computer's different clipboard.
    showDropToast(t('fileDrop.clipboardUseKeyboard'));
    return 'unavailable';
  }
}
