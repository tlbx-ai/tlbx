// Legacy HubService was removed and replaced by Link v3 Scopes.
export function detachHubChannel(_sessionId?: string): void {}
export function attachHubChannel(_compositeId: string): void {}
export function sendHubInput(_sessionId: string, _data: string, _userInput = true): void {}
export function suspendHubChannelForBrowserBackground(): void {}
export function recoverHubChannelAfterBrowserResume(_forceReconnect = false): void {}
export function requestHubBufferRefresh(_sessionId: string): void {}
