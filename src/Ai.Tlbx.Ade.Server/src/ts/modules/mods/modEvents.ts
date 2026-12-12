import type { ModEventName } from './types';

type ModEventListener = (payload: unknown) => void;

const listeners = new Map<ModEventName, Set<ModEventListener>>();
const themeListeners = new Set<(theme: string) => void>();

export function emitModEvent(name: ModEventName, payload: unknown): void {
  const bucket = listeners.get(name);
  if (!bucket || bucket.size === 0) return;
  for (const listener of bucket) {
    try {
      listener(payload);
    } catch {
      // Mod event errors are isolated from canonical UI
    }
  }
}

export function subscribeModEvent(name: ModEventName, listener: ModEventListener): () => void {
  let bucket = listeners.get(name);
  if (!bucket) {
    bucket = new Set();
    listeners.set(name, bucket);
  }
  bucket.add(listener);
  return () => {
    bucket.delete(listener);
  };
}

export function emitModThemeChange(theme: string): void {
  for (const listener of themeListeners) {
    try {
      listener(theme);
    } catch {
      // Isolated
    }
  }
}

export function subscribeModThemeChange(listener: (theme: string) => void): () => void {
  themeListeners.add(listener);
  return () => {
    themeListeners.delete(listener);
  };
}
