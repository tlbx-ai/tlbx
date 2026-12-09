// Legacy HubService was removed and replaced by Link v3 Scopes.
import type { Session } from '../../api/types';
import type { HubMachineState, HubSessionRecord } from './types';

export function refreshHubState(): Promise<void> {
  return Promise.resolve();
}
export function initHubRuntime(): void {}
export function subscribeHubState(_listener: () => void): () => void {
  return () => {};
}
export function isHubSessionId(_sessionId: string | null | undefined): boolean {
  return false;
}
export function getHubMachines(): HubMachineState[] {
  return [];
}
export function getLaunchableHubMachines(): HubMachineState[] {
  return [];
}
export function toHubCompositeId(machineId: string, sessionId: string): string {
  return `hub:${machineId}:${sessionId}`;
}
export function getHubSessionRecord(_sessionId: string): HubSessionRecord | null {
  return null;
}
export function getHubSession(_sessionId: string): Session | null {
  return null;
}
export function getHubSidebarSections(): Array<{
  machine: HubMachineState;
  sessions: Session[];
}> {
  return [];
}
export function getFirstHubSessionId(): string | null {
  return null;
}
