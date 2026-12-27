interface LauncherRequestState {
  requestToken: number;
  loading: boolean;
  loadingMessage: string | null;
  error: string | null;
}

export class LauncherRequests {
  targetRevision = 0;
  private installationsRevision = 0;

  constructor(private readonly state: LauncherRequestState) {}

  beginInstallations(): () => boolean {
    const revision = ++this.installationsRevision;
    return () => revision === this.installationsRevision;
  }

  invalidate(): void {
    this.targetRevision++;
    this.installationsRevision++;
    this.state.requestToken++;
    this.state.loading = false;
    this.state.loadingMessage = null;
    this.state.error = null;
  }

  async clone(
    action: (current: () => boolean) => Promise<void>,
    render: () => void,
  ): Promise<void> {
    const token = ++this.state.requestToken;
    const current = (): boolean => token === this.state.requestToken;
    try {
      await action(current);
    } catch (error) {
      if (current()) this.state.error = error instanceof Error ? error.message : String(error);
    } finally {
      if (current()) {
        this.state.loading = false;
        this.state.loadingMessage = null;
        render();
      }
    }
  }
}
