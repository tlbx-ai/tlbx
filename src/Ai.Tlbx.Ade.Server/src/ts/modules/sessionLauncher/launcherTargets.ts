import type { AgentControllerInstallation } from '../../api/types';
import { JS_BUILD_VERSION } from '../../constants';
import { t } from '../i18n';
import type { LaunchEntry } from '../history/historyDropdown';
import type { HubMachineState } from '../hub/types';
import type { SidebarCloudDevice } from '../sidebar/cloudDevicesState';
import type { ScopeBoxPeerInfo } from './launcherApi';
import type { LauncherSurfaceMode } from './launcherCache';
import { resolveTuiCommandForProfile } from './launcherInit';
import type { LauncherRenderProviderDef } from './launcherRender';

export type LauncherProvider = string;
export type LauncherLaunchMode = 'new' | 'resume';
export const LOCAL_TARGET_ID = 'local';
const LAST_PROVIDER_STORAGE_KEY = 'tlbx.sessionLauncher.lastProvider';

export function getRememberedSessionLauncherProvider(): LauncherProvider | null {
  if (typeof localStorage === 'undefined') {
    return null;
  }
  try {
    return localStorage.getItem(LAST_PROVIDER_STORAGE_KEY)?.trim() || null;
  } catch {
    return null;
  }
}

export function rememberSessionLauncherProvider(provider: LauncherProvider): void {
  const normalizedProvider = provider.trim();
  if (!normalizedProvider || typeof localStorage === 'undefined') {
    return;
  }
  try {
    localStorage.setItem(LAST_PROVIDER_STORAGE_KEY, normalizedProvider);
  } catch {
    // Ignore storage failures.
  }
}

export interface LocalSessionLauncherTarget {
  id: typeof LOCAL_TARGET_ID;
  kind: 'local';
}

export interface HubSessionLauncherTarget {
  id: string;
  kind: 'hub';
  machineId: string;
  machineName: string;
  baseUrl: string;
  currentVersion: string | null;
}

export interface CloudSessionLauncherTarget {
  id: string;
  kind: 'cloud';
  cloudDevice: SidebarCloudDevice;
}

export type SessionLauncherTarget =
  LocalSessionLauncherTarget | HubSessionLauncherTarget | CloudSessionLauncherTarget;

export interface SessionLauncherSelection {
  provider: LauncherProvider;
  launchMode: LauncherLaunchMode;
  surfaceMode?: LauncherSurfaceMode;
  tuiCommand?: string | null;
  workingDirectory: string | null;
  resumeThreadId?: string | null;
  agent?: string | null;
  target: SessionLauncherTarget;
  bookmarkEntry?: LaunchEntry | null;
  bookmarkPeerNodeId?: string | null;
  bookmarkPeerName?: string | null;
  cloudLaunch?: {
    device: SidebarCloudDevice;
    prompt: string | null;
    environmentId: string | null;
  } | null;
}

export function buildSessionLauncherTargets(
  machines: ReadonlyArray<HubMachineState>,
  scopePeers: ReadonlyArray<ScopeBoxPeerInfo> = [],
  cloudDevices: ReadonlyArray<SidebarCloudDevice> = [],
): SessionLauncherTarget[] {
  const peerTargets: HubSessionLauncherTarget[] = scopePeers
    .filter((peer) => peer.online)
    .map((peer) => ({
      id: `peer:${peer.nodeId}`,
      kind: 'hub' as const,
      machineId: peer.nodeId,
      machineName: peer.name,
      baseUrl: peer.linkUrl,
      currentVersion: peer.version ?? null,
    }));

  const seenIds = new Set(peerTargets.map((target) => target.machineId));
  const hubTargets: HubSessionLauncherTarget[] = machines
    .filter((machine) => !seenIds.has(machine.machine.id))
    .map((machine) => ({
      id: `hub:${machine.machine.id}`,
      kind: 'hub' as const,
      machineId: machine.machine.id,
      machineName: machine.machine.name,
      baseUrl: machine.machine.baseUrl,
      currentVersion: machine.currentVersion ?? null,
    }));

  const cloudTargets: CloudSessionLauncherTarget[] = cloudDevices
    .filter((device) => device.online && device.supportsCreate)
    .map((device) => ({
      id: `cloud:${device.id}`,
      kind: 'cloud' as const,
      cloudDevice: device,
    }));

  return [{ id: LOCAL_TARGET_ID, kind: 'local' }, ...peerTargets, ...hubTargets, ...cloudTargets];
}

export function isProviderSupportedOnTarget(
  _provider: LauncherProvider,
  _target: SessionLauncherTarget,
): boolean {
  return true;
}

function getMajorMinorVersion(version: string | null | undefined): string | null {
  const match = version?.trim().match(/^v?(\d+)\.(\d+)/i);
  return match ? `${match[1]}.${match[2]}` : null;
}

export function hasMatchingMajorMinorVersion(
  localVersion: string | null | undefined,
  remoteVersion: string | null | undefined,
): boolean {
  const localMajorMinor = getMajorMinorVersion(localVersion);
  const remoteMajorMinor = getMajorMinorVersion(remoteVersion);
  return !localMajorMinor || !remoteMajorMinor || localMajorMinor === remoteMajorMinor;
}

export function getSessionLauncherProviderDefinitions(
  installations: ReadonlyArray<AgentControllerInstallation> = [],
): ReadonlyArray<LauncherRenderProviderDef> {
  return [
    {
      provider: 'terminal',
      title: t('sessionLauncher.terminalTitle'),
      description: t('sessionLauncher.terminalDescription'),
      launchLabel: t('sessionLauncher.startTerminal'),
      tuiCommand: null,
    },
    ...installations.map((installation) => ({
      provider: installation.profile,
      title: installation.name,
      description: `${installation.protocol} · ${installation.command}`,
      launchLabel: installation.name,
      supportsResume: installation.supportsResume,
      tuiCommand: resolveTuiCommandForProfile(installation.profile, installation.command),
    })),
  ];
}

export function getLauncherTargetWarning(target: SessionLauncherTarget): string | null {
  if (target.kind !== 'hub') {
    return null;
  }
  const localVersion = JS_BUILD_VERSION;
  if (!hasMatchingMajorMinorVersion(localVersion, target.currentVersion)) {
    return `${t('sessionLauncher.remoteVersionWarning')} (${target.currentVersion ?? '?'} vs ${localVersion})`;
  }
  return null;
}
