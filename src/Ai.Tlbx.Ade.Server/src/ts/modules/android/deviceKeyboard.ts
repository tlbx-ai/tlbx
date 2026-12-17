/** A real text control preserves browser paste, keyboard layout and IME behavior. */
const deviceKeys = new Map([
  ['Enter', 'ENTER'],
  ['Backspace', 'BACKSPACE'],
  ['Delete', 'FORWARD_DEL'],
  ['ArrowLeft', 'LEFT'],
  ['ArrowRight', 'RIGHT'],
  ['ArrowUp', 'UP'],
  ['ArrowDown', 'DOWN'],
  ['Tab', 'TAB'],
]);

export class DeviceKeyboard {
  private timer: number | undefined;
  private pending = '';
  private composing = false;

  constructor(
    private readonly input: HTMLTextAreaElement,
    private readonly send: (action: 'text' | 'key', value: string) => void,
  ) {
    input.addEventListener('keydown', (event) => {
      event.stopPropagation();
      if (event.isComposing || this.composing) return;
      if (event.key === 'Escape' || (event.shiftKey && event.key === 'Tab')) {
        input.blur();
        return;
      }
      if (event.metaKey || event.ctrlKey || event.altKey) return;
      const key = deviceKeys.get(event.key);
      if (!key) return;
      event.preventDefault();
      this.flush();
      this.send('key', key);
    });
    input.addEventListener('compositionstart', () => {
      this.composing = true;
    });
    input.addEventListener('compositionend', () => {
      this.composing = false;
      this.collect();
    });
    input.addEventListener('input', () => {
      this.collect();
    });
    input.addEventListener('blur', () => {
      this.flush();
    });
  }

  focus(): void {
    this.input.focus({ preventScroll: true });
  }

  private collect(): void {
    if (this.composing || !this.input.value) return;
    if (document.activeElement === this.input) {
      this.pending += this.input.value;
      window.clearTimeout(this.timer);
      this.timer = window.setTimeout(() => {
        this.flush();
      }, 90);
    }
    this.input.value = '';
  }

  flush(): void {
    window.clearTimeout(this.timer);
    const text = this.pending;
    this.pending = '';
    if (text) this.send('text', text);
  }

  reset(): void {
    window.clearTimeout(this.timer);
    this.pending = '';
    this.composing = false;
    this.input.value = '';
    this.input.blur();
  }
}
