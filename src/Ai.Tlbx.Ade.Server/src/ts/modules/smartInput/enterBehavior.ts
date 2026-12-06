export interface SmartInputEnterEvent {
  altKey: boolean;
  ctrlKey: boolean;
  key: string;
  metaKey: boolean;
  shiftKey: boolean;
}

export interface SmartInputEnterOptions {
  preferLineBreakOnEnter?: boolean;
}

function isEnterKey(event: SmartInputEnterEvent): boolean {
  return event.key === 'Enter';
}

export function shouldSubmitSmartInputOnEnter(
  event: SmartInputEnterEvent,
  options?: SmartInputEnterOptions,
): boolean {
  if (options?.preferLineBreakOnEnter) {
    return false;
  }
  return isEnterKey(event) && !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey;
}

export function shouldInsertLineBreakOnEnter(
  event: SmartInputEnterEvent,
  options?: SmartInputEnterOptions,
): boolean {
  if (!isEnterKey(event) || event.metaKey) {
    return false;
  }
  if (options?.preferLineBreakOnEnter) {
    return !event.ctrlKey && !event.altKey;
  }
  return event.shiftKey || event.ctrlKey || event.altKey;
}

export function insertSmartInputLineBreak(textarea: HTMLTextAreaElement): void {
  const start = textarea.selectionStart;
  const end = textarea.selectionEnd;

  textarea.setRangeText('\n', start, end, 'end');
  textarea.dispatchEvent(new Event('input'));
}
