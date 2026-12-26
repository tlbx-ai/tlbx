import type { Node as ProseMirrorNode, Slice } from 'prosemirror-model';
import {
  type EditorState,
  Selection,
  Plugin,
  type Command,
  type Transaction,
} from 'prosemirror-state';
import { Decoration, DecorationSet, type EditorView } from 'prosemirror-view';
import { closeHistory } from 'prosemirror-history';
import {
  addRowAfter,
  goToNextCell,
  isInTable,
  handlePaste as pasteTable,
} from 'prosemirror-tables';
import { richNode } from './richComposerDocument';

export function restoreRichComposerSelection(
  doc: ProseMirrorNode,
  selection?: Record<string, unknown>,
): Selection {
  try {
    if (selection) return Selection.fromJSON(doc, selection);
  } catch {
    /* Pruning and older drafts can invalidate a persisted selection. */
  }
  return Selection.atEnd(doc);
}

export function richComposerTrailingParagraph(): Plugin {
  return new Plugin({
    appendTransaction: (transactions, _previous, state) => {
      if (!transactions.some((tr) => tr.docChanged) || state.doc.lastChild?.type.name !== 'table')
        return null;
      // eslint-disable-next-line @typescript-eslint/no-unsafe-class-instance-assignment -- ProseMirror NodeType.create returns a genuine Node instance via factory
      return state.tr.insert(state.doc.content.size, richNode('paragraph').create());
    },
  });
}

/**
 * Places a normal text-height zero-width caret anchor immediately after each inline
 * attachment atom so Chromium does not stretch the caret to the full height of an
 * adjacent inline-flex image thumbnail.
 */
export function richComposerAttachmentCaretAnchors(): Plugin {
  return new Plugin({
    props: {
      decorations(state) {
        const widgets: Decoration[] = [];
        state.doc.descendants((node, pos) => {
          if (node.type.name !== 'attachment') return;
          widgets.push(
            Decoration.widget(
              pos + node.nodeSize,
              () => {
                const anchor = document.createElement('span');
                anchor.className = 'rich-composer-caret-anchor';
                anchor.textContent = '\u200B';
                return anchor;
              },
              { side: -1 },
            ),
          );
        });
        return widgets.length > 0 ? DecorationSet.create(state.doc, widgets) : null;
      },
    },
  });
}

// The previous selection can include the source image, or even an entire table.
export function appendRichAttachment(state: EditorState, referenceId: string): Transaction {
  const attachment = richNode('attachment').create({ referenceId });
  const last = state.doc.lastChild;
  const end = state.doc.content.size;
  const tr = closeHistory(state.tr);
  if (last?.isTextblock && last.canReplaceWith(last.childCount, last.childCount, attachment.type)) {
    // eslint-disable-next-line @typescript-eslint/no-unsafe-class-instance-assignment -- ProseMirror NodeType.create returns a genuine Node instance via factory
    tr.insert(end - 1, attachment);
  } else {
    // eslint-disable-next-line @typescript-eslint/no-unsafe-class-instance-assignment -- ProseMirror NodeType.create returns a genuine Node instance via factory
    tr.insert(end, richNode('paragraph').create(null, attachment));
  }
  // eslint-disable-next-line @typescript-eslint/no-unsafe-class-instance-assignment -- ProseMirror Transaction.doc is a genuine Node instance
  return tr.setSelection(Selection.atEnd(tr.doc)).scrollIntoView();
}

export function pasteRichSlice(
  getState: () => EditorState,
  dispatch: (tr: Transaction) => void,
  selection: Selection,
  slice: Slice,
): void {
  dispatch(closeHistory(getState().tr).setSelection(selection));
  // prosemirror-tables' paste handler uses only state/dispatch, including CellSelection.
  // Reuse it for a saved session without mounting or retargeting a DOM EditorView.
  // eslint-disable-next-line @typescript-eslint/no-unsafe-class-instance-assignment -- prosemirror-tables handlePaste only reads state and dispatch
  const target = {
    get state() {
      return getState();
    },
    dispatch,
  } as EditorView;
  if (!pasteTable(target, {} as ClipboardEvent, slice))
    dispatch(getState().tr.replaceSelection(slice));
}

export function moveRichTableCell(direction: -1 | 1): Command {
  return (state, dispatch) => {
    if (!isInTable(state)) return false;
    if (goToNextCell(direction)(state, dispatch)) return true;
    if (direction < 0) return false;
    if (!dispatch) return addRowAfter(state);
    let next = state;
    const added = addRowAfter(state, (tr) => {
      next = state.applyTransaction(tr).state;
      dispatch(tr);
    });
    return added && goToNextCell(1)(next, dispatch);
  };
}

export function richComposerOwnsShortcut(
  state: EditorState,
  event: Pick<KeyboardEvent, 'isComposing' | 'key'>,
  composing: boolean,
): boolean {
  if (composing || event.isComposing || event.key === 'Process') return false;
  if (event.key === 'Enter') {
    for (let depth = state.selection.$from.depth; depth > 0; depth -= 1)
      if (state.selection.$from.node(depth).type.name === 'list_item') return false;
  }
  return !isInTable(state) || !['Tab', 'Enter', 'ArrowUp', 'ArrowDown'].includes(event.key);
}
