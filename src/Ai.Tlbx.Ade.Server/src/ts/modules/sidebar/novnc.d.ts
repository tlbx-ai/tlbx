declare module '@novnc/novnc' {
  export default class RFB extends EventTarget {
    constructor(container: HTMLElement, url: string);
    background: string;
    scaleViewport: boolean;
    showDotCursor: boolean;
    disconnect(): void;
    sendCredentials(credentials: { username: string; password: string }): void;
  }
}
