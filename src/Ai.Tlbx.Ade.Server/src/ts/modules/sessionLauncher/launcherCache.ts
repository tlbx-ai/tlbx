import type { AgentControllerInstallation } from '../../api/types';
import type { LaunchEntry } from '../history/historyDropdown';
import { normalizeLauncherPathKey } from './launcherInit';

export type LauncherSurfaceMode = 'acp' | 'tui';

export interface CachedDirectoryEntry {
  name: string;
  fullPath: string;
  isRoot: boolean;
}

export interface CachedDirectoryListing {
  path: string;
  parentPath: string | null;
  entries: CachedDirectoryEntry[];
  fetchedAt: number;
}

export interface CachedHomeDefaults {
  path: string;
  homePath: string;
  startPath: string;
  fetchedAt: number;
}

const RECENT_PATHS_STORAGE_KEY = 'tlbx.sessionLauncher.recentPaths';
const SURFACE_MODES_STORAGE_KEY = 'tlbx.sessionLauncher.surfaceModes';
const SHOW_CLOUD_TARGETS_STORAGE_KEY = 'tlbx.sessionLauncher.showCloudTargets';
const BOOKMARK_ORDER_STORAGE_KEY = 'tlbx.sessionLauncher.bookmarkOrder';
const MAX_RECENT_PATHS = 12;
const DIRECTORY_CACHE_MAX_ENTRIES = 64;

let cachedInstallations: AgentControllerInstallation[] | null = null;
let cachedHistoryEntries: LaunchEntry[] | null = null;
let cachedConversationDirs: Array<{ path: string; providerHint?: string | null }> | null = null;
const cachedHomeByTarget = new Map<string, CachedHomeDefaults>();
const cachedRootsByTarget = new Map<string, CachedDirectoryEntry[]>();
const cachedDirectories = new Map<string, CachedDirectoryListing>();

function directoryCacheKey(targetId: string, path: string): string {
  return `${targetId}::${normalizeLauncherPathKey(path)}`;
}

export function getCachedInstallations(): AgentControllerInstallation[] | null {
  return cachedInstallations;
}

export function setCachedInstallations(installations: AgentControllerInstallation[]): void {
  cachedInstallations = [...installations];
}

export function getCachedHomeDefaults(targetId: string): CachedHomeDefaults | null {
  return cachedHomeByTarget.get(targetId) ?? null;
}

export function setCachedHomeDefaults(
  targetId: string,
  defaults: Omit<CachedHomeDefaults, 'fetchedAt'>,
): void {
  cachedHomeByTarget.set(targetId, { ...defaults, fetchedAt: Date.now() });
}

export function getCachedTargetRoots(targetId: string): CachedDirectoryEntry[] | null {
  return cachedRootsByTarget.get(targetId) ?? null;
}

export function setCachedTargetRoots(
  targetId: string,
  roots: ReadonlyArray<CachedDirectoryEntry>,
): void {
  cachedRootsByTarget.set(targetId, [...roots]);
}

export function getCachedDirectoryListing(
  targetId: string,
  path: string,
): CachedDirectoryListing | null {
  return cachedDirectories.get(directoryCacheKey(targetId, path)) ?? null;
}

export function setCachedDirectoryListing(
  targetId: string,
  listing: Omit<CachedDirectoryListing, 'fetchedAt'>,
): void {
  const key = directoryCacheKey(targetId, listing.path);
  cachedDirectories.delete(key);
  cachedDirectories.set(key, { ...listing, fetchedAt: Date.now() });
  if (cachedDirectories.size > DIRECTORY_CACHE_MAX_ENTRIES) {
    const oldestKey = cachedDirectories.keys().next().value;
    if (oldestKey !== undefined) {
      cachedDirectories.delete(oldestKey);
    }
  }
}

export function invalidateCachedDirectoryListing(targetId: string, path: string): void {
  cachedDirectories.delete(directoryCacheKey(targetId, path));
}

export function getCachedHistoryEntries(): LaunchEntry[] | null {
  return cachedHistoryEntries;
}

export function setCachedHistoryEntries(entries: LaunchEntry[]): void {
  cachedHistoryEntries = [...entries];
}

export function getCachedConversationDirs(): Array<{
  path: string;
  providerHint?: string | null;
}> | null {
  return cachedConversationDirs;
}

export function setCachedConversationDirs(
  dirs: ReadonlyArray<{ path: string; providerHint?: string | null }>,
): void {
  cachedConversationDirs = [...dirs];
}

export function getRememberedLauncherRecentPaths(): string[] {
  if (typeof localStorage === 'undefined') {
    return [];
  }
  try {
    const raw = localStorage.getItem(RECENT_PATHS_STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw) as unknown;
    return Array.isArray(parsed)
      ? parsed.filter((item): item is string => typeof item === 'string' && item.trim().length > 0)
      : [];
  } catch {
    return [];
  }
}

export function rememberLauncherRecentPath(path: string): void {
  const trimmed = path.trim();
  const key = normalizeLauncherPathKey(trimmed);
  if (!key || typeof localStorage === 'undefined') {
    return;
  }
  try {
    const existing = getRememberedLauncherRecentPaths().filter(
      (item) => normalizeLauncherPathKey(item) !== key,
    );
    const next = [trimmed, ...existing].slice(0, MAX_RECENT_PATHS);
    localStorage.setItem(RECENT_PATHS_STORAGE_KEY, JSON.stringify(next));
  } catch {
    // Ignore storage errors.
  }
}

export function getRememberedSurfaceMode(provider: string): LauncherSurfaceMode {
  const key = provider.trim().toLowerCase();
  if (!key || key === 'terminal' || typeof localStorage === 'undefined') {
    return 'acp';
  }
  try {
    const raw = localStorage.getItem(SURFACE_MODES_STORAGE_KEY);
    if (!raw) return 'acp';
    const parsed = JSON.parse(raw) as Record<string, unknown>;
    return parsed[key] === 'tui' ? 'tui' : 'acp';
  } catch {
    return 'acp';
  }
}

export function rememberSurfaceMode(provider: string, mode: LauncherSurfaceMode): void {
  const key = provider.trim().toLowerCase();
  if (!key || key === 'terminal' || typeof localStorage === 'undefined') {
    return;
  }
  try {
    const raw = localStorage.getItem(SURFACE_MODES_STORAGE_KEY);
    const parsed = raw ? (JSON.parse(raw) as Record<string, string>) : {};
    parsed[key] = mode;
    localStorage.setItem(SURFACE_MODES_STORAGE_KEY, JSON.stringify(parsed));
  } catch {
    // Ignore storage errors.
  }
}

export function getRememberedShowCloudTargets(): boolean {
  if (typeof localStorage === 'undefined') {
    return false;
  }
  try {
    return localStorage.getItem(SHOW_CLOUD_TARGETS_STORAGE_KEY) === '1';
  } catch {
    return false;
  }
}

export function rememberShowCloudTargets(show: boolean): void {
  if (typeof localStorage === 'undefined') {
    return;
  }
  try {
    localStorage.setItem(SHOW_CLOUD_TARGETS_STORAGE_KEY, show ? '1' : '0');
  } catch {
    // Ignore storage errors.
  }
}

export function getRememberedBookmarkOrder(): string[] {
  if (typeof localStorage === 'undefined') {
    return [];
  }
  try {
    const raw = localStorage.getItem(BOOKMARK_ORDER_STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw) as unknown;
    return Array.isArray(parsed)
      ? parsed.filter((item): item is string => typeof item === 'string' && item.trim().length > 0)
      : [];
  } catch {
    return [];
  }
}

export function rememberBookmarkOrder(orderedKeys: ReadonlyArray<string>): void {
  if (typeof localStorage === 'undefined') {
    return;
  }
  try {
    localStorage.setItem(BOOKMARK_ORDER_STORAGE_KEY, JSON.stringify([...orderedKeys]));
  } catch {
    // Ignore storage errors.
  }
}
