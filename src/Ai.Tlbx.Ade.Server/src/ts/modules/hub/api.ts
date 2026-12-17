// Legacy HubService was removed and replaced by Link v3 Scopes.
import type { Session } from '../../api/types';
import type {
  HubMachineState,
  HubMachineUpsertRequest,
  HubPinRequest,
  HubStateResponse,
  HubUpdateRolloutRequest,
  HubUpdateRolloutResponse,
} from './types';

const RETIRED = 'Legacy tlbx Hub has been removed. Use tlbx Link v3 scopes instead.';

export function getHubState(): Promise<HubStateResponse> {
  return Promise.resolve({ machines: [] });
}
export function refreshHubMachine(_machineId: string): Promise<HubMachineState> {
  return Promise.reject(new Error(RETIRED));
}
export function createHubMachine(_request: HubMachineUpsertRequest): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function updateHubMachine(
  _machineId: string,
  _request: HubMachineUpsertRequest,
): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function deleteHubMachine(_machineId: string): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function pinHubMachine(_machineId: string, _request: HubPinRequest = {}): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function clearHubMachinePin(_machineId: string): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function createRemoteSession(
  _machineId: string,
  _request?: Record<string, unknown>,
): Promise<Session> {
  return Promise.reject(new Error(RETIRED));
}
export function deleteRemoteSession(_machineId: string, _sessionId: string): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function renameRemoteSession(
  _machineId: string,
  _sessionId: string,
  _request: { name: string } | string,
): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function createRemoteHistoryEntry(
  _machineId: string,
  _request: Record<string, unknown>,
): Promise<{ id: string }> {
  return Promise.reject(new Error(RETIRED));
}
export function setRemoteSessionBookmark(
  _machineId: string,
  _sessionId: string,
  _bookmarkId: string,
): Promise<void> {
  return Promise.reject(new Error(RETIRED));
}
export function applyHubUpdates(
  _request: HubUpdateRolloutRequest,
): Promise<HubUpdateRolloutResponse> {
  return Promise.reject(new Error(RETIRED));
}
