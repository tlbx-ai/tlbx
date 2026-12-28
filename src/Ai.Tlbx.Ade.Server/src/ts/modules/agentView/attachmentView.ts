import { areFilePathsRegistered, registerFilePaths } from '../../api/client';
import type { AppServerControlAttachmentReference } from '../../api/types';
import { beginFileOpen } from '../fileViewer/loadState';
import {
  buildAppServerControlAttachmentUrl,
  isImageAttachment,
  resolveAttachmentLabel,
} from './activationHelpers';

const INLINE_IMAGE_REF_RE = /\[Image\s+(\d+)\]/gi;
const KNOWN_IMAGE_DIMENSIONS_LIMIT = 200;
const knownImageDimensions = new Map<string, { width: number; height: number }>();

function bindAttachmentThumbnail(
  image: HTMLImageElement,
  thumbnailUrl: string,
  readySync: boolean,
  accessReady: Promise<unknown>,
): void {
  const known = knownImageDimensions.get(thumbnailUrl);
  if (known) {
    image.width = known.width;
    image.height = known.height;
  }
  image.addEventListener(
    'load',
    () => {
      if (image.naturalWidth > 0 && image.naturalHeight > 0) {
        knownImageDimensions.delete(thumbnailUrl);
        knownImageDimensions.set(thumbnailUrl, {
          width: image.naturalWidth,
          height: image.naturalHeight,
        });
        while (knownImageDimensions.size > KNOWN_IMAGE_DIMENSIONS_LIMIT) {
          const oldest = knownImageDimensions.keys().next().value;
          if (oldest === undefined) break;
          knownImageDimensions.delete(oldest);
        }
      }
    },
    { once: true },
  );
  if (readySync) {
    image.src = thumbnailUrl;
  } else {
    void accessReady.then(() => {
      image.src = thumbnailUrl;
    });
  }
}

function createAttachmentControl(
  sessionId: string,
  attachment: AppServerControlAttachmentReference,
  previewUrl: string,
  accessReady: Promise<unknown>,
  images: readonly string[],
): HTMLAnchorElement | HTMLButtonElement {
  if (!isImageAttachment(attachment)) {
    const link = document.createElement('a');
    void accessReady.then(() => {
      link.href = previewUrl;
    });
    link.target = '_blank';
    link.rel = 'noreferrer';
    return link;
  }
  const button = document.createElement('button');
  button.type = 'button';
  button.addEventListener('click', () => {
    const request = beginFileOpen(sessionId);
    void accessReady.then(async () => {
      const viewer = await import('../fileViewer');
      await viewer.openFile(attachment.path, null, request, 'push', images);
    });
  });
  return button;
}

export function createHistoryAttachmentControl(
  sessionId: string,
  attachment: AppServerControlAttachmentReference,
  previewUrl: string,
  accessReady: Promise<unknown>,
  images: readonly string[],
): HTMLAnchorElement | HTMLButtonElement {
  const link = createAttachmentControl(sessionId, attachment, previewUrl, accessReady, images);
  if (isImageAttachment(attachment)) {
    link.className = 'agent-history-attachment agent-history-attachment-image';
    const frame = document.createElement('span');
    frame.className = 'agent-history-attachment-image-frame';
    const image = document.createElement('img');
    image.className = 'agent-history-attachment-image-el';
    image.loading = 'lazy';
    image.decoding = 'async';
    image.alt = resolveAttachmentLabel(attachment);
    bindAttachmentThumbnail(
      image,
      previewUrl.replace('/api/files/view?', '/api/files/thumbnail?'),
      areFilePathsRegistered(sessionId, [attachment.path]),
      accessReady,
    );
    frame.appendChild(image);
    link.appendChild(frame);
    const caption = document.createElement('span');
    caption.className = 'agent-history-attachment-caption';
    caption.textContent = resolveAttachmentLabel(attachment);
    link.appendChild(caption);
  } else {
    link.className = 'agent-history-attachment agent-history-attachment-file';
    link.textContent = resolveAttachmentLabel(attachment);
  }

  return link;
}

function collectEligibleTextNodes(root: HTMLElement): Text[] {
  const nodes: Text[] = [];
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  let current = walker.nextNode();
  while (current) {
    const parent = current.parentElement;
    if (
      parent &&
      !parent.closest('code, pre, a, button, script, style') &&
      current.nodeValue &&
      INLINE_IMAGE_REF_RE.test(current.nodeValue)
    ) {
      nodes.push(current as Text);
    }
    INLINE_IMAGE_REF_RE.lastIndex = 0;
    current = walker.nextNode();
  }
  return nodes;
}

function collectReferencedOrdinals(textNodes: readonly Text[]): number[] {
  const ordinals: number[] = [];
  const seen = new Set<number>();
  for (const node of textNodes) {
    const value = node.nodeValue ?? '';
    INLINE_IMAGE_REF_RE.lastIndex = 0;
    let match = INLINE_IMAGE_REF_RE.exec(value);
    while (match) {
      const ordinal = Number(match[1]);
      if (Number.isInteger(ordinal) && ordinal >= 1 && !seen.has(ordinal)) {
        seen.add(ordinal);
        ordinals.push(ordinal);
      }
      match = INLINE_IMAGE_REF_RE.exec(value);
    }
  }
  return ordinals;
}

function mapImageOrdinals(
  textNodes: readonly Text[],
  imageAttachments: readonly AppServerControlAttachmentReference[],
): Map<number, AppServerControlAttachmentReference> {
  const ordinals = collectReferencedOrdinals(textNodes);
  const map = new Map<number, AppServerControlAttachmentReference>();
  if (ordinals.length === 0 || imageAttachments.length === 0) return map;

  const directIndex = ordinals.every((n) => n >= 1 && n <= imageAttachments.length);
  const ordered = directIndex ? ordinals : [...ordinals].sort((a, b) => a - b);
  for (let i = 0; i < ordered.length; i++) {
    const ordinal = ordered[i];
    if (ordinal === undefined) continue;
    const attachment = directIndex ? imageAttachments[ordinal - 1] : imageAttachments[i];
    if (attachment) map.set(ordinal, attachment);
  }
  return map;
}

/**
 * Replaces inline `[Image N]` references inside a rendered user message with
 * clickable inline thumbnail chips matching the prompt box appearance.
 * Returns the set of attachments that were rendered inline so the bottom strip
 * does not duplicate them.
 */
export function hydrateInlineUserImages(
  body: HTMLElement,
  sessionId: string,
  attachments: readonly AppServerControlAttachmentReference[] | undefined,
): Set<AppServerControlAttachmentReference> {
  const inlined = new Set<AppServerControlAttachmentReference>();
  const imageAttachments = (attachments ?? []).filter(isImageAttachment);
  if (imageAttachments.length === 0) return inlined;

  const textNodes = collectEligibleTextNodes(body);
  if (textNodes.length === 0) return inlined;

  const byOrdinal = mapImageOrdinals(textNodes, imageAttachments);
  if (byOrdinal.size === 0) return inlined;

  const referencedPaths = [...new Set(imageAttachments.map((item) => item.path))];
  const readySync = areFilePathsRegistered(sessionId, referencedPaths);
  const accessReady = readySync
    ? Promise.resolve(undefined)
    : registerFilePaths(sessionId, referencedPaths).catch(() => undefined);

  for (const node of textNodes) {
    const value = node.nodeValue ?? '';
    INLINE_IMAGE_REF_RE.lastIndex = 0;
    let lastIndex = 0;
    let replaced = false;
    const fragment = document.createDocumentFragment();
    let match = INLINE_IMAGE_REF_RE.exec(value);
    while (match) {
      const ordinal = Number(match[1]);
      const attachment = byOrdinal.get(ordinal);
      if (attachment) {
        if (match.index > lastIndex) {
          fragment.appendChild(document.createTextNode(value.slice(lastIndex, match.index)));
        }
        const previewUrl = buildAppServerControlAttachmentUrl(sessionId, attachment);
        const button = createAttachmentControl(
          sessionId,
          attachment,
          previewUrl,
          accessReady,
          referencedPaths,
        );
        button.className = 'agent-history-inline-image';
        button.title = resolveAttachmentLabel(attachment);

        const img = document.createElement('img');
        img.className = 'agent-history-inline-image-el';
        img.loading = 'lazy';
        img.decoding = 'async';
        img.alt = resolveAttachmentLabel(attachment);
        bindAttachmentThumbnail(
          img,
          previewUrl.replace('/api/files/view?', '/api/files/thumbnail?'),
          readySync,
          accessReady,
        );

        const label = document.createElement('span');
        label.className = 'agent-history-inline-image-label';
        label.textContent = `Image ${ordinal}`;

        button.append(img, label);
        fragment.appendChild(button);
        inlined.add(attachment);
        lastIndex = match.index + match[0].length;
        replaced = true;
      }
      match = INLINE_IMAGE_REF_RE.exec(value);
    }
    if (replaced) {
      if (lastIndex < value.length) {
        fragment.appendChild(document.createTextNode(value.slice(lastIndex)));
      }
      node.parentNode?.replaceChild(fragment, node);
    }
  }

  return inlined;
}

export function inlineUserImagesAndFilterAttachments(
  article: HTMLElement,
  sessionId: string,
  entry: { kind: string; attachments?: readonly AppServerControlAttachmentReference[] | undefined },
  technicalDetails: boolean,
): readonly AppServerControlAttachmentReference[] | undefined {
  const { attachments } = entry;
  if (entry.kind !== 'user' || technicalDetails || !attachments?.length) return attachments;
  const inlined = hydrateInlineUserImages(article, sessionId, attachments);
  return inlined.size > 0
    ? attachments.filter((attachment) => !inlined.has(attachment))
    : attachments;
}
