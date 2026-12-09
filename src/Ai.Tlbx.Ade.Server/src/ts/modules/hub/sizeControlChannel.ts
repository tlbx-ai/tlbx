// Legacy HubService was removed and replaced by Link v3 Scopes.
import type { HubMachineState } from './types';

export function syncHubSizeControlMachines(_machines: HubMachineState[]): void {}
export function requestHubTerminalSizeControl(
  _sessionId: string,
  _force?: boolean | number,
  _expectedEpoch?: number | boolean,
): Promise<never> {
  return Promise.reject(new Error('Legacy Hub removed.'));
}
export function requestHubSizeControlForCurrentInput(_sessionId: string): void {}
export function resizeHubTerminalWithControl(
  _sessionId: string,
  _cols: number,
  _rows: number,
  _expectedEpoch?: number | boolean,
): Promise<never> {
  return Promise.reject(new Error('Legacy Hub removed.'));
}
