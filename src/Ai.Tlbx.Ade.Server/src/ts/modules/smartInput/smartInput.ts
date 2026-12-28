/* eslint-disable max-lines -- smartInput.ts remains a legacy integration hub; this change isolates new composer logic without risking a broad same-turn file split. */
/**
 * Smart Input UI
 *
 * The dock can expose an input row, a mode-specific context row,
 * manager automation, and a status rail without splitting those concerns
 * into unrelated sibling bars.
 */

import { requireNativeAgentConsent } from '../appServerControl/nativeAiConsent';
import { isRemoteSessionUnavailable } from '../sidebar/remotePeersState';
import {
  getQuestionAnswer,
  endQuestionAnswer,
  initializeQuestionAnswerBox,
} from './questionAnswer';
import { initializeElevatedBar } from './elevatedBar';
import { initializeSecretPromptBar } from './secretPromptBar';
import { isDesktopWorkspaceVisible, onDesktopStateChange } from '../sidebar/desktop';
import {
  clearPendingComposerPrompts,
  enqueuePendingComposerPrompt,
  getPendingComposerPrompts,
  initializePendingPromptBar,
  interruptBeforeDispatch,
  type PendingComposerPrompt,
} from './pendingPromptBar';
import { uploadRichComposerFile } from './richComposerUpload';
import { RichComposer } from './richComposer';
import {
  forgetPromptDraftSyncSession,
  registerRemotePromptDraftListener,
  schedulePromptDraftSync,
  type SyncedPromptDraft,
} from './draftSync';
import { AgentCommandPalette } from './agentCommandPalette';
import {
  createAgentSessionInfoButton,
  getAgentSessionCommands,
  getPromptSuggestion,
  hasNativeMidTurnSteer,
  dismissPromptSuggestion,
  onPromptSuggestionChanged,
  openAgentSessionDetails,
  sessionToolText,
  setAgentSessionActionHandler,
  type SessionTool,
} from '../agentView/sessionTools';
import {
  bootstrapWorker,
  compactAppServerControlSession,
  forkAppServerControlSession,
  rewindAppServerControlSession,
  setSessionTopic,
} from '../../api/client';
import { openBtwSideChat, syncBtwCardVisibility } from '../agentView/btwOverlay';
import { supportsAppServerControlFastMode } from '../appServerControl/modelOptions';
import {
  orderedRichAttachments,
  prepareSmartInputOutboundPrompt,
} from './smartInputOutboundReferences';
import {
  KEYBOARD_REPLACEMENT_CHANGED,
  openKeyboardReplacement,
  closeKeyboardReplacement,
  returnToNativeKeyboard,
} from '../terminal/keyboardReplacement';
import {
  $actionGraphsOpen,
  $currentSettings,
  $activeSessionId,
  $focusedSessionId,
  $globalHistoryOpen,
  $layout,
  $settingsOpen,
  $voiceAvailable,
  getSession,
  setSession,
} from '../../stores';
import { GOAL_CHANGED_EVENT, openAppServerControlGoalEditor } from '../appServerControl/goals';
import { openSessionAutomation } from '../agentView/sessionAutomation';
import { t } from '../i18n';
import { sendCommandBayPrompt } from '../commandBay/queue';
import { submitSessionText } from '../input/submit';
import { isBracketedPasteEnabled, sendInput } from '../comms';
import {
  APP_SERVER_CONTROL_STOP_CHANGED_EVENT,
  dispatchSubmittedAppServerControlTurn,
  failOptimisticAppServerControlTurn,
  isAppServerControlStopPending,
  submitAppServerControlComposerPrompt,
  createAppServerControlTurnRequest,
  handleAppServerControlEscape,
  hasInterruptibleAppServerControlTurnWork,
  isAppServerControlActiveSession,
  supportsNativeMidTurnSteer,
} from '../appServerControl/input';
import {
  getAppServerControlActiveProvider,
  switchAppServerControlSessionHarness,
} from '../agentView';
import {
  APP_SERVER_CONTROL_QUICK_SETTINGS_CHANGED_EVENT,
  getAppServerControlStartupState,
  configureAppServerControlQuickSettings,
  getAppServerControlQuickSettingsDraft,
  getAppServerControlQuickSettingsProvider,
  setAppServerControlQuickSettingsDraft,
  waitForAppServerControlSessionReady,
} from '../appServerControl/quickSettings';
import {
  setAutomationOverflowProxyAnchor,
  triggerAddAutomation,
  triggerAutomationOverflow,
} from '../managerBar';
import { shouldShowManagerBar } from '../managerBar/visibility';
import { getActiveTab, onTabActivated } from '../sessionTabs';
import { onDevModeChanged } from '../sidebar/voiceSection';
import {
  registerComposerFileDropHandler,
  setupFileDrop,
  showDropToast,
  uploadFile,
} from '../terminal';
import { shouldShowTouchController } from '../touchController/detection';
import { closePopup as closeTouchControllerPopup } from '../touchController/popups';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { isEmbeddedWebPreviewContext } from '../web/webContext';
import { getAdaptiveFooterRailSequence } from './layout';
import {
  clipboardDataMayContainAppServerControlComposerImage,
  extractAppServerControlComposerPasteParts,
  shouldProbeMobileClipboardForComposerImage,
  type AppServerControlComposerPastePart,
  type AppServerControlComposerDraftAttachment,
  MAX_APP_SERVER_CONTROL_IMAGE_BYTES,
  cloneAppServerControlComposerDraftAttachments,
  createAppServerControlComposerDraftAttachment,
  hydrateAppServerControlComposerDraftAttachment,
  isAppServerControlComposerImageFile,
  releaseAppServerControlComposerDraftAttachmentPreviews,
} from './appServerControlAttachments';
import { submitAppServerControlComposerDraft } from './appServerControlAttachmentSubmission';
import {
  isPendingOrAttachingAcpSession,
  resolveLiveAcpSessionId,
  waitForAcpSessionReady,
} from '../appServerControl/optimisticLaunch';
import { prepareSmartInputTerminalTurn } from './smartInputOutboundReferences';
import { PointerClickGuard, SessionSendLock } from './inputGuards';
import { startHistoryion, stopHistoryion } from './transcription';
import { shouldShowDockedSmartInput, type SmartInputVisibilityState } from './visibility';
import { captureImageFromWebcam } from './cameraCapture';
import { openAppServerControlDraftAttachment } from './attachmentDraftOpen';
import { renderAppServerControlAttachmentDraftView } from './attachmentDraftView';
import {
  createSmartInputDom,
  createToolButton,
  createToolButtonsStrip,
  formatAppServerControlQuickSettingsSummary,
  openFileInputPicker as showSmartInputFilePicker,
  renderTerminalStatusRow,
  syncSmartInputComposerExpandToggleState,
  TLBX_INTEGRATION_PROMPT,
  type ToolKind,
} from './smartInputView';
import {
  clearAppServerControlDraftAttachmentsForSession,
  cloneSmartInputPromptHistoryEntry,
  getAppServerControlDraftAttachmentsForSession,
  getSmartInputPromptHistoryForSession,
  loadSmartInputCurrentDraft,
  persistSmartInputCurrentDraft,
  tryParseComposerDraft,
  loadAppServerControlDraftAttachmentsForSession,
  loadSmartInputPromptHistoryForSession,
  pushSmartInputPromptHistoryEntryForSession,
  setAppServerControlDraftAttachmentsForSession,
  type SmartInputPromptHistoryEntry,
} from './smartInputDraftStore';
import {
  isMobileViewport,
  isTouchPrimaryDevice,
  resizeSmartInputTextarea,
} from './smartInputMetrics';
import type { ResumeProvider } from '../providerResume';
import { bindSmartInputGlobalKeyBindings } from './smartInputKeyBindings';
import {
  canUseSmartInputVoice as canUseSmartInputVoiceSupport,
  getMicButtons as getMicButtonsSupport,
  queueFooterReserveSync as queueFooterReserveSyncSupport,
  shouldIgnoreFooterTransientUiDocumentClick as shouldIgnoreFooterTransientUiDocumentClickSupport,
  syncAppServerControlQuickSettingsControls as syncAppServerControlQuickSettingsControlsSupport,
  syncVoiceInputAvailability as syncVoiceInputAvailabilitySupport,
  updateAutoSendVisibility as updateAutoSendVisibilitySupport,
  updateFooterReservedHeight as updateFooterReservedHeightSupport,
} from './footerSupport';
import { getAppServerControlResumeArgs } from './appServerControlResumeButton';
import {
  insertSmartInputLineBreak,
  shouldInsertLineBreakOnEnter,
  shouldSubmitSmartInputOnEnter,
} from './enterBehavior';
import { resolveSmartInputShiftTabAction } from './smartInputTextareaShortcuts';
import {
  cloneSmartInputComposerDraft,
  createSmartInputComposerDraft,
  deleteSmartInputComposerBackward,
  deleteSmartInputComposerForward,
  getSmartInputComposerReferenceIds,
  getSmartInputComposerReferenceIdsInSelection,
  getSmartInputComposerText,
  hasSmartInputComposerReferences,
  insertSmartInputComposerReference,
  insertSmartInputComposerReferences,
  insertSmartInputComposerText,
  normalizeSmartInputComposerSelection,
  pruneSmartInputComposerReferences,
  replaceSmartInputComposerText,
  type SmartInputComposerDraft,
  type SmartInputComposerReferenceKind,
  type SmartInputComposerResolvedReference,
  type SmartInputComposerSelection,
} from './smartInputComposerDraft';
import {
  buildSmartInputTextReferenceFile,
  getSmartInputTextReferenceStats,
  shouldConvertPastedTextToSmartInputReference,
} from './smartInputTextReferences';

let footerDock: HTMLDivElement | null = null;
let footerPrimaryHost: HTMLDivElement | null = null;
let footerContextHost: HTMLDivElement | null = null;
let footerStatusHost: HTMLDivElement | null = null;
let dockedBar: HTMLDivElement | null = null;
let touchControllerEl: HTMLElement | null = null;
let richComposer: RichComposer | null = null;
let activeTextarea: HTMLTextAreaElement | null = null;
let syncQuestionAnswerBox: (() => void) | null = null;
let elevatedVisible = false;
let secretPromptVisible = false;
let syncElevatedBar: (() => void) | null = null;
let syncSecretPromptBar: (() => void) | null = null;

function hasApprovalBarVisible(): boolean {
  return !isDesktopWorkspaceVisible() && (elevatedVisible || secretPromptVisible);
}
let syncPendingPromptBar: (() => void) | null = null;
let composerExpandBtn: HTMLButtonElement | null = null;
let sendBtn: HTMLButtonElement | null = null;
let toolsToggleBtn: HTMLButtonElement | null = null;
let toolsPanel: HTMLDivElement | null = null;
let toolButtonsStrip: HTMLDivElement | null = null;
let inlineToolHost: HTMLDivElement | null = null;
let appServerControlAttachmentHost: HTMLDivElement | null = null;
let sharedPhotoInput: HTMLInputElement | null = null;
let sharedAttachInput: HTMLInputElement | null = null;
let toolsPanelOpen = false;
let mobileTouchControllerHost: HTMLDivElement | null = null;
let appServerControlQuickSettingsRow: HTMLDivElement | null = null;
let appServerControlQuickSettingsActions: HTMLDivElement | null = null;
let appServerControlModelSelect: HTMLSelectElement | null = null;
let appServerControlEffortSelect: HTMLSelectElement | null = null;
let appServerControlFastToggle: HTMLButtonElement | null = null;
let appServerControlPlanSelect: HTMLSelectElement | null = null;
let appServerControlPermissionSelect: HTMLSelectElement | null = null;
let appServerControlSettingsSummaryBtn: HTMLButtonElement | null = null;
let autoSendEnabled =
  typeof localStorage !== 'undefined' && typeof localStorage.getItem === 'function'
    ? localStorage.getItem('smartinput-autosend') === 'true'
    : false;
let keysExpanded = false;
let isRecording = false;
let pendingMicPinSessionId: string | null = null;
let lastSessionId: string | null = null;
let appServerControlQuickSettingsSheetOpen = false;
let sendAutoSendLongPressTimer: number | null = null;
const sendClicks = new PointerClickGuard();
const toolsClicks = new PointerClickGuard();
const terminalSends = new SessionSendLock();
let footerResizeQueued = false;
let footerResizeObserver: ResizeObserver | null = null;
let lastReservedFooterHeightPx = Number.NaN;
let releaseComposerExpandedBackButtonLayer: (() => void) | null = null;
let lastAppliedComposerExpanded = false;
let tiledSettingsSessionId: string | null = null;
let tiledSettingsHost: HTMLElement | null = null;
let tiledSettingsTriggerBtn: HTMLButtonElement | null = null;
let tiledToolsSessionId: string | null = null;
let tiledToolsHost: HTMLElement | null = null;
let tiledToolsTriggerBtn: HTMLButtonElement | null = null;
let tiledComposerHooks: {
  insertText: (sessionId: string, text: string) => boolean;
  onFilesSelected: (sessionId: string, files: readonly File[]) => Promise<boolean | 'failed'>;
} | null = null;

const AUTO_SEND_LONG_PRESS_MS = 520;
const sessionDrafts = new Map<string, SmartInputComposerDraft>();
let suppressOutgoingDraftSync = false;
const appServerControlAttachmentDrafts = new Map<
  string,
  AppServerControlComposerDraftAttachment[]
>();
const sessionPromptHistories = new Map<string, SmartInputPromptHistoryEntry[]>();
const sessionPromptHistoryNavigation = new Map<string, SmartInputPromptHistoryNavigationState>();
const sessionPinnedTools = new Map<string, ToolKind[]>();
const sessionComposerExpanded = new Map<string, boolean>();
const sessionComposerPendingOperations = new Map<string, Promise<void>>();
const sessionComposerLastPasteEventAtMs = new Map<string, number>();
let agentCommandPalette: AgentCommandPalette | null = null;

let appServerControlResumeConversationHandler:
  | ((args: {
      sessionId: string;
      provider: ResumeProvider;
      providerLabel?: string | null;
      workingDirectory: string;
    }) => void | Promise<void>)
  | null = null;

function setTouchKeysExpanded(expanded: boolean): void {
  keysExpanded = expanded;
  if (expanded) {
    setToolsPanelOpen(false);
    openKeyboardReplacement();
  } else {
    closeKeyboardReplacement();
  }
  if (!expanded) {
    closeTouchControllerPopup();
    touchControllerEl?.classList.remove('visible');
  }
  syncSmartInputVisibility();
}

function isComposerExpanded(sessionId: string | null | undefined): boolean {
  return sessionId ? sessionComposerExpanded.get(sessionId) === true : false;
}

function setComposerExpandedForSession(sessionId: string, expanded: boolean): void {
  if (expanded) {
    sessionComposerExpanded.set(sessionId, true);
    return;
  }

  sessionComposerExpanded.delete(sessionId);
}

function setActiveSessionComposerExpanded(expanded: boolean): void {
  const sessionId = $activeSessionId.get();
  if (!sessionId || expanded === isComposerExpanded(sessionId)) {
    return;
  }

  if (expanded) {
    closeFooterTransientUi();
  }

  setComposerExpandedForSession(sessionId, expanded);
  syncSmartInputVisibility(true);
}

function collapseComposerAfterSuccessfulSend(sessionId: string): void {
  if (!isComposerExpanded(sessionId)) {
    return;
  }

  if ($activeSessionId.get() === sessionId) {
    setActiveSessionComposerExpanded(false);
    return;
  }

  setComposerExpandedForSession(sessionId, false);
}

function syncComposerExpandedBackButtonLayer(expanded: boolean): void {
  if (expanded) {
    if (!releaseComposerExpandedBackButtonLayer) {
      releaseComposerExpandedBackButtonLayer = registerBackButtonLayer(() => {
        setActiveSessionComposerExpanded(false);
      });
    }
    return;
  }

  releaseComposerExpandedBackButtonLayer?.();
  releaseComposerExpandedBackButtonLayer = null;
}

interface SmartInputPromptHistoryNavigationState {
  baseline: SmartInputPromptHistoryEntry;
  index: number;
}

interface AdaptiveFooterLayoutState {
  activeSessionId: string | null | undefined;
  appServerControlActive: boolean;
  showInput: boolean;
  showAutomation: boolean;
  showContext: boolean;
  showStatus: boolean;
  showFooter: boolean;
  isMobile: boolean;
  glassEnabled: boolean;
  inputMode: string | null | undefined;
  touchControlsAvailable: boolean;
  touchControlsExpanded: boolean;
}

let appServerControlHandoffHandler: ((sessionId: string) => void) | undefined;

export function setAppServerControlHandoffHandler(handler: (sessionId: string) => void): void {
  appServerControlHandoffHandler = handler;
}

export function setAppServerControlResumeConversationHandler(
  handler:
    | ((args: {
        sessionId: string;
        provider: ResumeProvider;
        providerLabel?: string | null;
        workingDirectory: string;
      }) => void | Promise<void>)
    | null,
): void {
  appServerControlResumeConversationHandler = handler;
  syncSmartInputVisibility();
}

function getSmartInputVisibilityState(): SmartInputVisibilityState {
  const activeSessionId = $activeSessionId.get();
  return {
    activeSessionId,
    inputMode: $currentSettings.get()?.inputMode,
    appServerControlActive: isAppServerControlActiveSession(activeSessionId),
    tilingActive: Boolean($layout.get().root),
    tiledQuickSettingsOpen: Boolean(tiledSettingsHost),
  };
}

/** Files and full-surface overlays leave no terminal input controls in the workspace. */
function isFooterSuppressed(): boolean {
  const sessionId = $activeSessionId.get();
  return (
    $settingsOpen.get() ||
    $actionGraphsOpen.get() ||
    $globalHistoryOpen.get() ||
    isDesktopWorkspaceVisible() ||
    Boolean($layout.get().root) ||
    (!!sessionId && getActiveTab(sessionId) === 'files')
  );
}

function getAdaptiveFooterLayoutState(): AdaptiveFooterLayoutState {
  const visibilityState = getSmartInputVisibilityState();
  const settings = $currentSettings.get();
  const activeSessionId = visibilityState.activeSessionId ?? null;
  const settingsOpen = isFooterSuppressed();
  const isMobile = isMobileViewport();
  const appServerControlActive = visibilityState.appServerControlActive;
  const showInput = !settingsOpen && shouldShowDockedSmartInput(visibilityState);
  const showAutomation =
    !settingsOpen && shouldShowManagerBar(settings?.managerBarEnabled, activeSessionId);
  const touchControlsAvailable = resolveTouchControlsAvailable({
    activeSessionId,
    isMobile,
    appServerControlActive,
  });
  const showContext = settingsOpen
    ? false
    : resolveShowContext({
        isMobile,
        appServerControlActive,
        touchControlsAvailable,
      });
  const showStatus = settingsOpen
    ? false
    : resolveShowStatus({
        activeSessionId,
        isMobile,
        appServerControlActive,
        showInput,
      });
  const showFooter = settingsOpen
    ? false
    : resolveShowFooter({
        activeSessionId,
        showAutomation,
        showContext,
        showInput,
        showStatus,
      });
  const transparency = settings?.terminalTransparency ?? settings?.uiTransparency ?? 0;

  return {
    activeSessionId,
    appServerControlActive,
    showInput,
    showAutomation,
    showContext,
    showStatus,
    showFooter,
    isMobile,
    glassEnabled: !isMobile && transparency > 0,
    inputMode: settings?.inputMode,
    touchControlsAvailable,
    touchControlsExpanded: touchControlsAvailable && keysExpanded,
  };
}

function setFooterResizeQueued(queued: boolean): void {
  footerResizeQueued = queued;
}

function setLastReservedFooterHeightPx(value: number): void {
  lastReservedFooterHeightPx = value;
}

function resolveTouchControlsAvailable(args: {
  activeSessionId: string | null;
  isMobile: boolean;
  appServerControlActive: boolean;
}): boolean {
  return (
    Boolean(args.activeSessionId) &&
    !args.appServerControlActive &&
    args.isMobile &&
    shouldShowTouchController()
  );
}

function resolveShowContext(args: {
  isMobile: boolean;
  appServerControlActive: boolean;
  touchControlsAvailable: boolean;
}): boolean {
  return args.touchControlsAvailable;
}

function resolveShowStatus(args: {
  activeSessionId: string | null;
  isMobile: boolean;
  appServerControlActive: boolean;
  showInput: boolean;
}): boolean {
  return (
    args.appServerControlActive ||
    (Boolean(args.activeSessionId) && (args.isMobile || args.showInput))
  );
}

function resolveShowFooter(args: {
  activeSessionId: string | null;
  showAutomation: boolean;
  showContext: boolean;
  showInput: boolean;
  showStatus: boolean;
}): boolean {
  return (
    Boolean(args.activeSessionId) &&
    (args.showInput || args.showAutomation || args.showContext || args.showStatus)
  );
}

function getAppServerControlDraftAttachments(
  sessionId: string | null,
): AppServerControlComposerDraftAttachment[] {
  if (sessionId && !appServerControlAttachmentDrafts.has(sessionId)) {
    const persistedAttachments = loadAppServerControlDraftAttachmentsForSession(sessionId);
    if (persistedAttachments.length > 0) {
      appServerControlAttachmentDrafts.set(sessionId, persistedAttachments);
    }
  }

  return getAppServerControlDraftAttachmentsForSession(appServerControlAttachmentDrafts, sessionId);
}

function setAppServerControlDraftAttachments(
  sessionId: string,
  attachments: readonly AppServerControlComposerDraftAttachment[],
): void {
  setAppServerControlDraftAttachmentsForSession(
    appServerControlAttachmentDrafts,
    sessionId,
    attachments,
  );
  if (!suppressOutgoingDraftSync) {
    schedulePromptDraftSync(sessionId, sessionDrafts.get(sessionId) ?? null, attachments, true);
  }
}

function clearAppServerControlDraftAttachments(sessionId: string, revokePreviews = true): void {
  clearAppServerControlDraftAttachmentsForSession(
    appServerControlAttachmentDrafts,
    sessionId,
    revokePreviews,
  );
  if (!suppressOutgoingDraftSync) {
    schedulePromptDraftSync(sessionId, sessionDrafts.get(sessionId) ?? null, [], true);
  }
}

function getSessionPromptHistory(sessionId: string | null): SmartInputPromptHistoryEntry[] {
  if (sessionId && !sessionPromptHistories.has(sessionId)) {
    const persistedHistory = loadSmartInputPromptHistoryForSession(sessionId);
    if (persistedHistory.length > 0) {
      sessionPromptHistories.set(sessionId, persistedHistory);
    }
  }

  return getSmartInputPromptHistoryForSession(sessionPromptHistories, sessionId);
}

function resetPromptHistoryNavigation(sessionId: string | null): void {
  if (!sessionId) {
    return;
  }

  sessionPromptHistoryNavigation.delete(sessionId);
}

function getPromptHistoryQuickSettingsSnapshot(
  sessionId: string,
): SmartInputPromptHistoryEntry['quickSettings'] {
  if (!isAppServerControlActiveSession(sessionId)) {
    return null;
  }

  return getAppServerControlQuickSettingsDraft(sessionId);
}

function createCurrentPromptHistoryEntry(sessionId: string): SmartInputPromptHistoryEntry {
  return {
    composerDraft: cloneSmartInputComposerDraft(getSessionDraft(sessionId)),
    attachments: cloneAppServerControlComposerDraftAttachments(
      orderedRichAttachments(
        getSessionDraft(sessionId),
        getAppServerControlDraftAttachments(sessionId),
      ),
    ),
    quickSettings: getPromptHistoryQuickSettingsSnapshot(sessionId),
  };
}

function pushCurrentPromptToHistory(sessionId: string): void {
  pushSmartInputPromptHistoryEntryForSession(
    sessionPromptHistories,
    sessionId,
    createCurrentPromptHistoryEntry(sessionId),
  );
  resetPromptHistoryNavigation(sessionId);
}

function buildSmartInputReferenceTokenText(label: string): string {
  return `[${label}]`;
}

function formatSmartInputReferenceCountLabel(
  count: number,
  singularKey: string,
  pluralKey: string,
): string {
  return `${count.toString()} ${t(count === 1 ? singularKey : pluralKey)}`;
}

function formatTextReferenceDetail(args: { charCount: number; lineCount: number }): string {
  const lineLabel = formatSmartInputReferenceCountLabel(
    args.lineCount,
    'smartInput.referenceLineLabelSingular',
    'smartInput.referenceLineLabelPlural',
  );
  const charLabel = formatSmartInputReferenceCountLabel(
    args.charCount,
    'smartInput.referenceCharLabelSingular',
    'smartInput.referenceCharLabelPlural',
  );
  return `${lineLabel} - ${charLabel}`;
}

function formatSmartInputReferenceLabel(
  kind: SmartInputComposerReferenceKind,
  ordinal: number,
): string {
  const prefix =
    kind === 'image'
      ? t('smartInput.referenceImage')
      : kind === 'file'
        ? t('smartInput.referenceFile')
        : t('smartInput.referenceText');
  return `${prefix} ${ordinal.toString()}`;
}

function resolveComposerReference(
  sessionId: string,
  referenceId: string,
): SmartInputComposerResolvedReference | null {
  const attachment = getAppServerControlDraftAttachments(sessionId).find(
    (candidate) => candidate.id === referenceId,
  );
  if (!attachment?.referenceLabel || !attachment.referenceKind) {
    return null;
  }

  const tokenLabel =
    attachment.referenceKind === 'text' &&
    attachment.referenceLineCount !== null &&
    attachment.referenceCharCount !== null
      ? `${attachment.referenceLabel} - ${formatTextReferenceDetail({
          lineCount: attachment.referenceLineCount,
          charCount: attachment.referenceCharCount,
        })}`
      : attachment.referenceLabel;

  return {
    referenceId,
    kind: attachment.referenceKind,
    label: tokenLabel,
    tokenText: buildSmartInputReferenceTokenText(tokenLabel),
  };
}

function focusSmartInput(): void {
  const sessionId = $activeSessionId.get();
  if (sessionId && richComposer?.isActive(sessionId)) richComposer.focus();
  else activeTextarea?.focus({ preventScroll: true });
}

function closeQuestionCommandPalette(): void {
  if (getQuestionAnswer($activeSessionId.get() ?? '')) agentCommandPalette?.close();
}

function handleRichComposerKeydown(event: KeyboardEvent): boolean {
  closeQuestionCommandPalette();
  if (agentCommandPalette?.keydown(event)) return true;
  if (handleSmartInputShiftTabShortcut(event)) return true;
  if (activeTextarea && handlePromptHistoryKeydown(event, activeTextarea)) return true;
  if (event.key === 'Escape') {
    event.preventDefault();
    const sessionId = $activeSessionId.get();
    if (isComposerExpanded(sessionId)) setActiveSessionComposerExpanded(false);
    else if (sessionId) void handleAppServerControlEscape(sessionId);
    return true;
  }
  const enterOptions = { preferLineBreakOnEnter: isTouchPrimaryDevice() };
  if (shouldInsertLineBreakOnEnter(event, enterOptions)) {
    event.preventDefault();
    richComposer?.insertText('\n');
    return true;
  }
  if (shouldSubmitSmartInputOnEnter(event, enterOptions) && activeTextarea) {
    event.preventDefault();
    void sendText(activeTextarea);
    return true;
  }
  return false;
}

function stageOptimisticRichComposerFile(
  sessionId: string,
  file: File,
  signal?: AbortSignal,
): {
  attachment: AppServerControlComposerDraftAttachment;
  done: Promise<AppServerControlComposerDraftAttachment>;
} {
  const attachment = isAppServerControlComposerImageFile(file)
    ? createImageDraftAttachmentWithReference(sessionId, file, null)
    : createAppServerControlComposerDraftAttachment(sessionId, file, null, file);
  if (attachment.kind === 'file') {
    attachment.referenceKind = 'file';
    attachment.referenceOrdinal = allocateSessionReferenceOrdinal(sessionId, 'file');
    attachment.referenceLabel = formatSmartInputReferenceLabel('file', attachment.referenceOrdinal);
  }
  setAppServerControlDraftAttachments(sessionId, [
    ...getAppServerControlDraftAttachments(sessionId),
    attachment,
  ]);
  const done = uploadRichComposerFile({
    sessionId,
    file,
    uploadFile,
    ...(signal ? { signal } : {}),
    tooLarge: t('smartInput.imageTooLarge'),
    failed: t('smartInput.attachmentUploadFailed'),
  }).then(
    (path) => {
      attachment.uploadedPath = path;
      attachment.file = null;
      const current = getAppServerControlDraftAttachments(sessionId);
      if (current.some((item) => item.id === attachment.id)) {
        setAppServerControlDraftAttachments(sessionId, [...current]);
      }
      return attachment;
    },
    (error: unknown) => {
      const current = getAppServerControlDraftAttachments(sessionId);
      if (current.some((item) => item.id === attachment.id)) {
        setAppServerControlDraftAttachments(
          sessionId,
          current.filter((item) => item.id !== attachment.id),
        );
      }
      throw error;
    },
  );
  return { attachment, done };
}

async function stageRichComposerFile(
  sessionId: string,
  file: File,
  originalPath?: string,
  signal?: AbortSignal,
): Promise<AppServerControlComposerDraftAttachment> {
  const path = await uploadRichComposerFile({
    sessionId,
    file,
    uploadFile,
    ...(originalPath ? { originalPath } : {}),
    ...(signal ? { signal } : {}),
    tooLarge: t('smartInput.imageTooLarge'),
    failed: t('smartInput.attachmentUploadFailed'),
  });
  const attachment = isAppServerControlComposerImageFile(file)
    ? createImageDraftAttachmentWithReference(sessionId, file, path)
    : createAppServerControlComposerDraftAttachment(sessionId, file, path);
  if (attachment.kind === 'file') {
    attachment.referenceKind = 'file';
    attachment.referenceOrdinal = allocateSessionReferenceOrdinal(sessionId, 'file');
    attachment.referenceLabel = formatSmartInputReferenceLabel('file', attachment.referenceOrdinal);
  }
  setAppServerControlDraftAttachments(sessionId, [
    ...getAppServerControlDraftAttachments(sessionId),
    attachment,
  ]);
  return attachment;
}

async function stageRichComposerText(
  sessionId: string,
  text: string,
  signal: AbortSignal,
): Promise<AppServerControlComposerDraftAttachment> {
  const file = buildSmartInputTextReferenceFile(text);
  const path = await uploadRichComposerFile({
    sessionId,
    file,
    uploadFile,
    signal,
    tooLarge: t('smartInput.imageTooLarge'),
    failed: t('smartInput.attachmentUploadFailed'),
  });
  const attachment = createTextDraftAttachmentWithReference(sessionId, file, path, text);
  setAppServerControlDraftAttachments(sessionId, [
    ...getAppServerControlDraftAttachments(sessionId),
    attachment,
  ]);
  return attachment;
}

function setComposerMediaInputsDisabled(disabled: boolean): void {
  if (sharedAttachInput) sharedAttachInput.disabled = disabled;
  if (sharedPhotoInput) sharedPhotoInput.disabled = disabled;
  for (const button of footerDock?.querySelectorAll<HTMLButtonElement>(
    '[data-tool="attach"], [data-tool="photo"]',
  ) ?? [])
    button.disabled = disabled;
}

function hasCachedAppServerControlQuickSettings(sessionId: string): boolean {
  const draft = getAppServerControlQuickSettingsDraft(sessionId);
  return Boolean(
    draft.model ||
    (draft.modelOptions && draft.modelOptions.length > 0) ||
    (draft.configOptions && draft.configOptions.length > 0),
  );
}

function canUseOptimisticAppServerControlSurface(
  sessionId: string | null | undefined,
  startupState: ReturnType<typeof getAppServerControlStartupState>,
): boolean {
  if (!sessionId || startupState !== 'loading') return false;
  return (
    isPendingOrAttachingAcpSession(sessionId) || hasCachedAppServerControlQuickSettings(sessionId)
  );
}

function syncRichComposerInputLock(): void {
  const sessionId = $activeSessionId.get();
  const appServerActive = Boolean(sessionId && isAppServerControlActiveSession(sessionId));
  const startupState = sessionId ? getAppServerControlStartupState(sessionId) : 'loading';
  const resuming = appServerActive && startupState === 'resuming';
  const submitting = Boolean(
    sessionId && richComposer?.isActive(sessionId) && richComposer.isSubmitting(sessionId),
  );
  const locked = resuming || submitting;
  if (sendBtn) sendBtn.disabled = appServerActive && (locked || startupState === 'failed');
  if (footerDock) footerDock.dataset.appServerControlResuming = resuming ? 'true' : 'false';
  setComposerMediaInputsDisabled(locked);
}

function insertAgentCommand(sessionId: string, text: string): void {
  if ($activeSessionId.get() !== sessionId || !activeTextarea) return;
  setSessionDraftText(sessionId, text);
  renderSessionDraftIntoTextarea(sessionId, activeTextarea);
  richComposer?.focus();
}

function runBtwCommand(sessionId: string, question: string): Promise<void> {
  openBtwSideChat(sessionId, question);
  return Promise.resolve();
}

async function runForkCommand(sessionId: string, title: string): Promise<void> {
  const result = await forkAppServerControlSession(sessionId, { title: title || null });
  setSession(result.session);
  window.dispatchEvent(
    new CustomEvent('tlbx:activate-agent-session', { detail: { session: result.session } }),
  );
  const msg =
    result.mode === 'native' ? sessionToolText('forkedNative') : sessionToolText('forkedHandoff');
  showDropToast(msg);
}

async function runClearCommand(sessionId: string): Promise<void> {
  const current = getSession(sessionId);
  const provider =
    getAppServerControlQuickSettingsProvider(sessionId) ??
    getAppServerControlActiveProvider(sessionId) ??
    current?.profileHint ??
    'codex';
  const { data } = await bootstrapWorker({
    cols: 120,
    rows: 36,
    workingDirectory: current?.currentDirectory ?? null,
    profile: provider,
    appServerControlOnly: true,
    agentControlled: false,
    injectGuidance: false,
    launchDelayMs: 0,
    slashCommands: [],
    slashCommandDelayMs: 0,
  });
  if (data?.session) {
    setSession(data.session);
    window.dispatchEvent(
      new CustomEvent('tlbx:activate-agent-session', { detail: { session: data.session } }),
    );
  }
}

async function runSettingsSlashCommand(
  sessionId: string,
  action: 'model' | 'effort' | 'fast',
  args: string,
): Promise<void> {
  if (action === 'model') {
    if (args) await configureAppServerControlQuickSettings(sessionId, { model: args });
    else {
      appServerControlModelSelect?.focus();
      appServerControlModelSelect?.click();
    }
    return;
  }
  if (action === 'effort') {
    if (args)
      await configureAppServerControlQuickSettings(sessionId, { effort: args.toLowerCase() });
    else appServerControlEffortSelect?.focus();
    return;
  }
  const draft = getAppServerControlQuickSettingsDraft(sessionId);
  const lower = args.toLowerCase();
  const next =
    lower === 'on' ? 'on' : lower === 'off' ? 'off' : draft.fastMode === 'on' ? 'off' : 'on';
  await configureAppServerControlQuickSettings(sessionId, { fastMode: next });
}

const SESSION_TOOL_HANDLERS: Record<
  SessionTool,
  (sessionId: string, args: string) => Promise<void> | void
> = {
  status: (sid) => {
    openAgentSessionDetails(sid, 'status');
  },
  usage: (sid) => {
    openAgentSessionDetails(sid, 'usage');
  },
  history: (sid) => {
    openAgentSessionDetails(sid, 'history');
  },
  help: (sid) => {
    openAgentSessionDetails(sid, 'help');
  },
  goal: (sid) => {
    openAppServerControlGoalEditor(sid);
  },
  compact: async (sid, args) => {
    await compactAppServerControlSession(sid, args || null);
  },
  rewind: async (sid, args) => {
    const unrevert = args.toLowerCase() === 'redo';
    await rewindAppServerControlSession(sid, { unrevert });
    showDropToast(unrevert ? sessionToolText('rewindRedone') : sessionToolText('rewindDone'));
  },
  btw: runBtwCommand,
  fork: runForkCommand,
  rename: async (sid, args) => {
    if (!args) throw new Error(sessionToolText('renameRequiresTitle'));
    const updated = await setSessionTopic(sid, args);
    setSession(updated);
    showDropToast(sessionToolText('renamed'));
  },
  clear: runClearCommand,
  model: (sid, args) => runSettingsSlashCommand(sid, 'model', args),
  effort: (sid, args) => runSettingsSlashCommand(sid, 'effort', args),
  fast: (sid, args) => runSettingsSlashCommand(sid, 'fast', args),
  handoff: (sid) => {
    appServerControlHandoffHandler?.(sid);
  },
  automate: openSessionAutomation,
  resume: async (sid) => {
    const resumeArgs = getAppServerControlResumeArgs(sid);
    if (resumeArgs && appServerControlResumeConversationHandler) {
      await appServerControlResumeConversationHandler(resumeArgs);
    }
  },
};

async function executeAgentSessionTool(
  sessionId: string,
  action: SessionTool,
  args = '',
): Promise<void> {
  if (getAppServerControlStartupState(sessionId) === 'resuming') return;
  await SESSION_TOOL_HANDLERS[action](sessionId, args.trim());
}

export async function executeAgentSlashCommand(sessionId: string, text: string): Promise<boolean> {
  const match = /^\/([a-z][\w:-]*)(?:\s+(.*))?$/is.exec(text.trim());
  if (!match) return false;
  const name = (match[1] ?? '').toLowerCase();
  const rawArgs = match[2]?.trim() ?? '';
  const command = getAgentSessionCommands(sessionId).find(
    (entry) => entry.name.toLowerCase() === name,
  );
  if (!command) throw new Error(sessionToolText('unknownCommand'));
  if (!command.local) return false;
  if (rawArgs && !command.acceptsArgs) throw new Error(sessionToolText('noArguments'));
  const tool: SessionTool = name === 'context' ? 'usage' : (name as SessionTool);
  await executeAgentSessionTool(sessionId, tool, rawArgs);
  return true;
}

function initializeRichComposer(textarea: HTMLTextAreaElement): void {
  setAgentSessionActionHandler((sessionId, action, args) =>
    executeAgentSessionTool(sessionId, action, args).catch((error: unknown) => {
      showDropToast(String(error));
    }),
  );
  $activeSessionId.subscribe((sessionId) => {
    syncBtwCardVisibility(sessionId);
  });
  agentCommandPalette = new AgentCommandPalette((sessionId, command) => {
    if (command.local && !command.requiresArgs) {
      if (activeTextarea) clearSubmittedSmartInputState(sessionId, activeTextarea);
      void executeAgentSessionTool(sessionId, command.name as SessionTool).catch(
        (error: unknown) => {
          showDropToast(String(error));
        },
      );
    } else
      insertAgentCommand(
        sessionId,
        `/${command.name}${command.inputHint || command.acceptsArgs ? ' ' : ''}`,
      );
  });
  window.addEventListener('tlbx:insert-agent-command', (event) => {
    const detail = (event as CustomEvent<{ sessionId: string; text: string }>).detail;
    insertAgentCommand(detail.sessionId, detail.text);
  });
  onPromptSuggestionChanged((id) => {
    if (richComposer?.isActive(id)) richComposer.refreshSuggestion();
  });
  richComposer = new RichComposer({
    suggestion: (id) =>
      $activeSessionId.get() === id && !getQuestionAnswer(id) ? getPromptSuggestion(id) : undefined,
    dismissSuggestion: dismissPromptSuggestion,
    notice: showDropToast,
    changed: (sessionId, draft, edited) => {
      if (edited) resetPromptHistoryNavigation(sessionId);
      const previous = getSessionDraft(sessionId);
      for (const kind of ['image', 'file', 'text'] as const)
        draft.nextOrdinalByKind[kind] = Math.max(
          draft.nextOrdinalByKind[kind] ?? 1,
          previous.nextOrdinalByKind[kind] ?? 1,
        );
      setSessionDraft(sessionId, draft);
      if ($activeSessionId.get() === sessionId) textarea.value = getSessionDraftText(sessionId);
      queueFooterReserveSync();
      if (
        richComposer &&
        $activeSessionId.get() === sessionId &&
        getSmartInputComposerReferenceIds(draft).length === 0
      )
        agentCommandPalette?.update(
          sessionId,
          getQuestionAnswer(sessionId) ? '' : getSessionDraftText(sessionId),
          richComposer.host,
        );
    },
    keydown: handleRichComposerKeydown,
    submissionChanged: syncRichComposerInputLock,
    focus: () => {
      queueFooterReserveSync();
      requestAnimationFrame(() => {
        scrollFooterDockForTextareaFocus();
      });
    },
    stageFile: stageRichComposerFile,
    stageFileOptimistic: stageOptimisticRichComposerFile,
    stageText: stageRichComposerText,
    attachments: getAppServerControlDraftAttachments,
    open: (sessionId, attachment) => {
      void openAppServerControlDraftAttachment(
        sessionId,
        attachment,
        orderedRichAttachments(
          getSessionDraft(sessionId),
          getAppServerControlDraftAttachments(sessionId),
        ),
      );
    },
    pending: enqueueComposerPendingOperation,
  });
  textarea.before(richComposer.host);
}

function getSessionDraft(sessionId: string | null): SmartInputComposerDraft {
  if (!sessionId) {
    return createSmartInputComposerDraft();
  }

  if (!sessionDrafts.has(sessionId)) {
    const persisted = loadSmartInputCurrentDraft(sessionId);
    if (persisted)
      sessionDrafts.set(
        sessionId,
        pruneSmartInputComposerReferences(
          persisted,
          new Set(
            getAppServerControlDraftAttachments(sessionId).map((attachment) => attachment.id),
          ),
        ),
      );
  }
  return sessionDrafts.get(sessionId) ?? createSmartInputComposerDraft();
}

function getSessionDraftText(sessionId: string | null): string {
  if (!sessionId) {
    return '';
  }

  return getSmartInputComposerText(getSessionDraft(sessionId), (referenceId) =>
    resolveComposerReference(sessionId, referenceId),
  );
}

function setSessionDraft(sessionId: string, draft: SmartInputComposerDraft): void {
  const validReferenceIds = new Set(
    getAppServerControlDraftAttachments(sessionId).map((attachment) => attachment.id),
  );
  const normalizedDraft = pruneSmartInputComposerReferences(draft, validReferenceIds);
  if (
    !normalizedDraft.richDoc &&
    normalizedDraft.parts.length === 0 &&
    Object.keys(normalizedDraft.nextOrdinalByKind).length === 0
  ) {
    sessionDrafts.delete(sessionId);
    persistSmartInputCurrentDraft(sessionId, null);
    if (!suppressOutgoingDraftSync) {
      schedulePromptDraftSync(
        sessionId,
        null,
        getAppServerControlDraftAttachments(sessionId),
        false,
      );
    }
    return;
  }

  sessionDrafts.set(sessionId, normalizedDraft);
  persistSmartInputCurrentDraft(sessionId, normalizedDraft);
  if (!suppressOutgoingDraftSync) {
    schedulePromptDraftSync(
      sessionId,
      normalizedDraft,
      getAppServerControlDraftAttachments(sessionId),
      false,
    );
  }
}

export function setSmartInputHandoffDraft(sessionId: string, path: string): void {
  const name = path.split(/[\\/]/).pop() ?? 'history';
  const isChat = name.endsWith('.jsonl');
  const attachment = createAppServerControlComposerDraftAttachment(
    sessionId,
    { name, size: 0, type: isChat ? 'application/jsonl' : 'text/plain' },
    path,
  );
  attachment.referenceKind = 'file';
  attachment.referenceLabel = name;
  const instruction = isChat
    ? 'Read the attached conversation history from the first line (newest entry) and go farther back as needed. Use it as background for the next request. '
    : 'Read the attached terminal output from the end and use it as background for the next request. ';
  const draft = createSmartInputComposerDraft(instruction);
  draft.parts.push({ kind: 'reference', referenceId: attachment.id });
  setAppServerControlDraftAttachments(sessionId, [attachment]);
  setSessionDraft(sessionId, draft);
}

function enqueueComposerPendingOperation(
  sessionId: string,
  operation: () => Promise<void>,
): Promise<void> {
  const previousOperation = sessionComposerPendingOperations.get(sessionId) ?? Promise.resolve();
  const nextOperation = previousOperation
    .catch(() => {
      // Keep later paste/upload operations moving after an earlier operation reports its own error.
    })
    .then(operation);
  const trackedOperation = nextOperation
    .catch(() => {
      // The caller reports the failure; the session queue must still become awaitable.
    })
    .finally(() => {
      if (sessionComposerPendingOperations.get(sessionId) === trackedOperation) {
        sessionComposerPendingOperations.delete(sessionId);
      }
    });
  sessionComposerPendingOperations.set(sessionId, trackedOperation);
  return nextOperation;
}

function markComposerPasteEvent(sessionId: string): void {
  sessionComposerLastPasteEventAtMs.set(sessionId, performance.now());
}

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => window.setTimeout(resolve, ms));
}

async function waitForComposerPendingOperations(sessionId: string): Promise<void> {
  for (;;) {
    const pendingOperation = sessionComposerPendingOperations.get(sessionId);
    if (!pendingOperation) {
      return;
    }

    try {
      await pendingOperation;
    } catch {
      return;
    }
  }
}

async function waitForComposerPasteStagingToSettle(sessionId: string): Promise<void> {
  await sleep(0);
  for (;;) {
    await waitForComposerPendingOperations(sessionId);
    const lastPasteAtMs = sessionComposerLastPasteEventAtMs.get(sessionId);
    if (lastPasteAtMs === undefined) {
      return;
    }

    const remainingSettleMs = Math.ceil(120 - (performance.now() - lastPasteAtMs));
    if (remainingSettleMs <= 0) {
      return;
    }

    await sleep(remainingSettleMs);
  }
}

function setSessionDraftText(sessionId: string, text: string): void {
  setSessionDraft(sessionId, replaceSmartInputComposerText(getSessionDraft(sessionId), text));
}

function isPromptHistoryNavigationStartable(sessionId: string): boolean {
  if (getSessionDraftText(sessionId).length !== 0) return false;
  return isAppServerControlActiveSession(sessionId)
    ? getSmartInputComposerReferenceIds(getSessionDraft(sessionId)).length === 0
    : getAppServerControlDraftAttachments(sessionId).length === 0;
}

function applyPromptHistoryEntry(
  sessionId: string,
  entry: SmartInputPromptHistoryEntry,
  textarea: HTMLTextAreaElement | null = activeTextarea,
): void {
  setAppServerControlDraftAttachments(sessionId, entry.attachments);
  setSessionDraft(sessionId, entry.composerDraft);
  if (isAppServerControlActiveSession(sessionId) && entry.quickSettings) {
    setAppServerControlQuickSettingsDraft(sessionId, entry.quickSettings);
  }

  if ($activeSessionId.get() !== sessionId) {
    return;
  }

  const nextSelection = {
    start: getSessionDraftText(sessionId).length,
    end: getSessionDraftText(sessionId).length,
  };
  renderSessionDraftIntoTextarea(sessionId, textarea, nextSelection);
  renderAppServerControlAttachmentDrafts(sessionId);
  syncAppServerControlQuickSettingsControls();
}

function navigatePromptHistory(
  sessionId: string,
  direction: 'older' | 'newer',
  textarea: HTMLTextAreaElement,
): boolean {
  const history = getSessionPromptHistory(sessionId);
  if (history.length === 0) {
    return false;
  }

  let navigation = sessionPromptHistoryNavigation.get(sessionId) ?? null;
  if (!navigation) {
    if (!isPromptHistoryNavigationStartable(sessionId)) {
      return false;
    }

    navigation = {
      baseline: createCurrentPromptHistoryEntry(sessionId),
      index: -1,
    };
    sessionPromptHistoryNavigation.set(sessionId, navigation);
  }

  if (direction === 'older') {
    if (navigation.index >= history.length - 1) {
      return false;
    }
    navigation.index += 1;
  } else {
    if (navigation.index < 0) {
      return false;
    }
    navigation.index -= 1;
  }

  const historyEntry = navigation.index >= 0 ? history[navigation.index] : navigation.baseline;
  if (!historyEntry) {
    return false;
  }

  const entry = cloneSmartInputPromptHistoryEntry(historyEntry);
  applyPromptHistoryEntry(sessionId, entry, textarea);
  focusSmartInput();
  return true;
}

function handlePromptHistoryKeydown(event: KeyboardEvent, textarea: HTMLTextAreaElement): boolean {
  const sessionId = $activeSessionId.get();
  if (
    !sessionId ||
    event.shiftKey ||
    event.ctrlKey ||
    event.altKey ||
    event.metaKey ||
    event.isComposing
  ) {
    return false;
  }

  if (event.key === 'ArrowUp' && navigatePromptHistory(sessionId, 'older', textarea)) {
    event.preventDefault();
    return true;
  }

  if (event.key === 'ArrowDown' && navigatePromptHistory(sessionId, 'newer', textarea)) {
    event.preventDefault();
    return true;
  }

  return false;
}

function draftHasInlineReferences(sessionId: string | null): boolean {
  return sessionId ? hasSmartInputComposerReferences(getSessionDraft(sessionId)) : false;
}

function getSmartInputComposerSelection(
  textarea: HTMLTextAreaElement,
): SmartInputComposerSelection {
  return {
    start: textarea.selectionStart,
    end: textarea.selectionEnd,
  };
}

function renderSessionDraftIntoTextarea(
  sessionId: string | null,
  textarea: HTMLTextAreaElement | null,
  selection: SmartInputComposerSelection | null = null,
): void {
  if (!textarea) {
    return;
  }

  agentCommandPalette?.close();
  const richActive = Boolean(sessionId && isAppServerControlActiveSession(sessionId));
  textarea.hidden = richActive;
  richComposer?.sync(sessionId, getSessionDraft(sessionId), richActive);
  const preserveScrollTop = textarea.scrollTop;
  const nextValue = getSessionDraftText(sessionId);
  if (textarea.value !== nextValue) {
    textarea.value = nextValue;
  }
  resizeSmartInputTextarea(textarea, { preserveScrollTop });
  if (selection && !richActive) {
    textarea.setSelectionRange(selection.start, selection.end);
  }
}

function updateSessionDraftAndTextarea(
  sessionId: string,
  draft: SmartInputComposerDraft,
  textarea: HTMLTextAreaElement | null = null,
  selection: SmartInputComposerSelection | null = null,
): void {
  setSessionDraft(sessionId, draft);
  if ($activeSessionId.get() === sessionId) {
    renderSessionDraftIntoTextarea(sessionId, textarea ?? activeTextarea, selection);
  }
}

function setActiveTextareaSelection(
  textarea: HTMLTextAreaElement,
  selection: SmartInputComposerSelection,
): void {
  textarea.setSelectionRange(selection.start, selection.end);
}

function syncTextareaSelectionToComposerBoundaries(textarea: HTMLTextAreaElement): void {
  const sessionId = $activeSessionId.get();
  if (!sessionId || !draftHasInlineReferences(sessionId)) {
    return;
  }

  const normalizedSelection = normalizeSmartInputComposerSelection(
    getSessionDraft(sessionId),
    getSmartInputComposerSelection(textarea),
    (referenceId) => resolveComposerReference(sessionId, referenceId),
  );
  if (
    normalizedSelection.start !== textarea.selectionStart ||
    normalizedSelection.end !== textarea.selectionEnd
  ) {
    setActiveTextareaSelection(textarea, normalizedSelection);
  }
}

function createImageDraftAttachmentWithReference(
  sessionId: string,
  file: File,
  uploadedPath: string | null,
  referenceOrdinal: number = allocateSessionReferenceOrdinal(sessionId, 'image'),
): AppServerControlComposerDraftAttachment {
  const attachment = createAppServerControlComposerDraftAttachment(
    sessionId,
    file,
    uploadedPath,
    uploadedPath ? null : file,
  );
  attachment.referenceKind = 'image';
  attachment.referenceOrdinal = referenceOrdinal;
  attachment.referenceLabel = formatSmartInputReferenceLabel('image', referenceOrdinal);
  return attachment;
}

function createTextDraftAttachmentWithReference(
  sessionId: string,
  file: File,
  uploadedPath: string,
  text: string,
  referenceOrdinal: number = allocateSessionReferenceOrdinal(sessionId, 'text'),
): AppServerControlComposerDraftAttachment {
  const attachment = createAppServerControlComposerDraftAttachment(
    sessionId,
    file,
    uploadedPath,
    file,
  );
  const stats = getSmartInputTextReferenceStats(text);
  attachment.referenceKind = 'text';
  attachment.referenceOrdinal = referenceOrdinal;
  attachment.referenceLabel = formatSmartInputReferenceLabel('text', referenceOrdinal);
  attachment.referenceLineCount = stats.lineCount;
  attachment.referenceCharCount = stats.charCount;
  return attachment;
}

function allocateSessionReferenceOrdinal(
  sessionId: string,
  kind: SmartInputComposerReferenceKind,
): number {
  const draft = getSessionDraft(sessionId);
  const ordinal = allocateReferenceOrdinalFromDraftAndAttachments(
    draft,
    getAppServerControlDraftAttachments(sessionId),
    kind,
  );
  draft.nextOrdinalByKind[kind] = ordinal + 1;
  setSessionDraft(sessionId, draft);
  return ordinal;
}

function allocateReferenceOrdinalFromDraftAndAttachments(
  draft: SmartInputComposerDraft,
  attachments: readonly AppServerControlComposerDraftAttachment[],
  kind: SmartInputComposerReferenceKind,
): number {
  const existingMaxOrdinal = attachments
    .filter((attachment) => attachment.referenceKind === kind)
    .reduce((max, attachment) => Math.max(max, attachment.referenceOrdinal ?? 0), 0);
  return Math.max(draft.nextOrdinalByKind[kind] ?? 1, existingMaxOrdinal + 1);
}

function removeAttachmentsByIds(sessionId: string, attachmentIds: readonly string[]): void {
  if (attachmentIds.length === 0) {
    return;
  }

  resetPromptHistoryNavigation(sessionId);
  const toRemove = new Set(attachmentIds);
  const attachments = getAppServerControlDraftAttachments(sessionId);
  const nextAttachments: AppServerControlComposerDraftAttachment[] = [];
  for (const attachment of attachments) {
    if (toRemove.has(attachment.id)) {
      releaseAppServerControlComposerDraftAttachmentPreviews([attachment]);
      continue;
    }

    nextAttachments.push(attachment);
  }

  setAppServerControlDraftAttachments(sessionId, nextAttachments);
  setSessionDraft(
    sessionId,
    pruneSmartInputComposerReferences(
      getSessionDraft(sessionId),
      new Set(nextAttachments.map((attachment) => attachment.id)),
    ),
  );
  if ($activeSessionId.get() === sessionId) {
    renderSessionDraftIntoTextarea(sessionId, activeTextarea);
    renderAppServerControlAttachmentDrafts(sessionId);
  }
}

/**
 * Treats AppServerControl as a conversation-first composer surface even when the global
 * input mode is not Smart Input, so agent turns always use the docked composer.
 */
export function isSmartInputMode(): boolean {
  const state = getSmartInputVisibilityState();
  // The shared prompt is hidden during tiling. Let a tap focus its terminal
  // instead of forwarding it into an invisible editor on the Duo.
  if (
    state.tilingActive &&
    !state.appServerControlActive &&
    document.documentElement.dataset.tlbxFoldKeys
  ) {
    return false;
  }
  return (
    state.appServerControlActive ||
    (Boolean(state.activeSessionId) && state.inputMode === 'smartinput')
  );
}

/**
 * Prevents AppServerControl sessions from falling into dual-focus input semantics because
 * the conversation lane needs one clear place to type and submit.
 */
export function isBothMode(): boolean {
  if (isAppServerControlActiveSession($activeSessionId.get())) {
    return false;
  }

  return $currentSettings.get()?.inputMode === 'both';
}

/**
 * Keeps the footer dock aligned with session changes, AppServerControl activation, mobile
 * touch controls, and dev-only voice affordances.
 */
function applyRemotePromptDraft(remote: SyncedPromptDraft): void {
  const { sessionId } = remote;
  const hydratedAttachments = remote.attachments.map((attachment) =>
    hydrateAppServerControlComposerDraftAttachment(sessionId, attachment),
  );
  let parsedDraft: SmartInputComposerDraft | null = null;
  if (remote.composerDraftJson) {
    try {
      parsedDraft = tryParseComposerDraft(JSON.parse(remote.composerDraftJson) as unknown);
    } catch {
      parsedDraft = null;
    }
  }

  suppressOutgoingDraftSync = true;
  try {
    if (hydratedAttachments.length > 0) {
      setAppServerControlDraftAttachmentsForSession(
        appServerControlAttachmentDrafts,
        sessionId,
        hydratedAttachments,
      );
    } else {
      clearAppServerControlDraftAttachmentsForSession(
        appServerControlAttachmentDrafts,
        sessionId,
        true,
      );
    }

    if (parsedDraft) {
      sessionDrafts.set(sessionId, parsedDraft);
      persistSmartInputCurrentDraft(sessionId, parsedDraft);
    } else {
      sessionDrafts.delete(sessionId);
      persistSmartInputCurrentDraft(sessionId, null);
    }

    richComposer?.forget(sessionId);
    if ($activeSessionId.get() === sessionId) {
      syncDraftForActiveSession();
      renderAppServerControlAttachmentDrafts(sessionId);
    }
  } finally {
    suppressOutgoingDraftSync = false;
  }
}

export function initSmartInput(): void {
  registerComposerFileDropHandler(handleDroppedSessionFiles);
  registerRemotePromptDraftListener(applyRemotePromptDraft);
  ensureFooterHosts();

  if (footerPrimaryHost && !syncElevatedBar) {
    syncElevatedBar = initializeElevatedBar({
      host: footerPrimaryHost,
      onVisibilityChange: (visible) => {
        elevatedVisible = visible;
        syncSmartInputVisibility();
      },
    });
  }

  if (footerPrimaryHost && !syncSecretPromptBar) {
    syncSecretPromptBar = initializeSecretPromptBar({
      host: footerPrimaryHost,
      onVisibilityChange: (visible) => {
        secretPromptVisible = visible;
        syncSmartInputVisibility();
      },
    });
  }

  $activeSessionId.subscribe((sessionId) => {
    persistDraftForSession(lastSessionId);
    lastSessionId = sessionId;
    syncDraftForActiveSession();
    syncSmartInputVisibility(
      isAppServerControlActiveSession(sessionId) && shouldAllowProgrammaticSmartInputFocus(),
    );
  });

  $layout.subscribe(() => {
    closeTiledPopovers();
    syncSmartInputVisibility();
  });
  onDesktopStateChange(() => {
    syncSmartInputVisibility();
  });

  $currentSettings.subscribe((settings) => {
    if (!settings) return;
    persistDraftForSession($activeSessionId.get());
    syncSmartInputVisibility();
  });

  $settingsOpen.subscribe(() => {
    syncSmartInputVisibility();
  });

  $actionGraphsOpen.subscribe(() => {
    syncSmartInputVisibility();
  });
  $globalHistoryOpen.subscribe(syncSmartInputVisibility);

  $voiceAvailable.subscribe(() => {
    syncVoiceInputAvailability();
  });

  onDevModeChanged(() => {
    syncVoiceInputAvailability();
  });

  if (typeof window !== 'undefined') {
    window.addEventListener(APP_SERVER_CONTROL_QUICK_SETTINGS_CHANGED_EVENT, () => {
      syncAppServerControlQuickSettingsControls();
      syncSmartInputVisibility();
    });
    window.addEventListener(APP_SERVER_CONTROL_STOP_CHANGED_EVENT, (event) => {
      if ((event as CustomEvent<string>).detail === $activeSessionId.get())
        syncSmartInputStopButton();
    });
    window.addEventListener('resize', () => {
      syncSmartInputVisibility();
    });
    window.addEventListener('orientationchange', () => {
      syncSmartInputVisibility();
    });
    window.addEventListener('midterm:visual-viewport-changed', () => {
      if (activeTextarea?.getClientRects().length && isMobileViewport()) {
        resizeSmartInputTextarea(activeTextarea);
      }
    });
  }

  onTabActivated('agent', (sessionId) => {
    if ($activeSessionId.get() === sessionId) {
      syncSmartInputVisibility(shouldAllowProgrammaticSmartInputFocus());
    }
  });

  onTabActivated('terminal', (sessionId) => {
    if ($activeSessionId.get() === sessionId) {
      syncSmartInputVisibility();
    }
  });

  onTabActivated('files', (sessionId) => {
    if ($activeSessionId.get() === sessionId) {
      syncSmartInputVisibility();
    }
  });

  window.addEventListener(GOAL_CHANGED_EVENT, () => {
    const sessionId = $activeSessionId.get();
    if (sessionId) syncAppServerControlQuickSettingsActions(sessionId);
  });

  bindSmartInputGlobalKeyBindings({
    closeFooterTransientUi,
    endRecording,
    getInterruptibleAppServerControlSessionId: () => {
      const sessionId = $activeSessionId.get();
      if (
        !sessionId ||
        !isAppServerControlActiveSession(sessionId) ||
        !hasInterruptibleAppServerControlTurnWork(sessionId)
      ) {
        return null;
      }

      return sessionId;
    },
    isRecording: () => isRecording,
    onAppServerControlEscape: (sessionId) => {
      void handleAppServerControlEscape(sessionId);
    },
  });

  document.addEventListener('click', (event) => {
    const target = event.target as Node | null;
    if (!target) {
      return;
    }

    if (shouldIgnoreFooterTransientUiDocumentClickSupport(target)) {
      return;
    }

    handleTiledPopoverDocumentClick(target);

    if (
      !tiledToolsHost &&
      toolsPanel &&
      toolsToggleBtn &&
      !(toolsPanel.contains(target) || toolsToggleBtn.contains(target))
    ) {
      setToolsPanelOpen(false);
    }

    if (
      !tiledSettingsHost &&
      appServerControlQuickSettingsRow &&
      appServerControlSettingsSummaryBtn
    ) {
      const clickedInsideAppServerControlSettings =
        appServerControlQuickSettingsRow.contains(target) ||
        appServerControlSettingsSummaryBtn.contains(target);
      if (!clickedInsideAppServerControlSettings) {
        setAppServerControlQuickSettingsSheetOpen(false);
      }
    }
  });

  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && (tiledSettingsHost || tiledToolsHost)) {
      closeTiledPopovers();
    }
  });
}

function handleTiledPopoverDocumentClick(target: Node): void {
  const clickedFloatingPopover =
    target instanceof HTMLElement &&
    Boolean(
      target.closest(
        '.harness-model-picker-menu, .smart-input-quick-select-menu, .agent-session-info-popover, .manager-bar-action-popover',
      ),
    );

  if (tiledSettingsHost && appServerControlQuickSettingsRow) {
    const clickedInsideTiledSettings =
      clickedFloatingPopover ||
      appServerControlQuickSettingsRow.contains(target) ||
      Boolean(tiledSettingsTriggerBtn?.contains(target));
    if (!clickedInsideTiledSettings) {
      closeTiledSettingsPopover();
    }
  }

  if (tiledToolsHost && toolsPanel) {
    const clickedInsideTiledTools =
      clickedFloatingPopover ||
      toolsPanel.contains(target) ||
      Boolean(tiledToolsTriggerBtn?.contains(target));
    if (!clickedInsideTiledTools) {
      closeTiledToolsPopover();
    }
  }
}

function closeTiledSettingsPopover(): void {
  if (tiledSettingsTriggerBtn) {
    tiledSettingsTriggerBtn.setAttribute('aria-expanded', 'false');
    tiledSettingsTriggerBtn.classList.remove('open');
  }
  tiledSettingsSessionId = null;
  tiledSettingsHost = null;
  tiledSettingsTriggerBtn = null;
  if (appServerControlQuickSettingsRow) {
    appServerControlQuickSettingsRow.classList.remove(
      'agent-tile-settings-popover',
      'smart-input-appServerControl-settings-sheet',
    );
    appServerControlQuickSettingsRow.hidden = true;
    if (footerStatusHost && appServerControlQuickSettingsRow.parentElement !== footerStatusHost) {
      footerStatusHost.appendChild(appServerControlQuickSettingsRow);
    }
  }
}

function closeTiledToolsPopover(): void {
  if (tiledToolsTriggerBtn) {
    tiledToolsTriggerBtn.setAttribute('aria-expanded', 'false');
    tiledToolsTriggerBtn.classList.remove('open');
  }
  tiledToolsSessionId = null;
  tiledToolsHost = null;
  tiledToolsTriggerBtn = null;
  if (toolsPanel) {
    toolsPanel.classList.remove('agent-tile-tools-popover');
    toolsPanel.hidden = true;
    const inputRow = dockedBar?.querySelector('.smart-input-row');
    if (inputRow && toolsPanel.parentElement !== inputRow) {
      inputRow.appendChild(toolsPanel);
    }
  }
}

export function closeTiledPopovers(): void {
  closeTiledSettingsPopover();
  closeTiledToolsPopover();
}

export function registerTiledComposerHooks(hooks: {
  insertText: (sessionId: string, text: string) => boolean;
  onFilesSelected: (sessionId: string, files: readonly File[]) => Promise<boolean | 'failed'>;
}): void {
  tiledComposerHooks = hooks;
}

export function toggleTiledAppServerControlSettingsBar(
  sessionId: string,
  host: HTMLElement,
  triggerBtn: HTMLButtonElement,
): boolean {
  const wasSameTrigger =
    tiledSettingsTriggerBtn === triggerBtn && tiledSettingsSessionId === sessionId;
  closeTiledPopovers();
  if (wasSameTrigger) {
    return false;
  }

  if (!dockedBar) {
    createDockedDOM();
  }
  if (!appServerControlQuickSettingsRow) {
    return false;
  }

  tiledSettingsSessionId = sessionId;
  tiledSettingsHost = host;
  tiledSettingsTriggerBtn = triggerBtn;

  $focusedSessionId.set(sessionId);
  if ($activeSessionId.get() !== sessionId) {
    $activeSessionId.set(sessionId);
  }

  syncAppServerControlQuickSettingsControls();
  attachAgentSessionInfoToQuickSettingsRow(appServerControlQuickSettingsRow, sessionId);
  appServerControlQuickSettingsRow.classList.add(
    'smart-input-appServerControl-settings-sheet',
    'agent-tile-settings-popover',
  );
  appServerControlQuickSettingsRow.hidden = false;
  host.appendChild(appServerControlQuickSettingsRow);

  triggerBtn.setAttribute('aria-expanded', 'true');
  triggerBtn.classList.add('open');
  return true;
}

export function toggleTiledToolsPanel(
  sessionId: string,
  host: HTMLElement,
  triggerBtn: HTMLButtonElement,
): boolean {
  const wasSameTrigger = tiledToolsTriggerBtn === triggerBtn && tiledToolsSessionId === sessionId;
  closeTiledPopovers();
  if (wasSameTrigger) {
    return false;
  }

  if (!dockedBar) {
    createDockedDOM();
  }
  if (!toolsPanel || !toolButtonsStrip) {
    return false;
  }

  tiledToolsSessionId = sessionId;
  tiledToolsHost = host;
  tiledToolsTriggerBtn = triggerBtn;

  $focusedSessionId.set(sessionId);
  if ($activeSessionId.get() !== sessionId) {
    $activeSessionId.set(sessionId);
  }

  if (toolButtonsStrip.parentElement !== toolsPanel) {
    toolsPanel.appendChild(toolButtonsStrip);
  }
  syncVoiceInputAvailability();
  toolsPanel.classList.add('agent-tile-tools-popover');
  toolsPanel.hidden = false;
  host.appendChild(toolsPanel);

  triggerBtn.setAttribute('aria-expanded', 'true');
  triggerBtn.classList.add('open');
  return true;
}

export function showSmartInput(): void {
  syncSmartInputVisibility(shouldAllowProgrammaticSmartInputFocus());
}

export function hideSmartInput(): void {
  syncSmartInputVisibility();
}
function resolveSmartInputStopState(sessionId: string | null): {
  agent: boolean;
  pending: boolean;
  idle: boolean;
  label: string;
} {
  const agent = isAppServerControlActiveSession(sessionId);
  if (!agent) {
    return { agent: false, pending: false, idle: false, label: t('smartInput.escape') };
  }
  const pending = !!sessionId && isAppServerControlStopPending(sessionId);
  const interruptible = !!sessionId && hasInterruptibleAppServerControlTurnWork(sessionId);
  return {
    agent: true,
    pending,
    idle: !interruptible && !pending,
    label: t(pending ? 'smartInput.stopping' : 'commands.stop'),
  };
}

function syncSmartInputStopButton(): void {
  const button = dockedBar?.querySelector<HTMLButtonElement>('.smart-input-escape-btn');
  if (!button) return;
  const { agent, pending, idle, label } = resolveSmartInputStopState($activeSessionId.get());
  if (agent && !button.querySelector('svg')) {
    button.innerHTML =
      '<svg viewBox="0 0 24 24" width="20" height="20" fill="currentColor" aria-hidden="true" focusable="false"><rect x="5" y="5" width="14" height="14" rx="1"/></svg>';
  } else if (!agent && button.textContent !== 'Esc') {
    button.textContent = 'Esc';
  }
  button.disabled = pending || idle;
  button.dataset.idle = String(idle);
  button.title = label;
  button.setAttribute('aria-label', label);
  button.setAttribute('aria-busy', String(pending));
}

function syncSmartInputVisibility(focusTextarea: boolean = false): void {
  ensureFooterHosts();
  const preserveTextareaFocus =
    document.activeElement === activeTextarea || (richComposer?.hasFocus() ?? false);

  const layoutState = getAdaptiveFooterLayoutState();
  if (!layoutState.showFooter && !hasApprovalBarVisible()) {
    hideAdaptiveFooter();
    updateFooterReservedHeight();
    return;
  }

  if (!dockedBar) {
    createDockedDOM();
  }

  applyFooterPresentation(layoutState);
  syncInputRow(layoutState);
  syncContextRow(layoutState);
  syncComposerExpandedPresentation(layoutState);

  const managerBar = document.getElementById('manager-bar');
  managerBar?.classList.toggle('hidden', !layoutState.showAutomation || layoutState.isMobile);
  syncFooterRailOrder(layoutState);
  syncStatusRow(layoutState);
  footerDock?.toggleAttribute('hidden', false);

  syncVoiceInputAvailability();
  updateAutoSendVisibilitySupport({ dockedBar, sendBtn, autoSendEnabled });
  queueFooterReserveSync();

  if (
    layoutState.showInput &&
    (preserveTextareaFocus || (focusTextarea && shouldAllowProgrammaticSmartInputFocus()))
  ) {
    requestAnimationFrame(() => {
      focusSmartInput();
    });
  }
}

function hideAdaptiveFooter(): void {
  if (!footerDock) {
    return;
  }
  if (!tiledToolsHost) {
    setToolsPanelOpen(false);
  }
  if (!tiledSettingsHost) {
    setAppServerControlQuickSettingsSheetOpen(false);
  }
  footerDock.dataset.composerExpanded = 'false';
  if (dockedBar) {
    dockedBar.dataset.composerExpanded = 'false';
  }
  lastAppliedComposerExpanded = false;
  syncComposerExpandedBackButtonLayer(false);
  footerDock.hidden = true;
  footerPrimaryHost?.setAttribute('hidden', '');
  footerContextHost?.setAttribute('hidden', '');
  footerStatusHost?.setAttribute('hidden', '');
}

function ensureFooterHosts(): void {
  footerDock ??= document.getElementById('adaptive-footer-dock') as HTMLDivElement | null;
  footerPrimaryHost ??= document.getElementById('adaptive-footer-primary') as HTMLDivElement | null;
  footerContextHost ??= document.getElementById('adaptive-footer-context') as HTMLDivElement | null;
  footerStatusHost ??= document.getElementById('adaptive-footer-status') as HTMLDivElement | null;
  if (footerDock && !('composerBackdropClickBound' in footerDock.dataset)) {
    footerDock.dataset.composerBackdropClickBound = 'true';
    setupFileDrop(footerDock);
    footerDock.addEventListener('click', (event) => {
      if (event.target === footerDock && isComposerExpanded($activeSessionId.get())) {
        setActiveSessionComposerExpanded(false);
      }
    });
  }
  ensureFooterResizeObserver();
}

function ensureFooterResizeObserver(): void {
  if (footerResizeObserver || typeof ResizeObserver === 'undefined' || !footerDock) {
    return;
  }
  footerResizeObserver = new ResizeObserver(() => {
    queueFooterReserveSync();
  });
  footerResizeObserver.observe(footerDock);
}

function syncComposerActionPlacement(appServerControlActive: boolean): void {
  // Keep resize beside the other ACP actions, outside the editable/scrollable text.
  const row = activeTextarea?.closest('.smart-input-row');
  const shell = activeTextarea?.parentElement;
  if (row && shell && composerExpandBtn && toolsToggleBtn && inlineToolHost && toolsPanel) {
    if (appServerControlActive && composerExpandBtn.parentElement !== row) {
      row.insertBefore(toolsToggleBtn, inlineToolHost);
      row.insertBefore(composerExpandBtn, inlineToolHost);
    } else if (!appServerControlActive && composerExpandBtn.parentElement !== shell) {
      shell.appendChild(composerExpandBtn);
      row.insertBefore(toolsToggleBtn, toolsPanel);
    }
  }
}

function applyFooterPresentation(layoutState: AdaptiveFooterLayoutState): void {
  if (!footerDock) {
    return;
  }
  footerDock.dataset.surface = layoutState.appServerControlActive ? 'appServerControl' : 'terminal';
  syncComposerActionPlacement(layoutState.appServerControlActive);
  footerDock.dataset.device = layoutState.isMobile ? 'mobile' : 'desktop';
  footerDock.dataset.material = layoutState.glassEnabled ? 'glass' : 'solid';
  footerDock.dataset.inputMode = layoutState.inputMode ?? 'keyboard';
  footerDock.classList.toggle('keys-expanded', layoutState.touchControlsExpanded);
}

function syncComposerExpandedPresentation(layoutState: AdaptiveFooterLayoutState): void {
  const composerExpanded = layoutState.showInput && isComposerExpanded(layoutState.activeSessionId);
  footerDock?.setAttribute('data-composer-expanded', composerExpanded ? 'true' : 'false');
  dockedBar?.setAttribute('data-composer-expanded', composerExpanded ? 'true' : 'false');
  if (composerExpandBtn) {
    syncSmartInputComposerExpandToggleState(composerExpandBtn, composerExpanded);
  }
  syncComposerExpandedBackButtonLayer(composerExpanded);

  const stateChanged = composerExpanded !== lastAppliedComposerExpanded;
  lastAppliedComposerExpanded = composerExpanded;
  if (!stateChanged || !activeTextarea) {
    return;
  }

  const textarea = activeTextarea;
  const preserveScrollTop = textarea.scrollTop;
  const preserveComposerFocus =
    document.activeElement === textarea || (richComposer?.hasFocus() ?? false);
  requestAnimationFrame(() => {
    resizeSmartInputTextarea(textarea, { preserveScrollTop });
    if (preserveComposerFocus || shouldAllowProgrammaticSmartInputFocus()) {
      focusSmartInput();
    }
    if (!footerResizeObserver) {
      queueFooterReserveSync();
    }
  });
}

function shouldAllowProgrammaticSmartInputFocus(): boolean {
  return !isEmbeddedWebPreviewContext();
}

function shouldKeepFocusedComposerVisibleOnMobileAppServerControl(): boolean {
  const sessionId = $activeSessionId.get();
  return (
    Boolean(sessionId) &&
    isAppServerControlActiveSession(sessionId) &&
    isMobileViewport() &&
    document.body.classList.contains('keyboard-visible')
  );
}

function scrollFooterDockForTextareaFocus(): void {
  if (!footerDock) {
    return;
  }

  footerDock.scrollTo({
    top: shouldKeepFocusedComposerVisibleOnMobileAppServerControl() ? footerDock.scrollHeight : 0,
    behavior: 'auto',
  });
}

function createDockedDOM(): void {
  ensureFooterHosts();
  if (!footerPrimaryHost || !footerContextHost || !footerStatusHost) {
    return;
  }

  dockedBar = document.createElement('div');
  dockedBar.className = 'smart-input-docked';

  const dom = createSmartInputDom({
    createToolsStrip: () => createToolButtonsStrip(getToolButtonRenderArgs()),
    onAttachInputChange: (files) => {
      void handleSmartInputSelectedFiles(files);
    },
    onExpandToggleClick: (event) => {
      event.preventDefault();
      event.stopPropagation();
      setActiveSessionComposerExpanded(!isComposerExpanded($activeSessionId.get()));
      // The tap is still active here. A later animation frame cannot reliably
      // summon the mobile OS keyboard if the button was tapped from outside it.
      focusSmartInput();
    },
    onAppServerControlEffortChange: () => {
      const sessionId = $activeSessionId.get();
      if (!sessionId || !isAppServerControlActiveSession(sessionId)) {
        return;
      }

      void configureAppServerControlQuickSettings(sessionId, {
        effort: appServerControlEffortSelect?.value ?? null,
      });
    },
    onAppServerControlFastToggle: () => {
      const sessionId = $activeSessionId.get();
      if (!sessionId) {
        return;
      }
      const provider = getAppServerControlQuickSettingsProvider(sessionId);
      const draft = getAppServerControlQuickSettingsDraft(sessionId);
      if (
        !supportsAppServerControlFastMode(
          provider,
          draft.model,
          draft.modelOptions,
          draft.configOptions,
        )
      ) {
        return;
      }

      void configureAppServerControlQuickSettings(sessionId, {
        fastMode: draft.fastMode === 'on' ? 'off' : 'on',
      });
    },
    onAppServerControlModelChange: () => {
      const sessionId = $activeSessionId.get();
      if (!sessionId || !isAppServerControlActiveSession(sessionId)) {
        return;
      }

      void configureAppServerControlQuickSettings(sessionId, {
        model: appServerControlModelSelect?.value ?? null,
      });
    },
    getAppServerControlActiveProvider: () => {
      const sessionId = $activeSessionId.get();
      if (!sessionId) return null;
      return (
        getAppServerControlQuickSettingsProvider(sessionId) ??
        getAppServerControlActiveProvider(sessionId)
      );
    },
    onAppServerControlHarnessSwitch: (targetProvider: string, targetModel: string | null) => {
      const sessionId = $activeSessionId.get();
      if (!sessionId || !isAppServerControlActiveSession(sessionId)) {
        return;
      }
      void switchAppServerControlSessionHarness(sessionId, targetProvider, targetModel);
    },
    onAppServerControlPermissionChange: () => {
      const sessionId = $activeSessionId.get();
      if (!sessionId || !isAppServerControlActiveSession(sessionId)) {
        return;
      }

      void configureAppServerControlQuickSettings(sessionId, {
        permissionMode: appServerControlPermissionSelect?.value ?? 'manual',
      });
    },
    onAppServerControlPlanChange: () => {
      const sessionId = $activeSessionId.get();
      if (!sessionId || !isAppServerControlActiveSession(sessionId)) {
        return;
      }

      void configureAppServerControlQuickSettings(sessionId, {
        planMode: appServerControlPlanSelect?.value ?? 'off',
      });
      syncSmartInputVisibility();
    },
    onPhotoInputChange: (files) => {
      void handleSmartInputSelectedFiles(files);
    },
    onEscapeClick: () => {
      const sessionId = $activeSessionId.get();
      if (!sessionId) return;
      if (isAppServerControlActiveSession(sessionId)) {
        void handleAppServerControlEscape(sessionId);
      } else {
        sendInput(sessionId, '\x1b');
      }
    },
    onSendClick: (event) => {
      if (sendClicks.consume(event)) return;

      if (activeTextarea) {
        void sendText(activeTextarea);
      }
    },
    onSendDoubleClick: (event) => {
      if (isMobileViewport()) {
        return;
      }

      event.preventDefault();
      toggleAutoSendEnabled();
    },
    onSendPointerDown: () => {
      sendClicks.reset();
      if (!isMobileViewport()) {
        return;
      }

      clearSendAutoSendLongPressTimer();
      sendAutoSendLongPressTimer = window.setTimeout(() => {
        toggleAutoSendEnabled();
        sendClicks.suppress();
        sendAutoSendLongPressTimer = null;
      }, AUTO_SEND_LONG_PRESS_MS);
    },
    onSendPointerEnd: () => {
      clearSendAutoSendLongPressTimer();
    },
    onTextareaFocus: () => {
      queueFooterReserveSync();
      requestAnimationFrame(() => {
        scrollFooterDockForTextareaFocus();
      });
    },
    onTextareaBeforeInput: (event, textarea) => {
      handleSmartInputBeforeInput(event, textarea);
    },
    onTextareaCut: (event, textarea) => {
      handleSmartInputCut(event, textarea);
    },
    onTextareaInput: (textarea) => {
      let draftRenderedIntoTextarea = false;
      const sessionId = $activeSessionId.get();
      if (sessionId) {
        resetPromptHistoryNavigation(sessionId);
        if (draftHasInlineReferences(sessionId)) {
          draftRenderedIntoTextarea = true;
          renderSessionDraftIntoTextarea(
            sessionId,
            textarea,
            normalizeSmartInputComposerSelection(
              getSessionDraft(sessionId),
              getSmartInputComposerSelection(textarea),
              (referenceId) => resolveComposerReference(sessionId, referenceId),
            ),
          );
        } else {
          setSessionDraftText(sessionId, textarea.value);
        }
      }
      if (!draftRenderedIntoTextarea) {
        resizeSmartInputTextarea(textarea);
      }
      if (!footerResizeObserver) {
        queueFooterReserveSync();
      }
    },
    onTextareaKeydown: (event, textarea) => {
      if (handleSmartInputShiftTabShortcut(event)) {
        return;
      }

      if (handlePromptHistoryKeydown(event, textarea)) {
        return;
      }

      const sessionId = $activeSessionId.get();
      if (
        event.key === 'Escape' &&
        !event.shiftKey &&
        !event.ctrlKey &&
        !event.altKey &&
        !event.metaKey
      ) {
        if (isComposerExpanded(sessionId)) {
          event.preventDefault();
          setActiveSessionComposerExpanded(false);
          return;
        }

        if (sessionId && isAppServerControlActiveSession(sessionId)) {
          event.preventDefault();
          void handleAppServerControlEscape(sessionId);
          return;
        }
      }

      const enterOptions = { preferLineBreakOnEnter: isTouchPrimaryDevice() };
      if (shouldInsertLineBreakOnEnter(event, enterOptions)) {
        event.preventDefault();
        const sessionId = $activeSessionId.get();
        if (sessionId && draftHasInlineReferences(sessionId)) {
          insertComposerTextAtSelection(sessionId, textarea, '\n');
        } else {
          insertSmartInputLineBreak(textarea);
        }
        return;
      }

      if (shouldSubmitSmartInputOnEnter(event, enterOptions)) {
        event.preventDefault();
        void sendText(textarea);
      }
    },
    onTextareaPaste: (event) => {
      const sessionId = $activeSessionId.get();
      if (!sessionId) {
        return;
      }

      const text = event.clipboardData?.getData('text/plain') ?? '';
      const hasLargeTextReference = text && shouldConvertPastedTextToSmartInputReference(text);
      if (
        clipboardDataMayContainAppServerControlComposerImage(event.clipboardData) ||
        shouldProbeMobileClipboardForComposerImage(event.clipboardData, isMobileViewport()) ||
        hasLargeTextReference
      ) {
        event.preventDefault();
        markComposerPasteEvent(sessionId);
        const clipboardData = event.clipboardData;
        void enqueueComposerPendingOperation(sessionId, async () => {
          const parts = await extractAppServerControlComposerPasteParts(clipboardData);
          if (parts.length === 0) {
            return;
          }

          const selection = activeTextarea ? getSmartInputComposerSelection(activeTextarea) : null;
          await addAppServerControlComposerPasteParts(sessionId, parts, selection);
        }).catch((error: unknown) => {
          showDropToast(
            error instanceof Error && error.message.trim() ? error.message : String(error),
          );
        });
        return;
      }

      if (draftHasInlineReferences(sessionId)) {
        if (!text) {
          return;
        }

        event.preventDefault();
        insertComposerTextAtSelection(sessionId, activeTextarea, text);
      }
    },
    onTextareaSelect: (textarea) => {
      syncTextareaSelectionToComposerBoundaries(textarea);
    },
    onToolsTogglePointerDown: (event) => {
      toolsClicks.reset();
      if (!isMobileViewport()) {
        return;
      }

      event.preventDefault();
      event.stopPropagation();
      toolsClicks.suppress();
      setToolsPanelOpen(!toolsPanelOpen);
      // Preventing the pointer default keeps the current input focused. Moving
      // focus to the composer here dismisses/reopens mobile keyboards when the
      // user was typing directly into the terminal.
    },
    onToolsToggleClick: (event) => {
      event.preventDefault();
      event.stopPropagation();
      if (toolsClicks.consume(event)) return;
      setToolsPanelOpen(!toolsPanelOpen);
    },
    resizeTextarea: resizeSmartInputTextarea,
  });
  dockedBar.appendChild(dom.inputRow);
  footerPrimaryHost.appendChild(dockedBar);

  appServerControlQuickSettingsRow = dom.appServerControlQuickSettingsRow;
  appServerControlQuickSettingsActions = dom.appServerControlQuickSettingsActions;
  appServerControlModelSelect = dom.appServerControlModelSelect;
  appServerControlEffortSelect = dom.appServerControlEffortSelect;
  appServerControlFastToggle = dom.appServerControlFastToggle;
  appServerControlPlanSelect = dom.appServerControlPlanSelect;
  appServerControlPermissionSelect = dom.appServerControlPermissionSelect;
  appServerControlAttachmentHost = dom.appServerControlAttachmentHost;
  composerExpandBtn = dom.composerExpandBtn;
  activeTextarea = dom.textarea;
  initializeRichComposer(dom.textarea);
  syncQuestionAnswerBox = initializeQuestionAnswerBox({
    host: dockedBar,
    activeSession: () => $activeSessionId.get(),
    focus: focusSmartInput,
  });
  syncPendingPromptBar = initializePendingPromptBar({
    host: dockedBar,
    activeSession: () => $activeSessionId.get(),
    onDispatch: async (sessionId, item, options) => {
      if (!(await interruptBeforeDispatch(sessionId, item, options))) return;
      return dispatchPreparedRichComposerTurn(sessionId, item, activeTextarea);
    },
    onEdit: (sessionId, item) => {
      if ($activeSessionId.get() !== sessionId || !activeTextarea) return;
      const existing = activeTextarea.value.trim();
      activeTextarea.value = existing ? `${existing}\n${item.text}` : item.text;
      activeTextarea.dispatchEvent(new Event('input', { bubbles: true }));
      focusSmartInput();
    },
  });
  sendBtn = dom.sendBtn;
  toolsToggleBtn = dom.toolsToggleBtn;
  inlineToolHost = dom.inlineToolHost;
  sharedPhotoInput = dom.photoInput;
  sharedAttachInput = dom.attachInput;
  toolsPanel = dom.toolsPanel;
  toolButtonsStrip = dom.toolsStrip;
  toolsPanel.appendChild(toolButtonsStrip);

  mobileTouchControllerHost = document.createElement('div');
  mobileTouchControllerHost.className = 'smart-input-mobile-touch-host';
  mobileTouchControllerHost.hidden = true;
  document.body.appendChild(mobileTouchControllerHost);
  const keyboardActions = document.createElement('div');
  keyboardActions.className = 'smart-input-keyboard-actions';
  const nativeKeyboardButton = document.createElement('button');
  nativeKeyboardButton.type = 'button';
  nativeKeyboardButton.textContent = 'ABC';
  nativeKeyboardButton.addEventListener('click', () => {
    returnToNativeKeyboard();
    focusSmartInput();
  });
  const closeKeyboardButton = document.createElement('button');
  closeKeyboardButton.type = 'button';
  closeKeyboardButton.textContent = '\u2304';
  closeKeyboardButton.setAttribute('aria-label', t('smartInput.keysHide'));
  closeKeyboardButton.addEventListener('click', () => {
    setTouchKeysExpanded(false);
  });
  keyboardActions.append(nativeKeyboardButton, closeKeyboardButton);
  mobileTouchControllerHost.appendChild(keyboardActions);
  window.addEventListener(KEYBOARD_REPLACEMENT_CHANGED, () => {
    if (!document.body.classList.contains('keyboard-replacement')) {
      keysExpanded = false;
      closeTouchControllerPopup();
      syncSmartInputVisibility();
    }
  });
  activeTextarea.addEventListener('focus', () => {
    if (keysExpanded) {
      returnToNativeKeyboard();
      keysExpanded = false;
      closeTouchControllerPopup();
    }
  });

  touchControllerEl ??= document.getElementById('touch-controller');
  if (touchControllerEl && touchControllerEl.parentElement !== footerContextHost) {
    footerContextHost.appendChild(touchControllerEl);
    touchControllerEl.classList.add('embedded');
  }
}

function openFileInputPicker(input: HTMLInputElement): void {
  showSmartInputFilePicker(input);
}

function getToolButtonRenderArgs(): Parameters<typeof createToolButtonsStrip>[0] {
  return {
    canUseVoice: canUseSmartInputVoiceSupport(),
    onAttachClick: (pinOnUse, event) => {
      event.preventDefault();
      event.stopPropagation();
      maybePinToolForActiveSession('attach', pinOnUse);
      if (sharedAttachInput) {
        openFileInputPicker(sharedAttachInput);
      }
    },
    onImproveIntegrationClick: (event) => {
      event.preventDefault();
      event.stopPropagation();
      const sessionId = $activeSessionId.get();
      if (sessionId) {
        const existing = getSessionDraftText(sessionId);
        const prefix = existing.trim().length > 0 ? '\n\n' : '';
        insertComposerTextAtSelection(
          sessionId,
          activeTextarea,
          `${prefix}${TLBX_INTEGRATION_PROMPT}`,
        );
      }
      setToolsPanelOpen(false);
      focusSmartInput();
    },
    onMicPointerDown: (pinOnUse, event) => {
      event.preventDefault();
      event.stopPropagation();
      beginRecording(pinOnUse);
    },
    onMicPointerCancel: () => {
      endRecording();
    },
    onMicPointerLeave: () => {
      if (isRecording) {
        endRecording();
      }
    },
    onMicPointerUp: () => {
      endRecording();
    },
    onPhotoClick: (pinOnUse, event) => {
      event.preventDefault();
      event.stopPropagation();
      maybePinToolForActiveSession('photo', pinOnUse);
      if (isTouchPrimaryDevice()) {
        if (sharedPhotoInput) {
          openFileInputPicker(sharedPhotoInput);
        }
        return;
      }

      void captureImageFromWebcam((files) => handleSmartInputSelectedFiles(files));
    },
  };
}

function createAutomationOverflowProxy(asTool = false): HTMLButtonElement {
  const btn = document.createElement('button');
  btn.type = 'button';
  btn.className = asTool
    ? 'smart-input-tool-button smart-input-mobile-aux-tool smart-input-mobile-automations'
    : 'manager-bar-overflow adaptive-footer-status-automation-proxy';
  btn.title = t('managerBar.more');
  btn.setAttribute('aria-label', t('managerBar.more'));
  btn.innerHTML = asTool
    ? '<span class="smart-input-tool-icon icon" aria-hidden="true">&#xe910;</span>' +
      `<span class="smart-input-tool-label">${t('managerBar.more')}</span>`
    : '<span class="icon">&#xe910;</span>';
  btn.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    triggerAutomationOverflow(btn);
  });
  return btn;
}

function createAutomationAddProxy(asTool = false): HTMLButtonElement {
  const btn = document.createElement('button');
  btn.type = 'button';
  btn.className = asTool
    ? 'smart-input-tool-button smart-input-mobile-aux-tool smart-input-mobile-automation-add'
    : 'manager-bar-add adaptive-footer-status-automation-proxy';
  btn.title = t('managerBar.addButton');
  btn.setAttribute('aria-label', t('managerBar.addButton'));
  btn.innerHTML = asTool
    ? '<span class="smart-input-tool-icon" aria-hidden="true">+</span>' +
      `<span class="smart-input-tool-label">${t('managerBar.addButton')}</span>`
    : '+';
  btn.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    if (asTool) {
      setToolsPanelOpen(false);
    }
    triggerAddAutomation();
  });
  return btn;
}

function createMobileTouchKeysToolButton(
  layoutState: AdaptiveFooterLayoutState,
): HTMLButtonElement {
  const button = document.createElement('button');
  const expanded = layoutState.touchControlsExpanded;
  button.type = 'button';
  button.className =
    'smart-input-tool-button smart-input-mobile-aux-tool smart-input-mobile-touch-toggle';
  button.setAttribute('aria-pressed', expanded ? 'true' : 'false');
  button.setAttribute('aria-label', expanded ? t('smartInput.keysHide') : t('smartInput.keysShow'));
  button.innerHTML =
    '<span class="smart-input-tool-icon" aria-hidden="true"><svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="5" width="18" height="14" rx="2"/><path d="M7 9h.01M11 9h.01M15 9h.01M17 13H7"/></svg></span>' +
    `<span class="smart-input-tool-label">${expanded ? t('smartInput.keysHide') : t('smartInput.keysShow')}</span>`;
  button.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    setTouchKeysExpanded(!expanded);
  });
  return button;
}

function syncMobileAuxiliaryTools(layoutState: AdaptiveFooterLayoutState): void {
  if (!toolButtonsStrip) {
    return;
  }

  for (const node of toolButtonsStrip.querySelectorAll('.smart-input-mobile-aux-tool')) {
    node.remove();
  }
  setAutomationOverflowProxyAnchor(null);

  if (!layoutState.isMobile || layoutState.appServerControlActive) {
    return;
  }

  if (layoutState.touchControlsAvailable) {
    toolButtonsStrip.appendChild(createMobileTouchKeysToolButton(layoutState));
  }
  if (layoutState.showAutomation) {
    const overflowProxy = createAutomationOverflowProxy(true);
    toolButtonsStrip.appendChild(overflowProxy);
    setAutomationOverflowProxyAnchor(overflowProxy);
    toolButtonsStrip.appendChild(createAutomationAddProxy(true));
  }
}

function syncInputRow(layoutState: AdaptiveFooterLayoutState): void {
  if (!footerPrimaryHost || !dockedBar) {
    return;
  }

  footerPrimaryHost.toggleAttribute('hidden', !layoutState.showInput && !hasApprovalBarVisible());
  dockedBar.classList.toggle('visible', layoutState.showInput);

  if (!layoutState.showInput) {
    setToolsPanelOpen(false);
    return;
  }

  dockedBar.dataset.surface = layoutState.appServerControlActive ? 'appServerControl' : 'terminal';
  dockedBar.dataset.device = layoutState.isMobile ? 'mobile' : 'desktop';

  syncSmartInputStopButton();

  activeTextarea = dockedBar.querySelector('.smart-input-textarea');
  if (activeTextarea) {
    activeTextarea.placeholder = t(
      layoutState.isMobile ? 'smartInput.placeholderMobile' : 'smartInput.placeholder',
    );
    applyDraftToTextarea(activeTextarea, layoutState.activeSessionId ?? null);
  }

  renderPinnedToolsForSession(layoutState.activeSessionId ?? null);
  syncRichComposerInputLock();
  toolsToggleBtn?.removeAttribute('hidden');
  syncMobileAuxiliaryTools(layoutState);
  setToolsPanelOpen(toolsPanelOpen);
}

function syncKeyboardReplacementAvailability(layoutState: AdaptiveFooterLayoutState): void {
  if (!layoutState.touchControlsAvailable && keysExpanded) {
    keysExpanded = false;
    closeKeyboardReplacement();
    closeTouchControllerPopup();
  }
  if (mobileTouchControllerHost)
    mobileTouchControllerHost.hidden = !layoutState.touchControlsExpanded;
}

function syncContextRow(layoutState: AdaptiveFooterLayoutState): void {
  if (!footerContextHost) {
    return;
  }

  syncKeyboardReplacementAvailability(layoutState);
  if (layoutState.isMobile) {
    footerContextHost.hidden = true;
    if (touchControllerEl && mobileTouchControllerHost) {
      if (touchControllerEl.parentElement !== mobileTouchControllerHost) {
        mobileTouchControllerHost.appendChild(touchControllerEl);
      }
      touchControllerEl.classList.add('embedded');
      touchControllerEl.classList.toggle('visible', layoutState.touchControlsExpanded);
      mobileTouchControllerHost.hidden = !layoutState.touchControlsExpanded;
    }
    return;
  }

  footerContextHost.replaceChildren();

  if (toolButtonsStrip && toolsPanel && toolButtonsStrip.parentElement !== toolsPanel) {
    toolsPanel.appendChild(toolButtonsStrip);
  }

  if (layoutState.showContext && layoutState.touchControlsAvailable) {
    if (keysExpanded && touchControllerEl) {
      touchControllerEl.classList.add('embedded', 'visible');
      footerContextHost.appendChild(touchControllerEl);
      footerContextHost.hidden = false;
      return;
    }
  }

  touchControllerEl?.classList.remove('visible');
  footerContextHost.hidden = true;
}

function syncFooterRailOrder(layoutState: AdaptiveFooterLayoutState): void {
  if (!footerDock || !footerPrimaryHost || !footerContextHost || !footerStatusHost) {
    return;
  }
  const currentFooterDock = footerDock;

  const managerBar = document.getElementById('manager-bar');
  if (!managerBar) {
    return;
  }

  const rails = {
    primary: footerPrimaryHost,
    automation: managerBar,
    context: footerContextHost,
    status: footerStatusHost,
  } satisfies Record<ReturnType<typeof getAdaptiveFooterRailSequence>[number], HTMLElement>;

  const desiredOrder = getAdaptiveFooterRailSequence(layoutState);
  const needsReorder = desiredOrder.some(
    (key, index) => currentFooterDock.children.item(index) !== rails[key],
  );
  if (!needsReorder) {
    return;
  }

  for (const key of desiredOrder) {
    currentFooterDock.appendChild(rails[key]);
  }
}

function syncStatusRow(layoutState: AdaptiveFooterLayoutState): void {
  if (!footerStatusHost) {
    return;
  }

  footerStatusHost.replaceChildren();
  footerStatusHost.classList.remove('adaptive-footer-status-sheet-open');
  footerStatusHost.dataset.appServerControlCompact = 'false';
  footerStatusHost.toggleAttribute('hidden', !layoutState.showStatus);
  syncAppServerControlQuickSettingsControls();

  if (!layoutState.showStatus || !layoutState.activeSessionId) {
    setAutomationOverflowProxyAnchor(null);
    setAppServerControlQuickSettingsSheetOpen(false);
    return;
  }

  if (layoutState.appServerControlActive) {
    const startupState = getAppServerControlStartupState(layoutState.activeSessionId);
    if (startupState === 'failed') {
      footerStatusHost.dataset.appServerControlCompact = shouldUseCompactAppServerControlStatusRail(
        layoutState,
      )
        ? 'true'
        : 'false';
      footerStatusHost.appendChild(
        createAgentStartupStatus(startupState, layoutState.activeSessionId),
      );
      return;
    }
    const optimistic = canUseOptimisticAppServerControlSurface(
      layoutState.activeSessionId,
      startupState,
    );
    renderAppServerControlStatusRow(
      layoutState,
      startupState,
      startupState !== 'ready' && !optimistic,
    );
    return;
  }

  if (layoutState.isMobile) {
    setAutomationOverflowProxyAnchor(
      (toolButtonsStrip?.querySelector('.smart-input-mobile-automations') as HTMLElement | null) ??
        null,
    );
    footerStatusHost.toggleAttribute('hidden', true);
    return;
  }

  setAutomationOverflowProxyAnchor(null);
  const renderedTerminalStatus = renderTerminalStatusRow({
    autoSendEnabled: canUseSmartInputVoiceSupport() && autoSendEnabled,
    footerStatusHost,
  });
  footerStatusHost.toggleAttribute('hidden', !renderedTerminalStatus);
}

function resolveAgentStartupLabelKey(
  state: 'loading' | 'resuming' | 'failed',
  sessionId?: string | null,
): string {
  if (state === 'failed') return 'smartInput.agentStartupFailed';
  if (state === 'resuming') return 'smartInput.agentResuming';
  const session = sessionId ? getSession(sessionId) : null;
  if (session?.hasAppServerControlHistory || session?.appServerControlResumeThreadId) {
    return 'smartInput.agentResuming';
  }
  return 'smartInput.agentStarting';
}

function createAgentStartupStatus(
  state: 'loading' | 'resuming' | 'failed',
  sessionId?: string | null,
): HTMLElement {
  const status = document.createElement('span');
  status.className = 'adaptive-footer-agent-startup';
  status.dataset.state = state;
  status.setAttribute('role', 'status');
  status.textContent = t(resolveAgentStartupLabelKey(state, sessionId));
  return status;
}

function createInlineAgentStartupIndicator(
  state: 'loading' | 'resuming',
  sessionId?: string | null,
): HTMLElement {
  const status = document.createElement('span');
  status.className = 'agent-startup-inline-status';
  status.dataset.state = state;
  status.setAttribute('role', 'status');
  status.textContent = t(resolveAgentStartupLabelKey(state, sessionId));
  return status;
}

function attachAgentSessionInfoToQuickSettingsRow(
  row: HTMLDivElement,
  sessionId: string,
  startupState: ReturnType<typeof getAppServerControlStartupState> = 'ready',
): void {
  row.querySelector('.agent-session-info-trigger')?.remove();
  row.querySelector('.agent-startup-inline-status')?.remove();
  if (startupState === 'ready') {
    row.appendChild(createAgentSessionInfoButton(sessionId));
  } else if (startupState === 'loading' || startupState === 'resuming') {
    row.appendChild(createInlineAgentStartupIndicator(startupState, sessionId));
  }
}

function appendAgentSessionInfoOrStartup(
  host: HTMLElement,
  sessionId: string,
  startupState: ReturnType<typeof getAppServerControlStartupState>,
): void {
  if (startupState === 'ready') {
    host.appendChild(createAgentSessionInfoButton(sessionId));
  } else if (startupState === 'loading' || startupState === 'resuming') {
    host.appendChild(createInlineAgentStartupIndicator(startupState, sessionId));
  }
}

function hasAppServerControlStatusElements(): boolean {
  return [
    footerStatusHost,
    appServerControlQuickSettingsRow,
    appServerControlQuickSettingsActions,
    appServerControlModelSelect,
    appServerControlEffortSelect,
    appServerControlFastToggle,
    appServerControlPlanSelect,
    appServerControlPermissionSelect,
  ].every(Boolean);
}

function renderAppServerControlStatusRow(
  layoutState: AdaptiveFooterLayoutState,
  startupState: ReturnType<typeof getAppServerControlStartupState>,
  controlsLocked = false,
): void {
  if (
    !hasAppServerControlStatusElements() ||
    !footerStatusHost ||
    !appServerControlQuickSettingsRow
  ) {
    return;
  }

  const sessionId = layoutState.activeSessionId as string;
  const draft = getAppServerControlQuickSettingsDraft(sessionId);
  syncAppServerControlQuickSettingsActions(sessionId);
  const useCompactRail = shouldUseCompactAppServerControlStatusRail(layoutState);
  footerStatusHost.dataset.appServerControlCompact = useCompactRail ? 'true' : 'false';
  appServerControlQuickSettingsRow.dataset.startupState = startupState;

  if (!useCompactRail) {
    appServerControlQuickSettingsRow.classList.remove(
      'smart-input-appServerControl-settings-sheet',
    );
    appServerControlQuickSettingsRow.hidden = false;
    attachAgentSessionInfoToQuickSettingsRow(
      appServerControlQuickSettingsRow,
      sessionId,
      startupState,
    );
    footerStatusHost.appendChild(appServerControlQuickSettingsRow);
    return;
  }

  const summaryBtn = document.createElement('button');
  summaryBtn.type = 'button';
  summaryBtn.className =
    'adaptive-footer-status-summary adaptive-footer-status-summary-appServerControl';
  summaryBtn.disabled = controlsLocked;
  summaryBtn.textContent = formatAppServerControlQuickSettingsSummary(
    draft,
    getAppServerControlQuickSettingsProvider(sessionId),
  );
  summaryBtn.dataset.planMode = draft.planMode;
  summaryBtn.setAttribute(
    'aria-expanded',
    appServerControlQuickSettingsSheetOpen ? 'true' : 'false',
  );
  summaryBtn.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    if (controlsLocked) return;
    setAppServerControlQuickSettingsSheetOpen(!appServerControlQuickSettingsSheetOpen);
  });
  appServerControlSettingsSummaryBtn = summaryBtn;
  footerStatusHost.appendChild(summaryBtn);
  appendAgentSessionInfoOrStartup(footerStatusHost, sessionId, startupState);

  setAutomationOverflowProxyAnchor(null);
  if (layoutState.isMobile && layoutState.showAutomation) {
    const overflowProxy = createAutomationOverflowProxy();
    footerStatusHost.appendChild(overflowProxy);
    setAutomationOverflowProxyAnchor(overflowProxy);
  }

  appServerControlQuickSettingsRow.classList.add('smart-input-appServerControl-settings-sheet');
  appServerControlQuickSettingsRow.hidden = !appServerControlQuickSettingsSheetOpen;
  if (appServerControlQuickSettingsSheetOpen) {
    footerStatusHost.classList.add('adaptive-footer-status-sheet-open');
    footerStatusHost.appendChild(appServerControlQuickSettingsRow);
  }
}

function shouldUseCompactAppServerControlStatusRail(
  layoutState: AdaptiveFooterLayoutState,
): boolean {
  if (layoutState.isMobile) {
    return true;
  }

  const availableWidth = Math.round(footerDock?.getBoundingClientRect().width ?? window.innerWidth);
  return availableWidth <= 720;
}

function syncAppServerControlQuickSettingsActions(_sessionId: string): void {
  if (!appServerControlQuickSettingsActions) return;
  appServerControlQuickSettingsActions.replaceChildren();
  appServerControlQuickSettingsActions.hidden = true;
}

function setToolsPanelOpen(open: boolean): void {
  if (!toolsPanel || !toolsToggleBtn) {
    return;
  }

  const canOpen = Boolean(toolButtonsStrip) && !toolsToggleBtn.hidden;
  const shouldOpen = open && canOpen;
  toolsPanelOpen = shouldOpen;
  if (toolButtonsStrip && toolButtonsStrip.parentElement !== toolsPanel) {
    toolsPanel.appendChild(toolButtonsStrip);
  }
  toolsPanel.hidden = !shouldOpen;
  toolsPanel.parentElement?.classList.toggle('smart-input-row-tools-open', shouldOpen);
  toolsToggleBtn.setAttribute('aria-expanded', shouldOpen ? 'true' : 'false');
  toolsToggleBtn.classList.toggle('open', shouldOpen);
  if (!isMobileViewport() && !footerResizeObserver) {
    queueFooterReserveSync();
  }
}

function maybePinToolForActiveSession(
  tool: ToolKind,
  pinOnUse: boolean,
  closePanel: boolean = true,
): void {
  if (!pinOnUse) {
    return;
  }
  const sessionId = $activeSessionId.get();
  if (!sessionId) {
    return;
  }
  pinToolForSession(sessionId, tool);
  if (closePanel && toolsPanelOpen) {
    setToolsPanelOpen(false);
  }
}

function renderPinnedToolsForSession(sessionId: string | null): void {
  if (!inlineToolHost) {
    return;
  }
  inlineToolHost.replaceChildren();
  // Compact layouts keep every tool in the panel, preserving room for the prompt.
  if (!sessionId || isMobileViewport()) {
    inlineToolHost.hidden = true;
    return;
  }
  const pinnedTools = sessionPinnedTools.get(sessionId) ?? [];
  let visibleToolCount = 0;
  for (const tool of pinnedTools) {
    const button = createToolButton(tool, false, getToolButtonRenderArgs());
    if (!button.hidden) {
      visibleToolCount += 1;
    }
    inlineToolHost.appendChild(button);
  }

  inlineToolHost.hidden = visibleToolCount === 0;
  syncVoiceInputAvailability();
}

function setAppServerControlQuickSettingsSheetOpen(open: boolean): void {
  appServerControlQuickSettingsSheetOpen = open;
  if (appServerControlSettingsSummaryBtn) {
    appServerControlSettingsSummaryBtn.setAttribute('aria-expanded', open ? 'true' : 'false');
  }
  if (
    appServerControlQuickSettingsRow &&
    appServerControlQuickSettingsRow.classList.contains(
      'smart-input-appServerControl-settings-sheet',
    )
  ) {
    appServerControlQuickSettingsRow.hidden = !open;
    footerStatusHost?.classList.toggle('adaptive-footer-status-sheet-open', open);
    if (open && footerStatusHost && !footerStatusHost.contains(appServerControlQuickSettingsRow)) {
      footerStatusHost.appendChild(appServerControlQuickSettingsRow);
    }
  }
  if (!footerResizeObserver) {
    queueFooterReserveSync();
  }
}

function closeFooterTransientUi(): boolean {
  let closedAny = false;
  if (toolsPanel && !toolsPanel.hidden) {
    setToolsPanelOpen(false);
    closedAny = true;
  }
  if (appServerControlQuickSettingsSheetOpen) {
    setAppServerControlQuickSettingsSheetOpen(false);
    closedAny = true;
  }
  return closedAny;
}

function clearSendAutoSendLongPressTimer(): void {
  if (sendAutoSendLongPressTimer !== null) {
    window.clearTimeout(sendAutoSendLongPressTimer);
    sendAutoSendLongPressTimer = null;
  }
}

function applyAutoSendEnabled(next: boolean): void {
  autoSendEnabled = next;
  try {
    localStorage.setItem('smartinput-autosend', String(autoSendEnabled));
  } catch {
    /* Ignore storage errors. */
  }
  const settingToggle = document.getElementById(
    'setting-voice-autosend',
  ) as HTMLInputElement | null;
  if (settingToggle && settingToggle.checked !== autoSendEnabled) {
    settingToggle.checked = autoSendEnabled;
  }
  updateAutoSendVisibilitySupport({ dockedBar, sendBtn, autoSendEnabled });
  syncSmartInputVisibility();
}

function toggleAutoSendEnabled(): void {
  if (!canUseSmartInputVoiceSupport()) {
    return;
  }
  applyAutoSendEnabled(!autoSendEnabled);
}

if (typeof window !== 'undefined') {
  window.addEventListener('tlbx-voice-autosend-changed', (event) => {
    const next = (event as CustomEvent<boolean>).detail;
    if (typeof next === 'boolean' && next !== autoSendEnabled) {
      applyAutoSendEnabled(next);
    }
  });
}

function toggleAppServerControlPlanMode(sessionId: string): void {
  const draft = getAppServerControlQuickSettingsDraft(sessionId);
  void configureAppServerControlQuickSettings(sessionId, {
    planMode: draft.planMode === 'on' ? 'off' : 'on',
  });
  syncSmartInputVisibility();
}

function handleSmartInputShiftTabShortcut(event: KeyboardEvent): boolean {
  const sessionId = $activeSessionId.get();
  const shiftTabAction = resolveSmartInputShiftTabAction(
    event,
    sessionId ? getActiveTab(sessionId) : null,
  );
  if (shiftTabAction === 'toggle-appServerControl-plan-mode' && sessionId) {
    event.preventDefault();
    toggleAppServerControlPlanMode(sessionId);
    return true;
  }
  if (shiftTabAction === 'forward-to-terminal' && sessionId) {
    event.preventDefault();
    sendInput(sessionId, '\x1b[Z');
    return true;
  }

  return false;
}

function renderAppServerControlAttachmentDrafts(sessionId: string | null): void {
  renderAppServerControlAttachmentDraftView({
    attachments:
      sessionId && !isAppServerControlActiveSession(sessionId)
        ? getAppServerControlDraftAttachments(sessionId)
        : [],
    host: appServerControlAttachmentHost,
    onOpenAttachment: (currentSessionId, attachment) => {
      void openAppServerControlDraftAttachment(
        currentSessionId,
        attachment,
        getAppServerControlDraftAttachments(currentSessionId),
      );
    },
    onFocusTextarea: () => {
      focusSmartInput();
    },
    onRemoveAttachment: removeAppServerControlComposerFile,
    sessionId,
  });
}

function removeAppServerControlComposerFile(sessionId: string, attachmentId: string): void {
  removeAttachmentsByIds(sessionId, [attachmentId]);
}

function finalizeInsertedComposerReferences(
  sessionId: string,
  selection: SmartInputComposerSelection,
  insertedReferenceIds: readonly string[],
): void {
  if (richComposer?.isActive(sessionId)) {
    richComposer.insertReferences(sessionId, insertedReferenceIds);
    return;
  }
  if (insertedReferenceIds.length === 0) {
    if ($activeSessionId.get() === sessionId) {
      renderSessionDraftIntoTextarea(sessionId, activeTextarea);
    }
    return;
  }

  const draft = getSessionDraft(sessionId);
  const removedReferenceIds = getSmartInputComposerReferenceIdsInSelection(
    draft,
    selection,
    (referenceId) => resolveComposerReference(sessionId, referenceId),
  );
  const insertResult = insertSmartInputComposerReferences(
    draft,
    selection,
    insertedReferenceIds,
    (referenceId) => resolveComposerReference(sessionId, referenceId),
  );
  updateSessionDraftAndTextarea(
    sessionId,
    insertResult.draft,
    activeTextarea,
    $activeSessionId.get() === sessionId ? insertResult.selection : null,
  );
  removeAttachmentsByIds(sessionId, removedReferenceIds);
}

async function addAppServerControlComposerFiles(
  sessionId: string,
  files: readonly File[],
  selection: SmartInputComposerSelection | null = null,
): Promise<void> {
  if (richComposer?.isActive(sessionId)) {
    richComposer.insertFiles(sessionId, files);
    return;
  }
  resetPromptHistoryNavigation(sessionId);
  const nextAttachments = [...getAppServerControlDraftAttachments(sessionId)];
  const nextSelection =
    selection ??
    (() => {
      const draftTextLength = getSessionDraftText(sessionId).length;
      return { start: draftTextLength, end: draftTextLength };
    })();
  const insertedReferenceIds: string[] = [];
  let errorMessage: string | null = null;

  const uploadResults = await Promise.all(
    files.map(async (file) => {
      if (
        isAppServerControlComposerImageFile(file) &&
        file.size > MAX_APP_SERVER_CONTROL_IMAGE_BYTES
      ) {
        return {
          file,
          uploadedPath: null,
          error: `${t('smartInput.imageTooLarge')}: ${file.name}`,
        };
      }
      const uploadedPath = await uploadFile(sessionId, file);
      if (!uploadedPath) {
        return {
          file,
          uploadedPath: null,
          error: `${t('smartInput.attachmentUploadFailed')}: ${file.name}`,
        };
      }
      return { file, uploadedPath, error: null };
    }),
  );

  for (const { file, uploadedPath, error } of uploadResults) {
    if (error || !uploadedPath) {
      errorMessage ??= error;
      continue;
    }

    const attachment = isAppServerControlComposerImageFile(file)
      ? createImageDraftAttachmentWithReference(sessionId, file, uploadedPath)
      : createAppServerControlComposerDraftAttachment(sessionId, file, uploadedPath);
    nextAttachments.push(attachment);
    if (attachment.referenceLabel) {
      insertedReferenceIds.push(attachment.id);
    }
  }

  setAppServerControlDraftAttachments(sessionId, nextAttachments);
  finalizeInsertedComposerReferences(sessionId, nextSelection, insertedReferenceIds);
  renderAppServerControlAttachmentDrafts($activeSessionId.get());

  if (errorMessage) {
    showDropToast(errorMessage);
  }

  if ($activeSessionId.get() === sessionId) {
    focusSmartInput();
  }
}

// eslint-disable-next-line complexity -- ordered mixed paste staging has to branch by part kind and upload failures.
async function addAppServerControlComposerPasteParts(
  sessionId: string,
  parts: readonly AppServerControlComposerPastePart[],
  selection: SmartInputComposerSelection | null = null,
): Promise<void> {
  resetPromptHistoryNavigation(sessionId);
  let nextSelection =
    selection ??
    (() => {
      const draftTextLength = getSessionDraftText(sessionId).length;
      return { start: draftTextLength, end: draftTextLength };
    })();
  const nextAttachments = [...getAppServerControlDraftAttachments(sessionId)];
  let nextDraft = getSessionDraft(sessionId);
  const removedReferenceIds = getSmartInputComposerReferenceIdsInSelection(
    nextDraft,
    nextSelection,
    (referenceId) => resolveComposerReference(sessionId, referenceId),
  );
  let errorMessage: string | null = null;
  const nextReferenceOrdinalByKind: Partial<Record<SmartInputComposerReferenceKind, number>> = {
    image: allocateReferenceOrdinalFromDraftAndAttachments(nextDraft, nextAttachments, 'image'),
    text: allocateReferenceOrdinalFromDraftAndAttachments(nextDraft, nextAttachments, 'text'),
  };

  for (const part of parts) {
    if (part.kind === 'text') {
      if (!part.text) {
        continue;
      }

      if (!shouldConvertPastedTextToSmartInputReference(part.text)) {
        const insertResult = insertSmartInputComposerText(
          nextDraft,
          nextSelection,
          part.text,
          (referenceId) => resolveComposerReference(sessionId, referenceId),
        );
        nextDraft = insertResult.draft;
        nextSelection = insertResult.selection;
        continue;
      }

      const textFile = buildSmartInputTextReferenceFile(part.text);
      const uploadedPath = await uploadFile(sessionId, textFile);
      if (!uploadedPath) {
        errorMessage ??= `${t('smartInput.attachmentUploadFailed')}: ${textFile.name}`;
        continue;
      }

      const attachment = createTextDraftAttachmentWithReference(
        sessionId,
        textFile,
        uploadedPath,
        part.text,
        nextReferenceOrdinalByKind.text ?? 1,
      );
      nextReferenceOrdinalByKind.text = (attachment.referenceOrdinal ?? 0) + 1;
      nextDraft = carryAllocatedReferenceOrdinal(nextDraft, 'text', attachment.referenceOrdinal);
      nextAttachments.push(attachment);
      setAppServerControlDraftAttachments(sessionId, nextAttachments);
      const insertResult = insertSmartInputComposerReference(
        nextDraft,
        nextSelection,
        attachment.id,
        (referenceId) => resolveComposerReference(sessionId, referenceId),
      );
      nextDraft = insertResult.draft;
      nextSelection = insertResult.selection;
      continue;
    }

    const file = part.file;
    if (file.size > MAX_APP_SERVER_CONTROL_IMAGE_BYTES) {
      errorMessage = `${t('smartInput.imageTooLarge')}: ${file.name}`;
      continue;
    }

    const uploadedPath = await uploadFile(sessionId, file);
    if (!uploadedPath) {
      errorMessage ??= `${t('smartInput.attachmentUploadFailed')}: ${file.name}`;
      continue;
    }

    const attachment = createImageDraftAttachmentWithReference(
      sessionId,
      file,
      uploadedPath,
      nextReferenceOrdinalByKind.image ?? 1,
    );
    nextReferenceOrdinalByKind.image = (attachment.referenceOrdinal ?? 0) + 1;
    nextDraft = carryAllocatedReferenceOrdinal(nextDraft, 'image', attachment.referenceOrdinal);
    nextAttachments.push(attachment);
    setAppServerControlDraftAttachments(sessionId, nextAttachments);
    const insertResult = insertSmartInputComposerReference(
      nextDraft,
      nextSelection,
      attachment.id,
      (referenceId) => resolveComposerReference(sessionId, referenceId),
    );
    nextDraft = insertResult.draft;
    nextSelection = insertResult.selection;
  }

  setAppServerControlDraftAttachments(sessionId, nextAttachments);
  updateSessionDraftAndTextarea(
    sessionId,
    nextDraft,
    activeTextarea,
    $activeSessionId.get() === sessionId ? nextSelection : null,
  );
  removeAttachmentsByIds(sessionId, removedReferenceIds);
  renderAppServerControlAttachmentDrafts($activeSessionId.get());

  if (errorMessage) {
    showDropToast(errorMessage);
  }

  if ($activeSessionId.get() === sessionId) {
    focusSmartInput();
  }
}

function carryAllocatedReferenceOrdinal(
  draft: SmartInputComposerDraft,
  kind: SmartInputComposerReferenceKind,
  ordinal: number | null,
): SmartInputComposerDraft {
  if (!ordinal) {
    return draft;
  }

  return {
    ...draft,
    nextOrdinalByKind: {
      ...draft.nextOrdinalByKind,
      [kind]: Math.max(draft.nextOrdinalByKind[kind] ?? 1, ordinal + 1),
    },
  };
}

function insertComposerTextAtSelection(
  sessionId: string,
  textarea: HTMLTextAreaElement | null,
  text: string,
): void {
  if (richComposer?.isActive(sessionId)) {
    richComposer.insertText(text);
    return;
  }
  resetPromptHistoryNavigation(sessionId);
  const targetTextarea = textarea ?? activeTextarea;
  if (!targetTextarea) {
    setSessionDraftText(sessionId, `${getSessionDraftText(sessionId)}${text}`);
    return;
  }

  const draft = getSessionDraft(sessionId);
  const selection = getSmartInputComposerSelection(targetTextarea);
  const removedReferenceIds = getSmartInputComposerReferenceIdsInSelection(
    draft,
    selection,
    (referenceId) => resolveComposerReference(sessionId, referenceId),
  );
  const insertResult = insertSmartInputComposerText(draft, selection, text, (referenceId) =>
    resolveComposerReference(sessionId, referenceId),
  );
  updateSessionDraftAndTextarea(
    sessionId,
    insertResult.draft,
    targetTextarea,
    insertResult.selection,
  );
  removeAttachmentsByIds(sessionId, removedReferenceIds);
}

function deleteComposerRangeFromSelection(
  sessionId: string,
  textarea: HTMLTextAreaElement,
  direction: 'backward' | 'forward',
): void {
  resetPromptHistoryNavigation(sessionId);
  const deleteResult =
    direction === 'backward'
      ? deleteSmartInputComposerBackward(
          getSessionDraft(sessionId),
          getSmartInputComposerSelection(textarea),
          (referenceId) => resolveComposerReference(sessionId, referenceId),
        )
      : deleteSmartInputComposerForward(
          getSessionDraft(sessionId),
          getSmartInputComposerSelection(textarea),
          (referenceId) => resolveComposerReference(sessionId, referenceId),
        );

  updateSessionDraftAndTextarea(sessionId, deleteResult.draft, textarea, deleteResult.selection);
  removeAttachmentsByIds(sessionId, deleteResult.removedReferenceIds);
}

// eslint-disable-next-line complexity -- beforeinput normalization must branch on browser input types to keep inline references atomic inside the textarea.
function handleSmartInputBeforeInput(event: InputEvent, textarea: HTMLTextAreaElement): void {
  const sessionId = $activeSessionId.get();
  if (!sessionId || !draftHasInlineReferences(sessionId)) {
    return;
  }

  switch (event.inputType) {
    case 'deleteContentBackward':
    case 'deleteWordBackward':
    case 'deleteSoftLineBackward':
    case 'deleteHardLineBackward':
      event.preventDefault();
      deleteComposerRangeFromSelection(sessionId, textarea, 'backward');
      return;
    case 'deleteContentForward':
    case 'deleteWordForward':
    case 'deleteSoftLineForward':
    case 'deleteHardLineForward':
      event.preventDefault();
      deleteComposerRangeFromSelection(sessionId, textarea, 'forward');
      return;
    case 'insertText':
    case 'insertCompositionText':
    case 'insertReplacementText':
      event.preventDefault();
      insertComposerTextAtSelection(sessionId, textarea, event.data ?? '');
      return;
    case 'insertLineBreak':
    case 'insertParagraph':
      event.preventDefault();
      insertComposerTextAtSelection(sessionId, textarea, '\n');
      return;
    default:
      syncTextareaSelectionToComposerBoundaries(textarea);
  }
}

function handleSmartInputCut(event: ClipboardEvent, textarea: HTMLTextAreaElement): void {
  const sessionId = $activeSessionId.get();
  if (!sessionId || !draftHasInlineReferences(sessionId)) {
    return;
  }

  const draft = getSessionDraft(sessionId);
  const selection = normalizeSmartInputComposerSelection(
    draft,
    getSmartInputComposerSelection(textarea),
    (referenceId) => resolveComposerReference(sessionId, referenceId),
  );
  if (selection.start === selection.end) {
    return;
  }

  event.preventDefault();
  event.clipboardData?.setData(
    'text/plain',
    getSessionDraftText(sessionId).slice(selection.start, selection.end),
  );
  const deleteResult = deleteSmartInputComposerBackward(draft, selection, (referenceId) =>
    resolveComposerReference(sessionId, referenceId),
  );
  updateSessionDraftAndTextarea(sessionId, deleteResult.draft, textarea, deleteResult.selection);
  removeAttachmentsByIds(sessionId, deleteResult.removedReferenceIds);
}

// Viewer exports always append. A selection left in the editor may include the source image.
export async function attachViewerImage(
  sessionId: string,
  file: File,
  originalPath: string,
): Promise<void> {
  if ($activeSessionId.get() !== sessionId) throw new Error(t('smartInput.richTargetChanged'));
  if ($layout.get().root && !isMobileViewport() && tiledComposerHooks) {
    const result = await tiledComposerHooks.onFilesSelected(sessionId, [file]);
    if (result === 'failed') throw new Error(t('smartInput.attachmentUploadFailed'));
    if (result) return;
  }
  if (richComposer?.isActive(sessionId))
    return richComposer.appendImage(sessionId, file, originalPath);
  const mode = $currentSettings.get()?.inputMode;
  if (mode !== 'smartinput' && mode !== 'both') throw new Error(t('fileViewer.noChat'));
  await enqueueComposerPendingOperation(sessionId, async () => {
    const attachment = await stageRichComposerFile(sessionId, file, originalPath);
    const end = getSessionDraftText(sessionId).length;
    finalizeInsertedComposerReferences(sessionId, { start: end, end }, [attachment.id]);
    renderAppServerControlAttachmentDrafts($activeSessionId.get());
  });
}

async function handleDroppedSessionFiles(
  sessionId: string,
  files: readonly File[],
): Promise<boolean> {
  if (!sessionId || files.length === 0) {
    return false;
  }

  if (Boolean($layout.get().root) && !isMobileViewport() && tiledComposerHooks) {
    const handled = await tiledComposerHooks.onFilesSelected(sessionId, files);
    if (handled) {
      closeTiledToolsPopover();
      return true;
    }
  }

  const isAppServerControl = isAppServerControlActiveSession(sessionId);
  const inputMode = $currentSettings.get()?.inputMode;
  const composerAvailable =
    isAppServerControl || inputMode === 'smartinput' || inputMode === 'both';
  if (!composerAvailable) {
    return false;
  }

  await addAppServerControlComposerFiles(
    sessionId,
    files,
    $activeSessionId.get() === sessionId && activeTextarea
      ? getSmartInputComposerSelection(activeTextarea)
      : null,
  );
  return true;
}

async function handleSmartInputSelectedFiles(files: FileList): Promise<void> {
  const sessionId = $activeSessionId.get();
  if (!sessionId || files.length === 0) {
    return;
  }

  if (Boolean($layout.get().root) && !isMobileViewport() && tiledComposerHooks) {
    const handled = await tiledComposerHooks.onFilesSelected(sessionId, Array.from(files));
    if (handled) {
      closeTiledToolsPopover();
      return;
    }
  }

  await addAppServerControlComposerFiles(
    sessionId,
    Array.from(files),
    activeTextarea ? getSmartInputComposerSelection(activeTextarea) : null,
  );
}

function clearSubmittedSmartInputState(sessionId: string, ta: HTMLTextAreaElement): void {
  resetPromptHistoryNavigation(sessionId);
  sessionDrafts.delete(sessionId);
  persistSmartInputCurrentDraft(sessionId, null);
  richComposer?.forget(sessionId);
  ta.value = '';
  clearAppServerControlDraftAttachments(sessionId);
  syncDraftForActiveSession();
  renderAppServerControlAttachmentDrafts($activeSessionId.get());
  ta.scrollTop = 0;
  resizeSmartInputTextarea(ta);
  if (!footerResizeObserver) {
    queueFooterReserveSync();
  }
  if ($activeSessionId.get() === sessionId) focusSmartInput();
}

async function sendTerminalComposerTurn(
  sessionId: string,
  ta: HTMLTextAreaElement,
  draft: SmartInputComposerDraft,
  attachments: readonly AppServerControlComposerDraftAttachment[],
): Promise<boolean> {
  const request = await prepareSmartInputTerminalTurn({
    sessionId,
    draft,
    attachments,
    bracketedPasteModeEnabled: isBracketedPasteEnabled(sessionId),
    uploadFailureMessage: t('smartInput.attachmentUploadFailed'),
    uploadFile,
  });
  if (!request.text && (request.terminalReplay?.length ?? 0) === 0) {
    return false;
  }

  await sendCommandBayPrompt(sessionId, request);
  pushCurrentPromptToHistory(sessionId);
  clearSubmittedSmartInputState(sessionId, ta);
  collapseComposerAfterSuccessfulSend(sessionId);
  return true;
}

async function handleAgentComposerCommand(
  sessionId: string,
  text: string,
  ta: HTMLTextAreaElement,
): Promise<boolean> {
  const match = /^\/([a-z][\w:-]*)(?:\s+(.*))?$/is.exec(text.trim());
  if (!match) return false;
  const name = (match[1] ?? '').toLowerCase();
  const rawArgs = match[2]?.trim() ?? '';
  const command = getAgentSessionCommands(sessionId).find(
    (entry) => entry.name.toLowerCase() === name,
  );
  if (!command) throw new Error(sessionToolText('unknownCommand'));
  if (!command.local) return false;
  if (rawArgs && !command.acceptsArgs) throw new Error(sessionToolText('noArguments'));
  if (name === 'compact' || name === 'rewind') {
    await executeAgentSessionTool(sessionId, name, rawArgs);
    clearSubmittedSmartInputState(sessionId, ta);
  } else {
    clearSubmittedSmartInputState(sessionId, ta);
    const tool: SessionTool = name === 'context' ? 'usage' : (name as SessionTool);
    await executeAgentSessionTool(sessionId, tool, rawArgs);
  }
  return true;
}

async function sendQuestionComposerAnswer(args: {
  sessionId: string;
  ta: HTMLTextAreaElement;
  draft: SmartInputComposerDraft;
  attachments: AppServerControlComposerDraftAttachment[];
  text: string;
  isCurrentDocument: () => boolean;
}): Promise<boolean> {
  const { sessionId, ta, draft, attachments, text, isCurrentDocument } = args;
  // Local dialogs must never be treated as an answer to a pending controller request.
  if (attachments.length === 0 && /^\/(?:handoff|automate)$/i.test(text.trim())) return false;
  const answerTarget = getQuestionAnswer(sessionId);
  if (answerTarget) {
    if (!answerTarget.isCurrent()) throw new Error(t('appServerControl.request.noLongerOpen'));
    const prepared = await prepareSmartInputOutboundPrompt({
      sessionId,
      draft,
      attachments,
      uploadFailureMessage: t('smartInput.attachmentUploadFailed'),
      attachmentReadFailureMessage: t('smartInput.attachmentSendFailed'),
      uploadFile,
    });
    if (
      !isCurrentDocument() ||
      getQuestionAnswer(sessionId) !== answerTarget ||
      !answerTarget.isCurrent()
    )
      throw new Error(t('smartInput.richTargetChanged'));
    // Native answer protocols carry strings. Preserve uploaded files/images as
    // readable host paths, while rich text and pasted text blocks stay intact.
    const answer = [prepared.text, ...prepared.attachments.map((item) => item.path)]
      .filter(Boolean)
      .join('\n\n');
    await answerTarget.answer(answer);
    if (getQuestionAnswer(sessionId) === answerTarget) endQuestionAnswer(sessionId);
    if (isCurrentDocument()) clearSubmittedSmartInputState(sessionId, ta);
    return true;
  }
  return false;
}

function captureRichComposerDraft(sessionId: string): Omit<PendingComposerPrompt, 'id'> | null {
  const draft = cloneSmartInputComposerDraft(getSessionDraft(sessionId));
  const ids = new Set(getSmartInputComposerReferenceIds(draft));
  const attachments = cloneAppServerControlComposerDraftAttachments(
    getAppServerControlDraftAttachments(sessionId).filter((entry) => ids.has(entry.id)),
  );
  const text = getSessionDraftText(sessionId);
  return text || attachments.length ? { draft, text, attachments } : null;
}

async function sendRichComposerTurn(sessionId: string, ta: HTMLTextAreaElement): Promise<void> {
  const editor = richComposer;
  const startupState = getAppServerControlStartupState(sessionId);
  if (
    !editor ||
    editor.isSubmitting(sessionId) ||
    (startupState !== 'ready' && startupState !== 'loading')
  )
    return;
  let handledCommand = false;
  const isCurrentDocument = editor.captureDocumentGuard(sessionId);
  const finishSubmission = editor.beginSubmission(sessionId);
  try {
    await waitForComposerPasteStagingToSettle(sessionId);
    if (!isCurrentDocument()) return;
    if (editor.hasUnresolvedInput(sessionId))
      throw new Error(t('smartInput.attachmentUploadFailed'));
    const snapshot = captureRichComposerDraft(sessionId);
    if (!snapshot) return;
    const { draft, attachments, text } = snapshot;
    // Keep the draft and its attachments intact if consent is declined.
    await requireNativeAgentConsent(sessionId);
    if (!isCurrentDocument()) return;
    if (
      await sendQuestionComposerAnswer({
        sessionId,
        ta,
        draft,
        attachments,
        text,
        isCurrentDocument,
      })
    )
      return;
    if (attachments.length === 0) {
      handledCommand = await handleAgentComposerCommand(sessionId, text, ta);
      if (handledCommand) return;
    }
    pushCurrentPromptToHistory(sessionId);
    clearSubmittedSmartInputState(sessionId, ta);
    collapseComposerAfterSuccessfulSend(sessionId);
    dispatchOrQueueRichComposerTurn(sessionId, { id: '', text, draft, attachments }, ta);
  } catch (error) {
    showDropToast(error instanceof Error ? error.message : t('smartInput.attachmentSendFailed'));
  } finally {
    finishSubmission();
    focusAfterComposerSend(sessionId, handledCommand);
  }
}

function dispatchOrQueueRichComposerTurn(
  sessionId: string,
  item: PendingComposerPrompt,
  ta: HTMLTextAreaElement | null,
): void {
  if (shouldQueuePendingPrompt(sessionId)) {
    enqueuePendingComposerPrompt(sessionId, item);
    return;
  }
  void dispatchPreparedRichComposerTurn(sessionId, item, ta);
}

function shouldQueuePendingPrompt(sessionId: string): boolean {
  if (
    getAppServerControlStartupState(sessionId) !== 'ready' ||
    getPendingComposerPrompts(sessionId).length
  )
    return true;
  if (!hasInterruptibleAppServerControlTurnWork(sessionId)) return false;
  const provider =
    getAppServerControlActiveProvider(sessionId) ??
    getAppServerControlQuickSettingsProvider(sessionId);
  return !supportsNativeMidTurnSteer(provider, hasNativeMidTurnSteer(sessionId));
}

function dispatchPreparedRichComposerTurn(
  sessionId: string,
  item: PendingComposerPrompt,
  ta: HTMLTextAreaElement | null,
): Promise<void> {
  const { text, draft, attachments } = item;
  const optimisticAttachments = attachments
    .filter((attachment) => attachment.referenceKind !== 'text')
    .map((attachment) => ({
      kind: attachment.kind,
      path: attachment.uploadedPath ?? '',
      displayName: attachment.displayName,
      mimeType: attachment.mimeType,
    }));
  const optimisticRequest = createAppServerControlTurnRequest(
    text,
    optimisticAttachments,
    sessionId,
  );
  const optimisticId = dispatchSubmittedAppServerControlTurn(sessionId, optimisticRequest);

  return (async () => {
    const liveSessionId = isPendingOrAttachingAcpSession(sessionId)
      ? await waitForAcpSessionReady(sessionId)
      : sessionId;
    if (getAppServerControlStartupState(liveSessionId) === 'loading') {
      await waitForAppServerControlSessionReady(liveSessionId);
    }
    const { submittedTurn } = await submitAppServerControlComposerDraft({
      sessionId: liveSessionId,
      draft,
      attachments,
      uploadFailureMessage: t('smartInput.attachmentUploadFailed'),
      attachmentReadFailureMessage: t('smartInput.attachmentSendFailed'),
      uploadFile,
      createTurnRequest: createAppServerControlTurnRequest,
      submitTurn: (targetSessionId, request) =>
        submitAppServerControlComposerPrompt(
          targetSessionId,
          request,
          sendCommandBayPrompt,
          optimisticId,
        ),
    });
    await submittedTurn;
  })().catch((error: unknown) => {
    const message = error instanceof Error ? error.message : t('smartInput.attachmentSendFailed');
    const liveId = resolveLiveAcpSessionId(sessionId);
    failOptimisticAppServerControlTurn(liveId, optimisticId, optimisticRequest, message);
    if (text && ta && !ta.value.trim() && $activeSessionId.get() === sessionId) {
      ta.value = text;
      ta.dispatchEvent(new Event('input', { bubbles: true }));
    }
    showDropToast(message);
  });
}

function focusAfterComposerSend(sessionId: string, handledCommand: boolean): void {
  if (!handledCommand && $activeSessionId.get() === sessionId) focusSmartInput();
}

async function sendText(ta: HTMLTextAreaElement): Promise<void> {
  const sessionId = $activeSessionId.get();
  if (!sessionId) return;
  // Do not clear the live document (including attachments and selection)
  // or queue a command while its destination is known to be unavailable.
  if (isRemoteSessionUnavailable(getSession(sessionId))) {
    showDropToast(t('auth.connectionError'));
    return;
  }
  if (isAppServerControlActiveSession(sessionId)) {
    await sendRichComposerTurn(sessionId, ta);
    return;
  }
  try {
    await terminalSends.run(sessionId, async () => {
      await waitForComposerPasteStagingToSettle(sessionId);
      if ($activeSessionId.get() !== sessionId) return;
      await sendTerminalComposerTurn(
        sessionId,
        ta,
        getSessionDraft(sessionId),
        getAppServerControlDraftAttachments(sessionId),
      );
    });
  } catch (error) {
    showDropToast(error instanceof Error ? error.message : String(error));
  }
}

function persistDraftForSession(sessionId: string | null, draftOverride?: string): void {
  if (!sessionId) {
    return;
  }

  if (typeof draftOverride === 'string') {
    setSessionDraftText(sessionId, draftOverride);
    return;
  }

  if (
    !activeTextarea ||
    $activeSessionId.get() !== sessionId ||
    draftHasInlineReferences(sessionId) ||
    richComposer?.isActive(sessionId)
  ) {
    return;
  }

  setSessionDraftText(sessionId, activeTextarea.value);
}

function applyDraftToTextarea(
  textarea: HTMLTextAreaElement | null,
  sessionId: string | null,
): void {
  renderSessionDraftIntoTextarea(sessionId, textarea);
}
function syncDraftForActiveSession(): void {
  syncQuestionAnswerBox?.();
  syncElevatedBar?.();
  syncSecretPromptBar?.();
  syncPendingPromptBar?.();
  const sessionId = $activeSessionId.get();
  applyDraftToTextarea(activeTextarea, sessionId);
  renderAppServerControlAttachmentDrafts(sessionId);
  syncAppServerControlQuickSettingsControls();
}

export function removeSmartInputSessionState(sessionId: string): void {
  endQuestionAnswer(sessionId);
  clearPendingComposerPrompts(sessionId);
  sessionDrafts.delete(sessionId);
  persistSmartInputCurrentDraft(sessionId, null);
  richComposer?.forget(sessionId);
  sessionComposerPendingOperations.delete(sessionId);
  clearAppServerControlDraftAttachmentsForSession(
    appServerControlAttachmentDrafts,
    sessionId,
    true,
  );
  forgetPromptDraftSyncSession(sessionId);
  sessionPromptHistories.delete(sessionId);
  resetPromptHistoryNavigation(sessionId);
  sessionPinnedTools.delete(sessionId);
  sessionComposerExpanded.delete(sessionId);
  if ($activeSessionId.get() === sessionId) {
    syncDraftForActiveSession();
    renderPinnedToolsForSession(sessionId);
  }
}
function beginRecording(pinOnUse: boolean = false): void {
  if (!canUseSmartInputVoiceSupport()) return;
  if (isRecording) return;
  isRecording = true;
  pendingMicPinSessionId = pinOnUse ? ($activeSessionId.get() ?? null) : null;
  getMicButtonsSupport(footerDock).forEach((button) => {
    button.classList.add('recording');
  });

  const ta = activeTextarea;
  startHistoryion(
    (delta) => {
      const sessionId = $activeSessionId.get();
      if (sessionId && Boolean($layout.get().root) && !isMobileViewport() && tiledComposerHooks) {
        if (tiledComposerHooks.insertText(sessionId, delta)) {
          return;
        }
      }
      if (ta && sessionId && !autoSendEnabled) {
        insertComposerTextAtSelection(sessionId, ta, delta);
      }
    },
    (completed) => {
      if (!completed) return;
      const sessionId = $activeSessionId.get();
      if (sessionId && Boolean($layout.get().root) && !isMobileViewport() && tiledComposerHooks) {
        return;
      }
      if (autoSendEnabled) {
        sendDirectly(completed);
      } else if (ta) {
        if (!sessionId) {
          return;
        }

        // Streaming deltas already entered the structured document at its selection.
        if (richComposer?.isActive(sessionId)) return;
        resetPromptHistoryNavigation(sessionId);
        setSessionDraftText(sessionId, completed);
        renderSessionDraftIntoTextarea(sessionId, ta);
      }
    },
    () => {
      pendingMicPinSessionId = null;
      endRecording();
    },
  );
}

function sendDirectly(text: string): void {
  const sessionId = $activeSessionId.get();
  if (!sessionId) return;
  if (getQuestionAnswer(sessionId) && activeTextarea) {
    insertComposerTextAtSelection(sessionId, activeTextarea, text);
    void sendText(activeTextarea);
    return;
  }
  void submitSessionText(sessionId, text);
}

function endRecording(): void {
  if (!isRecording) return;
  isRecording = false;
  getMicButtonsSupport(footerDock).forEach((button) => {
    button.classList.remove('recording');
  });
  const sessionIdToPin = pendingMicPinSessionId;
  pendingMicPinSessionId = null;
  if (sessionIdToPin) {
    pinToolForSession(sessionIdToPin, 'mic');
  }
  void stopHistoryion();
}

function syncVoiceInputAvailability(): void {
  syncVoiceInputAvailabilitySupport({
    footerDock,
    dockedBar,
    sendBtn,
    autoSendEnabled,
    isRecording,
    endRecording,
  });
}

/* eslint-enable max-lines */

function pinToolForSession(sessionId: string, tool: ToolKind): void {
  const currentTools = sessionPinnedTools.get(sessionId) ?? [];
  if (!currentTools.includes(tool)) {
    sessionPinnedTools.set(sessionId, [...currentTools, tool]);
    renderPinnedToolsForSession(sessionId);
  }
}

function syncAppServerControlQuickSettingsControls(): void {
  const sessionId = $activeSessionId.get();
  const startupState = sessionId ? getAppServerControlStartupState(sessionId) : 'loading';
  const appServerActive = Boolean(sessionId && isAppServerControlActiveSession(sessionId));
  if (appServerActive && startupState === 'failed') {
    setAppServerControlQuickSettingsSheetOpen(false);
    return;
  }
  const controlsLocked =
    appServerActive &&
    startupState !== 'ready' &&
    !canUseOptimisticAppServerControlSurface(sessionId, startupState);
  if (controlsLocked) {
    setAppServerControlQuickSettingsSheetOpen(false);
  }
  syncAppServerControlQuickSettingsControlsSupport({
    appServerControlQuickSettingsRow,
    appServerControlQuickSettingsActions,
    appServerControlModelSelect,
    appServerControlEffortSelect,
    appServerControlFastToggle,
    appServerControlPlanSelect,
    appServerControlPermissionSelect,
    appServerControlSettingsSummaryBtn,
    dockedBar,
    controlsLocked,
    getVisibilityState: getSmartInputVisibilityState,
    setAppServerControlQuickSettingsSheetOpen,
  });
}

function queueFooterReserveSync(): void {
  queueFooterReserveSyncSupport({
    footerResizeQueued,
    setFooterResizeQueued,
    updateFooterReservedHeight: () => {
      updateFooterReservedHeight();
    },
  });
}

function updateFooterReservedHeight(): void {
  updateFooterReservedHeightSupport({
    footerDock,
    activeTextarea,
    composerExpanded: isComposerExpanded($activeSessionId.get()),
    lastReservedFooterHeightPx,
    setLastReservedFooterHeightPx,
  });
}

/** Explicit user action; modifier keys alone must never start a microphone. */
export function toggleSmartInputVoiceRecording(): void {
  if (isRecording) {
    endRecording();
    return;
  }
  if (getAdaptiveFooterLayoutState().showInput && canUseSmartInputVoiceSupport()) beginRecording();
}
export function canToggleSmartInputVoiceRecording(): boolean {
  return (
    isRecording || (getAdaptiveFooterLayoutState().showInput && canUseSmartInputVoiceSupport())
  );
}
