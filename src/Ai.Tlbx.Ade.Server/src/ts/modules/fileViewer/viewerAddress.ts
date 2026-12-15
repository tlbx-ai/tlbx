import { createAddressBar } from '../fileAddress';
import { t } from '../i18n';
import { beginFileOpen, isFileOpenCurrent, type FileOpenRequest } from './loadState';
import { readFileNavigation } from './navigationApi';

export function createViewerAddress(
  session: () => string | null,
  open: (path: string, request: FileOpenRequest) => Promise<void>,
) {
  const address = createAddressBar((path) => {
    void navigateAddress(path);
  });
  address.input.addEventListener('input', () => {
    address.input.setCustomValidity('');
  });
  let addressRequest: AbortController | undefined;

  async function navigateAddress(path: string): Promise<void> {
    const request = beginFileOpen(session());
    addressRequest?.abort();
    addressRequest = new AbortController();
    const input = address.input;
    if (!path) return;
    input.setCustomValidity('');
    try {
      const next = await readFileNavigation(path, request.sessionId, addressRequest.signal, false);
      if (addressRequest.signal.aborted || !isFileOpenCurrent(request)) return;
      if (!next.exists) throw new Error(t('fileViewer.fileNotFound'));
      await open(next.path, request);
    } catch (error) {
      if (addressRequest.signal.aborted || !isFileOpenCurrent(request)) return;
      input.setCustomValidity(
        error instanceof Error ? error.message : t('fileBrowser.unableToLoad'),
      );
      input.reportValidity();
    }
  }

  function shortcut(event: KeyboardEvent): void {
    if (
      event.defaultPrevented ||
      document.querySelector('.modal-overlay') ||
      !address.root.getClientRects().length
    )
      return;
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'l') {
      event.preventDefault();
      address.focus();
    }
  }
  document.addEventListener('keydown', shortcut);
  return {
    ...address,
    cancel: () => {
      addressRequest?.abort();
    },
  };
}
