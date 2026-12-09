/** Localhost Link v3 setup lives directly in the Swarm Diagnostics panel. */
export function isLocalConnectSetup(): boolean {
  return (
    ['localhost', '127.0.0.1', '[::1]'].includes(window.location.hostname) &&
    !window.__tlbxConnectPreview &&
    window.top === window
  );
}

export function initConnectSetup(): Promise<void> {
  const container = document.getElementById('connect-settings');
  if (container) container.hidden = true;
  return Promise.resolve();
}
