export class SessionSendLock {
  private readonly sending = new Set<string>();

  async run(id: string, send: () => Promise<void>): Promise<void> {
    if (this.sending.has(id)) return;
    this.sending.add(id);
    try {
      await send();
    } finally {
      this.sending.delete(id);
    }
  }
}

export class PointerClickGuard {
  private suppressed = false;

  reset(): void {
    this.suppressed = false;
  }

  suppress(): void {
    this.suppressed = true;
  }

  consume(event: MouseEvent): boolean {
    const skip = this.suppressed && event.detail !== 0;
    this.reset();
    return skip;
  }
}
