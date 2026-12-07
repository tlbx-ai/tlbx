export interface SmartInputVisibilityState {
  activeSessionId: string | null | undefined;
  inputMode: string | null | undefined;
  appServerControlActive: boolean;
  tilingActive?: boolean;
  tiledQuickSettingsOpen?: boolean;
}

export function shouldShowDockedSmartInput(state: SmartInputVisibilityState): boolean {
  if (!state.activeSessionId) {
    return false;
  }

  // In tiling mode, desktop ACP tiles render their own per-tile composer while
  // terminal tiles and compact/mobile layouts use direct input without a docked prompt box.
  if (state.tilingActive) {
    return false;
  }

  if (state.appServerControlActive) {
    return true;
  }

  return state.inputMode === 'smartinput' || state.inputMode === 'both';
}

export function shouldShowAppServerControlQuickSettings(state: SmartInputVisibilityState): boolean {
  if (state.tilingActive && !state.tiledQuickSettingsOpen) {
    return false;
  }

  return Boolean(state.activeSessionId) && state.appServerControlActive;
}
