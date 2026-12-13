import { Fragment, Slice, type Node as ProseMirrorNode } from 'prosemirror-model';
import {
  EditorState,
  NodeSelection,
  type Selection,
  TextSelection,
  type Command,
  type SelectionBookmark,
  type Transaction,
  type Plugin,
} from 'prosemirror-state';
import { EditorView } from 'prosemirror-view';
import { baseKeymap, chainCommands, toggleMark } from 'prosemirror-commands';
import { history, undo, redo, closeHistory } from 'prosemirror-history';
import { keymap } from 'prosemirror-keymap';
import { wrapInList, splitListItem, sinkListItem, liftListItem } from 'prosemirror-schema-list';
import {
  addColumnAfter,
  addRowAfter,
  deleteTable,
  isInTable,
  tableEditing,
} from 'prosemirror-tables';
import { t } from '../i18n';
import type { SmartInputComposerDraft } from './smartInputComposerDraft';
import type { AppServerControlComposerDraftAttachment } from './appServerControlAttachments';
import {
  draftFromRichDocument,
  getRichComposerDocument,
  richDocumentFromClipboardSlice,
  richComposerSchema,
  richNode,
} from './richComposerDocument';
import {
  captureRichClipboard,
  readRichClipboard,
  materializeRichClipboardImages,
  richClipboardReferenceIds,
  richClipboardSlice,
  type RichClipboardData,
} from './richComposerClipboard';
import { richAttachmentView } from './richComposerAttachmentView';
import { RichComposerMenu, positionComposerPopup } from './richComposerMenu';
import { openImageAnnotation } from './imageAnnotation';
import type { ImageAnnotationOptions } from '../fileViewer/imageAnnotationLayer';
import { shouldConvertPastedTextToSmartInputReference } from './smartInputTextReferences';
import {
  moveRichTableCell,
  pasteRichSlice,
  replaceBookmarkedRichAttachment,
  richComposerAttachmentCaretAnchors,
  richComposerOwnsShortcut,
  restoreRichComposerSelection,
  richComposerTrailingParagraph,
} from './richComposerTransactions';

export interface RichComposerCallbacks {
  changed: (sessionId: string, draft: SmartInputComposerDraft, edited: boolean) => void;
  suggestion?: (sessionId: string) => string | undefined;
  dismissSuggestion?: (sessionId: string) => void;
  keydown: (event: KeyboardEvent) => boolean;
  focus: () => void;
  submissionChanged: () => void;
  notice: (message: string) => void;
  stageFile: (
    sessionId: string,
    file: File,
    original?: AppServerControlComposerDraftAttachment,
    signal?: AbortSignal,
  ) => Promise<AppServerControlComposerDraftAttachment>;
  stageFileOptimistic?: (
    sessionId: string,
    file: File,
    signal?: AbortSignal,
  ) => {
    attachment: AppServerControlComposerDraftAttachment;
    done: Promise<AppServerControlComposerDraftAttachment>;
  };
  stageText: (
    sessionId: string,
    text: string,
    signal: AbortSignal,
  ) => Promise<AppServerControlComposerDraftAttachment>;
  attachments: (sessionId: string) => readonly AppServerControlComposerDraftAttachment[];
  open: (
    sessionId: string,
    attachment: AppServerControlComposerDraftAttachment,
    imageAnnotation?: ImageAnnotationOptions,
  ) => void;
  pending: (sessionId: string, action: () => Promise<void>) => Promise<void>;
}
interface SessionEditor {
  state: EditorState;
  draft: SmartInputComposerDraft;
  generation: object;
}
interface PendingBookmark {
  sessionId: string;
  bookmark: SelectionBookmark;
  generation: object;
}

export class RichComposer {
  readonly host = document.createElement('div');
  private readonly toolbar = document.createElement('div');
  private readonly menu = new RichComposerMenu(() => this.view?.focus());
  private readonly fileInput = document.createElement('input');
  private fileTarget: PendingBookmark | null = null;
  private selectingWithPointer = false;
  private readonly mount = document.createElement('div');
  private readonly suggestionButton = document.createElement('button');
  private readonly error = document.createElement('span');
  private readonly retry = document.createElement('button');
  private readonly cancelPaste = document.createElement('button');
  private readonly failures = new Map<PendingBookmark, { message: string; retry: () => void }>();
  private readonly editors = new Map<string, SessionEditor>();
  private readonly lifetimes = new Map<string, AbortController>();
  private readonly bookmarks = new Set<PendingBookmark>();
  private readonly refreshers = new Set<() => void>();
  private view: EditorView | null = null;
  private sessionId: string | null = null;
  private readonly submitting = new Set<string>();

  constructor(private readonly callbacks: RichComposerCallbacks) {
    this.mount.className = 'rich-composer-content';
    this.suggestionButton.className = 'rich-composer-suggestion';
    this.suggestionButton.type = 'button';
    this.suggestionButton.hidden = true;
    this.suggestionButton.textContent = 'Tab';
    this.suggestionButton.setAttribute('aria-keyshortcuts', 'Tab');
    this.suggestionButton.addEventListener('mousedown', (event) => {
      event.preventDefault();
    });
    this.suggestionButton.addEventListener('click', () => this.consumeSuggestion(true));
    this.mount.append(this.suggestionButton);
    this.host.className = 'smart-input-rich-composer';
    this.host.hidden = true;
    this.toolbar.className = 'rich-composer-tools';
    this.toolbar.hidden = true;
    this.toolbar.setAttribute('role', 'toolbar');
    this.toolbar.setAttribute('aria-label', t('smartInput.richFormatting'));
    this.error.className = 'rich-composer-error';
    this.error.setAttribute('role', 'status');
    this.retry.className = 'btn-secondary';
    this.cancelPaste.className = 'btn-secondary';
    this.retry.type = 'button';
    this.retry.hidden = true;
    this.retry.textContent = t('smartInput.richRetry');
    this.cancelPaste.type = 'button';
    this.cancelPaste.hidden = true;
    this.cancelPaste.textContent = t('dialog.cancel');
    this.addTool('B', 'richBold', () => {
      this.mark('strong');
    });
    this.addTool('I', 'richItalic', () => {
      this.mark('em');
    });
    this.addTool('•', 'richList', () => {
      this.command(wrapInList(richNode('bullet_list')));
    });
    this.addTool('▦', 'richTable', () => {
      this.insertTable();
    });
    this.addTool(
      '+↔',
      'richColumn',
      () => {
        this.command(addColumnAfter);
      },
      true,
    );
    this.addTool(
      '+↕',
      'richRow',
      () => {
        this.command(addRowAfter);
      },
      true,
    );
    this.addTool(
      '×▦',
      'richDeleteTable',
      () => {
        this.command(deleteTable);
      },
      true,
    );
    this.fileInput.type = 'file';
    this.fileInput.multiple = true;
    this.fileInput.hidden = true;
    this.fileInput.addEventListener('change', () => {
      const target = this.fileTarget;
      const saved = target ? this.editors.get(target.sessionId) : null;
      if (target && saved?.generation === target.generation && this.bookmarks.has(target))
        this.insertClipboard(
          target.sessionId,
          { html: '', text: '', files: [...(this.fileInput.files ?? [])] },
          target.bookmark.resolve(saved.state.doc),
        );
      this.clearFileTarget();
    });
    this.fileInput.addEventListener('cancel', () => {
      this.clearFileTarget();
    });
    document.body.append(this.toolbar);
    this.host.append(this.mount, this.error, this.retry, this.cancelPaste, this.fileInput);
    document.addEventListener('selectionchange', () => {
      this.syncTools();
    });
    this.mount.addEventListener('pointerdown', (event) => {
      if (event.isPrimary && event.button === 0) {
        this.selectingWithPointer = true;
        this.toolbar.hidden = true;
      }
    });
    const finishSelection = (): void => {
      this.selectingWithPointer = false;
      this.syncTools();
    };
    window.addEventListener('pointerup', finishSelection);
    window.addEventListener('pointercancel', finishSelection);
    window.addEventListener('blur', finishSelection);
    this.mount.addEventListener('keydown', (event) => {
      if (!['Shift', 'Control', 'Alt', 'Meta'].includes(event.key))
        this.selectingWithPointer = false;
    });
    new ResizeObserver(() => {
      this.syncTools();
    }).observe(this.host);
    const resize = (): void => {
      this.menu.reposition();
      this.syncTools();
    };
    window.addEventListener('resize', resize);
    window.visualViewport?.addEventListener('resize', resize);
    window.addEventListener(
      'scroll',
      (event) => {
        const target = event.target;
        if (
          target instanceof Node &&
          target !== document &&
          target !== document.documentElement &&
          target !== document.body &&
          !this.host.contains(target)
        )
          return;
        this.menu.close();
        this.syncTools();
      },
      true,
    );
  }

  private addTool(label: string, key: string, action: () => void, tableOnly = false): void {
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = label;
    button.title = button.ariaLabel = t(`smartInput.${key}`);
    button.dataset.tableOnly = tableOnly ? 'true' : 'false';
    button.addEventListener('mousedown', (event) => {
      event.preventDefault();
    });
    button.addEventListener('click', action);
    this.toolbar.append(button);
  }

  private plugins(): Plugin[] {
    return [
      history(),
      keymap({
        'Mod-z': undo,
        'Mod-Shift-z': redo,
        'Mod-y': redo,
        'Mod-b': (state, dispatch) => this.markCommand('strong')(state, dispatch),
        'Mod-i': (state, dispatch) => this.markCommand('em')(state, dispatch),
        Tab: chainCommands(moveRichTableCell(1), sinkListItem(richNode('list_item'))),
        'Shift-Tab': chainCommands(moveRichTableCell(-1), liftListItem(richNode('list_item'))),
        Enter: splitListItem(richNode('list_item')),
      }),
      keymap(baseKeymap),
      richComposerTrailingParagraph(),
      richComposerAttachmentCaretAnchors(),
      tableEditing(),
    ];
  }

  sync(sessionId: string | null, draft: SmartInputComposerDraft, active: boolean): void {
    if (sessionId !== this.sessionId) this.closePopups();
    this.host.hidden = !active;
    if (!active || !sessionId) {
      this.closePopups();
      return;
    }
    if (!this.lifetimes.has(sessionId)) this.lifetimes.set(sessionId, new AbortController());
    const doc = getRichComposerDocument(draft);
    const saved = this.editors.get(sessionId);
    const document = this.withLegacyAttachments(sessionId, draft, doc);
    const state = this.restoreState(saved, document, draft);
    if (saved && !state.doc.eq(saved.state.doc)) {
      this.submitting.delete(sessionId);
      for (const pending of this.bookmarks)
        if (pending.sessionId === sessionId) {
          this.bookmarks.delete(pending);
          this.failures.delete(pending);
        }
    }
    const canonicalDraft = draftFromRichDocument(
      draft,
      state.doc,
      state.selection.toJSON() as Record<string, unknown>,
    );
    const generation = saved?.state.doc.eq(document) ? saved.generation : {};
    this.editors.set(sessionId, { state, draft: canonicalDraft, generation });
    this.sessionId = sessionId;
    if (!draft.richDoc) this.callbacks.changed(sessionId, canonicalDraft, false);
    if (!this.view) this.createView(state);
    else if (this.view.state !== state) this.view.updateState(state);
    this.syncPlaceholder(state.doc);
    for (const refresh of this.refreshers) refresh();
    this.setSubmitting(sessionId, this.submitting.has(sessionId));
    this.syncTools();
    this.renderError();
  }

  refreshSuggestion(): void {
    if (this.view) this.syncPlaceholder(this.view.state.doc);
  }

  private currentSuggestion(doc: ProseMirrorNode): string | undefined {
    const id = this.sessionId;
    if (
      !id ||
      !this.isActive(id) ||
      this.isSubmitting(id) ||
      doc.childCount !== 1 ||
      doc.firstChild?.type.name !== 'paragraph' ||
      doc.firstChild.content.size !== 0 ||
      this.callbacks.attachments(id).length > 0
    )
      return;
    return this.callbacks.suggestion?.(id);
  }

  private consumeSuggestion(accept: boolean): boolean {
    const view = this.view;
    if (!view?.editable || view.composing || !this.sessionId || this.suggestionButton.hidden)
      return false;
    const text = this.currentSuggestion(view.state.doc);
    if (!text || text !== this.suggestionButton.title) return false;
    this.callbacks.dismissSuggestion?.(this.sessionId);
    if (accept) {
      // Insert literal text via one undoable transaction, bypassing paste/attachment detection.
      const tr = closeHistory(view.state.tr);
      for (const [index, line] of text.split(/\r?\n/).entries()) {
        if (index) tr.replaceSelectionWith(richNode('hard_break').create());
        if (line) tr.insertText(line);
      }
      view.dispatch(tr.scrollIntoView());
      view.focus();
    } else this.refreshSuggestion();
    return true;
  }

  private syncPlaceholder(doc: ProseMirrorNode): void {
    const dom = this.view?.dom;
    if (!dom) return;
    let hasContent = doc.textContent.trim().length > 0;
    if (!hasContent) {
      doc.descendants((node) => {
        if (node.type.name === 'attachment' || node.type.name === 'table') {
          hasContent = true;
          return false;
        }
        return true;
      });
    }
    const isCompactViewport =
      typeof window !== 'undefined' &&
      typeof window.matchMedia === 'function' &&
      window.matchMedia('(max-width: 768px)').matches;
    const placeholder = t(
      isCompactViewport ? 'smartInput.placeholderMobile' : 'smartInput.placeholder',
    );
    dom.dataset.empty = hasContent ? 'false' : 'true';
    const suggestion = this.currentSuggestion(doc);
    this.suggestionButton.hidden = !suggestion;
    this.suggestionButton.title = suggestion ?? '';
    this.suggestionButton.setAttribute('aria-label', t('smartInput.acceptSuggestion'));
    dom.dataset.placeholder = suggestion ?? placeholder;
    if (suggestion) dom.setAttribute('aria-description', suggestion);
    else dom.removeAttribute('aria-description');
    dom.setAttribute('aria-label', placeholder);
  }

  private restoreState(
    saved: SessionEditor | undefined,
    doc: ProseMirrorNode,
    draft: SmartInputComposerDraft,
  ): EditorState {
    if (!saved?.state.doc.eq(doc))
      return EditorState.create({
        schema: richComposerSchema,
        doc,
        selection: restoreRichComposerSelection(doc, draft.richDoc?.selection),
        plugins: this.plugins(),
      });
    if (JSON.stringify(saved.draft.richDoc?.selection) !== JSON.stringify(draft.richDoc?.selection))
      return saved.state.apply(
        saved.state.tr.setSelection(
          restoreRichComposerSelection(saved.state.doc, draft.richDoc?.selection),
        ),
      );
    return saved.state;
  }

  private withLegacyAttachments(
    sessionId: string,
    draft: SmartInputComposerDraft,
    doc: ProseMirrorNode,
  ): ProseMirrorNode {
    if (draft.richDoc) return doc;
    const present = new Set<string>();
    doc.descendants((node) => {
      if (node.type.name === 'attachment') present.add(String(node.attrs.referenceId));
    });
    const missing = this.callbacks
      .attachments(sessionId)
      .filter((attachment) => !present.has(attachment.id));
    if (!missing.length) return doc;
    const atoms = missing.map((attachment) =>
      richNode('attachment').create({ referenceId: attachment.id }),
    );
    return doc.copy(doc.content.append(Fragment.from(richNode('paragraph').create(null, atoms))));
  }

  private createView(state: EditorState): void {
    this.view = new EditorView(this.mount, {
      state,
      dispatchTransaction: (tr) => {
        this.dispatch(tr);
      },
      attributes: {
        'aria-label': t('smartInput.placeholder'),
        'aria-multiline': 'true',
        enterkeyhint: 'enter',
        role: 'textbox',
      },
      handleKeyDown: (view, event) => {
        if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) {
          event.preventDefault();
          const point = view.coordsAtPos(view.state.selection.head);
          this.openContextMenu(point.left, point.bottom);
          return true;
        }
        if (!richComposerOwnsShortcut(view.state, event, view.composing)) return false;
        if (
          (event.key === 'Tab' || event.key === 'Escape') &&
          !event.shiftKey &&
          !event.altKey &&
          !event.ctrlKey &&
          !event.metaKey &&
          !event.repeat &&
          !event.defaultPrevented &&
          this.consumeSuggestion(event.key === 'Tab')
        ) {
          event.preventDefault();
          return true;
        }
        return this.callbacks.keydown(event);
      },
      handleDOMEvents: {
        focus: () => {
          this.callbacks.focus();
          this.syncTools();
          return false;
        },
        blur: () => {
          queueMicrotask(() => {
            this.syncTools();
          });
          return false;
        },
        contextmenu: (view, event) => {
          if (!view.editable || event.shiftKey) return false;
          event.preventDefault();
          const position = view.posAtCoords({ left: event.clientX, top: event.clientY })?.pos;
          const selection = view.state.selection;
          if (
            position !== undefined &&
            (selection.empty || position < selection.from || position > selection.to)
          )
            view.dispatch(
              view.state.tr.setSelection(TextSelection.near(view.state.doc.resolve(position))),
            );
          this.openContextMenu(event.clientX, event.clientY);
          return true;
        },
      },
      clipboardTextSerializer: (slice) => {
        const doc = richDocumentFromClipboardSlice(slice);
        return draftFromRichDocument({ parts: [], nextOrdinalByKind: {} }, doc)
          .parts.map((part) =>
            part.kind === 'text'
              ? part.text
              : `[${this.resolve(part.referenceId)?.referenceLabel ?? ''}]`,
          )
          .join('');
      },
      handlePaste: (_view, event) => this.handlePaste(event),
      nodeViews: {
        attachment: (node, _view, getPos) =>
          richAttachmentView(node, getPos, {
            resolve: (id) => this.resolve(id),
            open: (id, position) => {
              this.open(id, position);
            },
            annotate: (position, id) => {
              this.annotate(position, id);
            },
            remove: (position, id) => {
              this.remove(position, id);
            },
            refreshers: this.refreshers,
          }),
      },
    });
  }

  private dispatch(tr: Transaction): void {
    const id = this.sessionId;
    const view = this.view;
    if (!id || !view) return;
    const saved = this.editors.get(id);
    if (!saved) return;
    const next = view.state.applyTransaction(tr);
    this.mapBookmarks(id, next.transactions);
    view.updateState(next.state);
    const draft = draftFromRichDocument(
      this.editors.get(id)?.draft ?? { parts: [], nextOrdinalByKind: {} },
      next.state.doc,
      next.state.selection.toJSON() as Record<string, unknown>,
    );
    const generation = saved.generation;
    this.editors.set(id, { state: next.state, draft, generation });
    this.callbacks.changed(
      id,
      draft,
      next.transactions.some((transaction) => transaction.docChanged),
    );
    this.syncPlaceholder(next.state.doc);
    this.syncTools();
  }

  private mapBookmarks(sessionId: string, transactions: readonly Transaction[]): void {
    for (const transaction of transactions) {
      for (const pending of this.bookmarks) {
        if (pending.sessionId === sessionId)
          pending.bookmark = pending.bookmark.map(transaction.mapping);
      }
    }
  }

  private syncTools(): void {
    const view = this.view;
    const active = view ? isInTable(view.state) : false;
    for (const button of this.toolbar.querySelectorAll<HTMLButtonElement>(
      '[data-table-only="true"]',
    ))
      button.hidden = !active;
    this.toolbar.hidden = true;
    if (!view || this.host.hidden || this.selectingWithPointer || !this.menu.element.hidden) return;
    const nativeSelection = view.dom.ownerDocument.getSelection();
    if (
      !nativeSelection ||
      nativeSelection.isCollapsed ||
      !view.dom.contains(nativeSelection.anchorNode)
    )
      return;
    const selection = view.state.selection;
    if (
      selection.empty ||
      selection instanceof NodeSelection ||
      !view.state.doc.textBetween(selection.from, selection.to) ||
      !(view.hasFocus() || this.toolbar.contains(document.activeElement))
    )
      return;
    this.toolbar.hidden = false;
    this.positionTools(view);
  }

  private positionTools(view: EditorView): void {
    const bounds = view.dom.getBoundingClientRect();
    const selection = view.dom.ownerDocument.getSelection();
    const point = selection?.rangeCount
      ? [...selection.getRangeAt(0).getClientRects()].find(
          (rect) =>
            rect.width > 0 &&
            rect.height > 0 &&
            rect.bottom > bounds.top &&
            rect.top < bounds.bottom,
        )
      : undefined;
    this.toolbar.hidden = !point;
    if (point)
      positionComposerPopup(
        this.toolbar,
        point.left,
        point.top - this.toolbar.offsetHeight - 6 < (window.visualViewport?.offsetTop ?? 0) + 6
          ? point.bottom + 6
          : point.top - this.toolbar.offsetHeight - 6,
      );
  }

  private closePopups(): void {
    this.toolbar.hidden = true;
    this.menu.close();
  }

  private openContextMenu(x: number, y: number): void {
    const view = this.view;
    if (!view?.editable) return;
    const selected = !view.state.selection.empty;
    const actions = [
      {
        label: t('fileBrowser.copy'),
        disabled: !selected,
        run: () => {
          this.clipboardCommand('copy');
        },
      },
      {
        label: t('fileBrowser.cut'),
        disabled: !selected,
        run: () => {
          this.clipboardCommand('cut');
        },
      },
      {
        label: t('fileBrowser.paste'),
        run: () => {
          void this.pasteFromMenu();
        },
      },
      {
        label: t('smartInput.richTable'),
        run: () => {
          this.insertTable();
        },
      },
      {
        label: t('smartInput.attach'),
        run: () => {
          this.pickFiles();
        },
      },
    ];
    if (isInTable(view.state))
      actions.push(
        {
          label: t('smartInput.richColumn'),
          run: () => {
            this.command(addColumnAfter);
          },
        },
        {
          label: t('smartInput.richRow'),
          run: () => {
            this.command(addRowAfter);
          },
        },
        {
          label: t('smartInput.richDeleteTable'),
          run: () => {
            this.command(deleteTable);
          },
        },
      );
    this.toolbar.hidden = true;
    this.menu.open(x, y, t('smartInput.richEditing'), actions);
  }

  private clipboardCommand(command: 'copy' | 'cut'): void {
    this.view?.focus();
    try {
      // eslint-disable-next-line @typescript-eslint/no-deprecated -- Trusted copy/cut retain native rich clipboard serialization without async clipboard permission.
      if (document.execCommand(command)) return;
    } catch {
      /* Browser policy can block the custom-menu command. */
    }
    this.callbacks.notice(t('smartInput.richClipboardHint'));
  }

  private captureTarget(): PendingBookmark | null {
    const saved = this.sessionId ? this.editors.get(this.sessionId) : null;
    if (!saved || !this.sessionId) return null;
    const target = {
      sessionId: this.sessionId,
      bookmark: saved.state.selection.getBookmark(),
      generation: saved.generation,
    };
    this.bookmarks.add(target);
    return target;
  }

  private async pasteFromMenu(): Promise<void> {
    const target = this.captureTarget();
    if (!target) return;
    try {
      const reading = readRichClipboard().catch(() => null);
      await this.callbacks.pending(target.sessionId, async () => {
        const data = await reading;
        if (!data) throw new Error(t('smartInput.richClipboardHint'));
        const saved = this.editors.get(target.sessionId);
        if (saved?.generation === target.generation && this.bookmarks.has(target))
          this.insertClipboard(target.sessionId, data, target.bookmark.resolve(saved.state.doc));
      });
    } catch {
      this.callbacks.notice(t('smartInput.richClipboardHint'));
    } finally {
      this.bookmarks.delete(target);
    }
  }

  private clearFileTarget(): void {
    if (this.fileTarget) this.bookmarks.delete(this.fileTarget);
    this.fileTarget = null;
    this.fileInput.value = '';
  }

  private pickFiles(): void {
    this.clearFileTarget();
    this.fileTarget = this.captureTarget();
    this.fileInput.click();
  }

  focus(): void {
    if (!this.menu.element.hidden || this.toolbar.contains(document.activeElement)) return;
    const view = this.view;
    if (view && !view.hasFocus()) view.focus();
  }
  hasFocus(): boolean {
    return this.view?.hasFocus() ?? false;
  }
  isSubmitting(sessionId: string): boolean {
    return this.submitting.has(sessionId);
  }
  captureDocumentGuard(sessionId: string): () => boolean {
    const generation = this.editors.get(sessionId)?.generation;
    return () => generation !== undefined && this.editors.get(sessionId)?.generation === generation;
  }
  setSubmitting(sessionId: string, value: boolean): void {
    if (value) this.submitting.add(sessionId);
    else this.submitting.delete(sessionId);
    if (this.sessionId === sessionId) {
      if (value) this.closePopups();
      this.host.inert = value;
      this.refreshSuggestion();
      this.host.setAttribute('aria-busy', value ? 'true' : 'false');
      if (this.view?.editable === value) {
        this.view.setProps({ editable: () => !this.submitting.has(sessionId) });
      }
    }
    this.callbacks.submissionChanged();
  }
  isActive(sessionId: string): boolean {
    return !this.host.hidden && this.sessionId === sessionId;
  }
  forget(sessionId: string): void {
    if (this.sessionId === sessionId) this.closePopups();
    if (this.fileTarget?.sessionId === sessionId) this.clearFileTarget();
    this.lifetimes.get(sessionId)?.abort();
    this.lifetimes.delete(sessionId);
    this.editors.delete(sessionId);
    this.submitting.delete(sessionId);
    for (const pending of this.failures.keys())
      if (pending.sessionId === sessionId) this.failures.delete(pending);
    for (const pending of this.bookmarks)
      if (pending.sessionId === sessionId) this.bookmarks.delete(pending);
    if (this.sessionId === sessionId) {
      this.view?.destroy();
      this.view = null;
      this.sessionId = null;
    }
  }
  insertText(text: string): void {
    const view = this.view;
    if (!view) return;
    if (text === '\n')
      view.dispatch(
        view.state.tr.replaceSelectionWith(richNode('hard_break').create()).scrollIntoView(),
      );
    else view.pasteText(text);
    view.focus();
  }
  insertReferences(sessionId: string, ids: readonly string[]): void {
    if (!this.isActive(sessionId) || !this.view) return;
    const content = Fragment.fromArray(
      ids.map((referenceId) => richNode('attachment').create({ referenceId })),
    );
    this.view.dispatch(
      closeHistory(this.view.state.tr)
        .replaceSelection(new Slice(content, 0, 0))
        .scrollIntoView(),
    );
  }

  private command(command: Command): void {
    const view = this.view;
    if (!view) return;
    command(view.state, view.dispatch, view);
    view.focus();
  }
  private markCommand(name: string): Command {
    const mark = richComposerSchema.marks[name];
    return mark ? toggleMark(mark) : () => false;
  }
  private mark(name: string): void {
    this.command(this.markCommand(name));
  }
  private insertTable(): void {
    const view = this.view;
    if (!view) return;
    const rows = [0, 1].map((row) =>
      richNode('table_row').create(
        null,
        [0, 1].map(() =>
          richNode(row === 0 ? 'table_header' : 'table_cell').create(
            null,
            richNode('paragraph').create(),
          ),
        ),
      ),
    );
    const table = richNode('table').create(null, rows);
    const from = view.state.selection.from;
    const tr = closeHistory(view.state.tr).replaceSelectionWith(table);
    const positions: number[] = [];
    tr.doc.descendants((node, offset) => {
      if (node.eq(table) && offset >= from - 1) positions.push(offset + 4);
    });
    const position = positions[0];
    if (position !== undefined) tr.setSelection(TextSelection.create(tr.doc, position));
    view.dispatch(tr.scrollIntoView());
    view.focus();
  }
  private resolve(id: string): AppServerControlComposerDraftAttachment | undefined {
    return this.sessionId
      ? this.callbacks.attachments(this.sessionId).find((attachment) => attachment.id === id)
      : undefined;
  }
  private open(id: string, position?: number): void {
    const attachment = this.resolve(id);
    if (!attachment || !this.sessionId || !attachment.uploadedPath) return;
    const annotation =
      attachment.kind === 'image' && position !== undefined
        ? this.createImageAnnotationBinding(position, id, attachment)
        : undefined;
    this.callbacks.open(this.sessionId, attachment, annotation ?? undefined);
  }
  private remove(position: number, id: string): void {
    const view = this.view;
    if (!view || String(view.state.doc.nodeAt(position)?.attrs.referenceId) !== id) return;
    view.dispatch(closeHistory(view.state.tr).delete(position, position + 1));
    view.focus();
  }
  private removeAttachmentById(sessionId: string, id: string): void {
    const saved = this.editors.get(sessionId);
    if (!saved) return;
    const positions: number[] = [];
    saved.state.doc.descendants((node, pos) => {
      if (node.type.name === 'attachment' && String(node.attrs.referenceId) === id) {
        positions.push(pos);
      }
    });
    if (positions.length === 0) return;
    const tr = closeHistory(saved.state.tr);
    for (let i = positions.length - 1; i >= 0; i--) {
      const pos = positions[i];
      if (pos !== undefined) tr.delete(pos, pos + 1);
    }
    if (this.sessionId === sessionId && this.view) {
      this.view.dispatch(tr);
    } else {
      const state = saved.state.apply(tr);
      const draft = draftFromRichDocument(
        saved.draft,
        state.doc,
        state.selection.toJSON() as Record<string, unknown>,
      );
      this.editors.set(sessionId, { state, draft, generation: saved.generation });
      this.callbacks.changed(sessionId, draft, tr.docChanged);
    }
  }
  private createImageAnnotationBinding(
    position: number,
    id: string,
    attachment: AppServerControlComposerDraftAttachment,
  ): ImageAnnotationOptions | null {
    const sessionId = this.sessionId;
    if (!sessionId) return null;
    const saved = this.editors.get(sessionId);
    if (!saved || saved.state.doc.nodeAt(position)?.attrs.referenceId !== id) return null;
    const pending = {
      sessionId,
      generation: saved.generation,
      bookmark: NodeSelection.create(saved.state.doc, position).getBookmark(),
    };
    this.bookmarks.add(pending);
    const lifetime = this.lifetimes.get(sessionId);
    const uploaded = new Map<File, AppServerControlComposerDraftAttachment>();
    const target = (): SessionEditor => {
      const current = this.editors.get(sessionId);
      if (!current || current.generation !== pending.generation || !this.bookmarks.has(pending))
        throw new Error(t('smartInput.richTargetChanged'));
      return current;
    };
    return {
      ...(lifetime ? { signal: lifetime.signal } : {}),
      closed: () => {
        this.bookmarks.delete(pending);
      },
      save: (file, signal) =>
        this.callbacks.pending(sessionId, async () => {
          signal.throwIfAborted();
          if (!replaceBookmarkedRichAttachment(target().state, pending.bookmark, id, id))
            throw new Error(t('smartInput.richTargetChanged'));
          let edited = uploaded.get(file);
          if (!edited) {
            edited = await this.callbacks.stageFile(sessionId, file, attachment, signal);
            uploaded.set(file, edited);
          }
          signal.throwIfAborted();
          const tr = replaceBookmarkedRichAttachment(
            target().state,
            pending.bookmark,
            id,
            edited.id,
          );
          if (!tr) throw new Error(t('smartInput.richTargetChanged'));
          this.applySessionTransaction(sessionId, tr);
        }),
    };
  }
  private annotate(position: number, id: string): void {
    const attachment = this.resolve(id);
    if (!attachment?.previewUrl) return;
    const binding = this.createImageAnnotationBinding(position, id, attachment);
    if (!binding) return;
    openImageAnnotation({
      src: attachment.previewUrl,
      name: attachment.displayName,
      ...binding,
    });
  }

  private applySessionTransaction(sessionId: string, tr: Transaction): void {
    if (this.sessionId === sessionId && this.view) {
      this.dispatch(tr);
      return;
    }
    const saved = this.editors.get(sessionId);
    if (!saved) throw new Error(t('smartInput.richTargetChanged'));
    const applied = saved.state.applyTransaction(tr);
    this.mapBookmarks(sessionId, applied.transactions);
    const state = applied.state;
    const draft = draftFromRichDocument(
      saved.draft,
      state.doc,
      state.selection.toJSON() as Record<string, unknown>,
    );
    this.editors.set(sessionId, { state, draft, generation: saved.generation });
    this.callbacks.changed(sessionId, draft, tr.docChanged);
  }

  hasUnresolvedInput(sessionId: string): boolean {
    return Array.from(this.failures.keys()).some((pending) => pending.sessionId === sessionId);
  }

  private renderError(): void {
    const entry = Array.from(this.failures).find(
      ([pending]) => pending.sessionId === this.sessionId,
    );
    this.error.textContent = entry?.[1].message ?? '';
    this.retry.hidden = this.cancelPaste.hidden = !entry;
    this.retry.onclick = entry ? entry[1].retry : null;
    this.cancelPaste.onclick = entry
      ? () => {
          this.bookmarks.delete(entry[0]);
          this.failures.delete(entry[0]);
          this.renderError();
        }
      : null;
  }

  private pasteSlice(
    sessionId: string,
    slice: Slice,
    selection: Selection,
    insertedReferenceIds: readonly string[] = [],
  ): void {
    const saved = this.editors.get(sessionId);
    if (!saved) throw new Error(t('smartInput.richTargetChanged'));
    pasteRichSlice(
      () => {
        const current = this.editors.get(sessionId);
        if (!current || current.generation !== saved.generation)
          throw new Error(t('smartInput.richTargetChanged'));
        return current.state;
      },
      (tr) => {
        this.applySessionTransaction(sessionId, tr);
      },
      selection,
      slice,
    );
    this.scrollInsertedIntoView(sessionId, insertedReferenceIds);
  }

  private scrollInsertedIntoView(sessionId: string, insertedReferenceIds: readonly string[]): void {
    if (this.sessionId !== sessionId || !this.view) return;
    const lastRefId = insertedReferenceIds[insertedReferenceIds.length - 1];
    const scrollTarget = (): void => {
      if (this.sessionId !== sessionId || !this.view) return;
      const chip = lastRefId
        ? this.mount.querySelector<HTMLElement>(`[data-staging-ref="${CSS.escape(lastRefId)}"]`)
        : null;
      if (chip) {
        chip.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        const img = chip.querySelector('img');
        if (img && !img.complete) {
          img.addEventListener(
            'load',
            () => {
              chip.scrollIntoView({ block: 'nearest', inline: 'nearest' });
            },
            { once: true },
          );
        }
        return;
      }
      const domPos = this.view.domAtPos(this.view.state.selection.head);
      const node = domPos.node;
      const el = node instanceof HTMLElement ? node : node.parentElement;
      el?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    };
    requestAnimationFrame(scrollTarget);
  }

  private handlePaste(event: ClipboardEvent): boolean {
    if (!event.clipboardData || !this.sessionId) return false;
    const data = captureRichClipboard(event.clipboardData);
    if (!data.html && !data.text && !data.files.length) return false;
    const needsStaging =
      data.files.length > 0 ||
      /<img\b/i.test(data.html) ||
      (!data.html && shouldConvertPastedTextToSmartInputReference(data.text));
    if (!needsStaging && this.view) {
      try {
        const valid = new Set(
          this.callbacks.attachments(this.sessionId).map((attachment) => attachment.id),
        );
        this.pasteSlice(
          this.sessionId,
          richClipboardSlice(data, [], valid),
          this.view.state.selection,
        );
      } catch {
        this.insertClipboard(this.sessionId, data);
      }
    } else this.insertClipboard(this.sessionId, data);
    return true;
  }

  insertFiles(sessionId: string, files: readonly File[]): void {
    this.insertClipboard(sessionId, { html: '', text: '', files: [...files] });
  }

  private insertClipboard(sessionId: string, data: RichClipboardData, selection?: Selection): void {
    if (!data.html && !data.text && !data.files.length) return;
    const saved = this.editors.get(sessionId);
    if (!saved) return;
    const largeText =
      !data.html && !data.files.length && shouldConvertPastedTextToSmartInputReference(data.text);
    if (!largeText && this.callbacks.stageFileOptimistic) {
      this.insertClipboardOptimistic(sessionId, data, selection);
      return;
    }
    const pending = {
      sessionId,
      bookmark: (selection ?? saved.state.selection).getBookmark(),
      generation: saved.generation,
    };
    this.bookmarks.add(pending);
    const uploaded = new Map<File, AppServerControlComposerDraftAttachment>();
    let resolvedData: RichClipboardData | null = null;
    let textAttachment: AppServerControlComposerDraftAttachment | null = null;
    const signal = this.lifetimes.get(sessionId)?.signal;
    if (!signal) {
      this.bookmarks.delete(pending);
      return;
    }
    const assertTarget = (): void => {
      signal.throwIfAborted();
      if (
        this.editors.get(sessionId)?.generation !== pending.generation ||
        !this.bookmarks.has(pending)
      )
        throw new Error(t('smartInput.richTargetChanged'));
    };
    const stage = async (): Promise<{ data: RichClipboardData; ids: string[] }> => {
      assertTarget();
      const largeText =
        !data.html && !data.files.length && shouldConvertPastedTextToSmartInputReference(data.text);
      if (largeText)
        textAttachment ??= await this.callbacks.stageText(sessionId, data.text, signal);
      resolvedData ??= largeText
        ? { html: '', text: '', files: [] }
        : materializeRichClipboardImages(data);
      const uniqueFiles = Array.from(new Set(resolvedData.files)).filter(
        (file) => !uploaded.has(file),
      );
      if (uniqueFiles.length > 0) {
        assertTarget();
        const stagedAttachments = await Promise.all(
          uniqueFiles.map((file) => this.callbacks.stageFile(sessionId, file, undefined, signal)),
        );
        assertTarget();
        for (let i = 0; i < uniqueFiles.length; i++) {
          const f = uniqueFiles[i];
          const att = stagedAttachments[i];
          if (f && att) uploaded.set(f, att);
        }
      }
      return {
        data: resolvedData,
        ids: textAttachment
          ? [textAttachment.id]
          : richClipboardReferenceIds(resolvedData, (file) => uploaded.get(file)?.id ?? ''),
      };
    };
    const action = async (): Promise<void> => {
      try {
        signal.throwIfAborted();
        const staged = await stage();
        signal.throwIfAborted();
        const current = this.editors.get(sessionId);
        if (!current || current.generation !== pending.generation || !this.bookmarks.has(pending))
          throw new Error(t('smartInput.richTargetChanged'));
        const valid = new Set(
          this.callbacks.attachments(sessionId).map((attachment) => attachment.id),
        );
        const slice = richClipboardSlice(staged.data, staged.ids, valid);
        const selection = pending.bookmark.resolve(current.state.doc);
        this.pasteSlice(sessionId, slice, selection, staged.ids);
        this.failures.delete(pending);
        this.bookmarks.delete(pending);
        this.renderError();
      } catch (error) {
        if (signal.aborted || this.editors.get(sessionId)?.generation !== pending.generation)
          return;
        this.failures.set(pending, {
          message: error instanceof Error ? error.message : t('smartInput.attachmentUploadFailed'),
          retry: () => {
            const current = this.editors.get(sessionId);
            if (!current || current.generation !== pending.generation) return;
            if (!this.bookmarks.has(pending)) return;
            this.bookmarks.add(pending);
            this.failures.delete(pending);
            this.renderError();
            void this.callbacks.pending(sessionId, action);
          },
        });
        this.renderError();
      }
    };
    void this.callbacks.pending(sessionId, action);
  }

  private insertClipboardOptimistic(
    sessionId: string,
    data: RichClipboardData,
    selection?: Selection,
  ): void {
    const stageOptimistic = this.callbacks.stageFileOptimistic;
    const saved = this.editors.get(sessionId);
    const signal = this.lifetimes.get(sessionId)?.signal;
    if (!stageOptimistic || !saved || !signal || signal.aborted) return;

    const resolvedData = materializeRichClipboardImages(data);
    const uniqueFiles = Array.from(new Set(resolvedData.files));
    const stagedMap = new Map<File, AppServerControlComposerDraftAttachment>();
    const backgroundUploads: Array<{
      id: string;
      done: Promise<AppServerControlComposerDraftAttachment>;
    }> = [];
    for (const file of uniqueFiles) {
      const staged = stageOptimistic(sessionId, file, signal);
      stagedMap.set(file, staged.attachment);
      backgroundUploads.push({ id: staged.attachment.id, done: staged.done });
    }

    const ids = richClipboardReferenceIds(resolvedData, (file) => stagedMap.get(file)?.id ?? '');
    const valid = new Set(this.callbacks.attachments(sessionId).map((a) => a.id));
    const slice = richClipboardSlice(resolvedData, ids, valid);
    const targetSelection = selection ?? saved.state.selection;
    this.pasteSlice(sessionId, slice, targetSelection, ids);

    if (backgroundUploads.length === 0) return;
    const generation = saved.generation;
    void this.callbacks.pending(sessionId, async () => {
      const settled = await Promise.allSettled(
        backgroundUploads.map(async ({ id, done }) => {
          try {
            await done;
          } catch (error) {
            if (!signal.aborted && this.editors.get(sessionId)?.generation === generation) {
              this.removeAttachmentById(sessionId, id);
            }
            throw error;
          } finally {
            if (!signal.aborted && this.editors.get(sessionId)?.generation === generation) {
              for (const refresh of this.refreshers) refresh();
            }
          }
        }),
      );
      const firstError = settled.find(
        (result): result is PromiseRejectedResult => result.status === 'rejected',
      );
      if (firstError && !signal.aborted && this.editors.get(sessionId)?.generation === generation) {
        const message =
          firstError.reason instanceof Error
            ? firstError.reason.message
            : t('smartInput.attachmentUploadFailed');
        this.callbacks.notice(message);
      }
    });
  }
}
