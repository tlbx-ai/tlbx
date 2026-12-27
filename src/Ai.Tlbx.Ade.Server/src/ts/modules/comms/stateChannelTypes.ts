import type {
  BrowserSessionStatus,
  LayoutNode,
  ManagerBarQueueEntry,
  Session,
  TerminalSizeControlStatus,
  UpdateInfo,
} from '../../types';
import type { ComputerUseWsMessage } from '../sidebar/computerUse';
import type { ElevatedWsMessage } from '../smartInput/elevatedBar';
import type { PromptDraftWsMessage } from '../smartInput/draftSync';
import type { TerminalNotificationSignal } from '../terminal/terminalNotifications';

export interface TmuxDockMessage {
  type: 'tmux-dock';
  newSessionId: string;
  relativeToSessionId: string;
  position: string;
}

export interface TmuxFocusMessage {
  type: 'tmux-focus';
  sessionId: string;
}

export interface TmuxSwapMessage {
  type: 'tmux-swap';
  sessionIdA: string;
  sessionIdB: string;
}

export interface MainBrowserStatusMessage {
  type: 'main-browser-status';
  revision?: number;
  isMain: boolean;
  showButton: boolean;
  browsers?: BrowserSessionStatus[];
}

export interface BrowserUiMessage {
  type: 'browser-ui';
  command: string;
  width?: number;
  height?: number;
  url?: string;
  sessionId?: string;
  previewName?: string;
  activateSession?: boolean;
  deviceAction?: string;
  deviceProfile?: string;
  requestId?: string;
  targetRevision?: number;
  deltaY?: number;
  steps?: number;
}

export interface LayoutStateMessage {
  revision?: number;
  root: LayoutNode | null;
  focusedSessionId: string | null;
}

export interface StateUpdateMessage {
  type?: undefined;
  peerRevision?: number | null;
  sessions?: { sessions: Session[] } | null;
  update?: UpdateInfo | null;
  layout?: LayoutStateMessage | null;
  managerBarQueue?: ManagerBarQueueEntry[];
  terminalSizeControls?: TerminalSizeControlStatus[];
}

export interface CommandResponseMessage {
  type: 'response';
  id: string;
  success: boolean;
  data?: unknown;
  error?: string;
}

export interface TerminalNotificationMessage extends TerminalNotificationSignal {
  type: 'terminal-notification';
  sessionId: string;
}

export interface TerminalTextActivityMessage {
  type: 'terminal-text-activity';
  sessionId: string;
  lastTextOutputAt: string | null;
  textActivityAgeMs: number | null;
}

export type DirectStateMessage =
  | BrowserUiMessage
  | TerminalNotificationMessage
  | TerminalTextActivityMessage
  | PromptDraftWsMessage
  | ComputerUseWsMessage
  | ElevatedWsMessage;

export type StateWsMessage =
  | TmuxDockMessage
  | TmuxFocusMessage
  | TmuxSwapMessage
  | MainBrowserStatusMessage
  | DirectStateMessage
  | StateUpdateMessage
  | CommandResponseMessage;
