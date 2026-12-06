import { $activeSessionId, $sessionList } from '../../stores';
import type { Session } from '../../types';
import { t } from '../i18n';

const STORAGE_KEY = 'tlbx:sidebar-background-sessions-collapsed';

interface BackgroundSessionView extends Session {
  isBackground?: boolean;
  backgroundTask?: string | null;
  backgroundState?: string | null;
  backgroundSummary?: string | null;
  backgroundQuestion?: string | null;
}

let selectSessionCallback: ((sessionId: string) => void) | null = null;

function getBackgroundSessions(): BackgroundSessionView[] {
  return ($sessionList.get() as BackgroundSessionView[]).filter(
    (session) => session.isBackground === true,
  );
}

function createJumpToParentButton(parentSessionId: string): HTMLButtonElement {
  const btn = document.createElement('button');
  btn.type = 'button';
  btn.className = 'background-session-parent-btn';
  const label = t('sidebar.jumpToParent');
  btn.title = label;
  btn.setAttribute('aria-label', label);
  btn.textContent = '↗';
  btn.addEventListener('click', (event) => {
    event.preventDefault();
    event.stopPropagation();
    selectSessionCallback?.(parentSessionId);
  });
  return btn;
}

function resolveBackgroundSessionLabels(
  session: BackgroundSessionView,
  state: string,
): { titleText: string; detailText: string | undefined } {
  const titleText =
    session.backgroundTask?.trim() ||
    session.topic?.trim() ||
    session.name?.trim() ||
    session.id.slice(0, 8);
  const detailText =
    state === 'needs_input'
      ? session.backgroundQuestion?.trim() || session.backgroundSummary?.trim()
      : session.backgroundSummary?.trim();
  return { titleText, detailText };
}

function createBackgroundSessionRow(
  session: BackgroundSessionView,
  activeSessionId: string | null,
): HTMLDivElement {
  const row = document.createElement('div');
  row.className = 'background-session-row';
  const state = session.backgroundState || 'running';
  row.dataset.state = state;
  row.dataset.sessionId = session.id;
  if (session.id === activeSessionId) {
    row.classList.add('active');
  }

  const mainBtn = document.createElement('button');
  mainBtn.type = 'button';
  mainBtn.className = 'background-session-main';
  mainBtn.addEventListener('click', () => {
    selectSessionCallback?.(session.id);
  });

  const dot = document.createElement('span');
  dot.className = 'background-session-dot';
  dot.dataset.state = state;
  mainBtn.appendChild(dot);

  const textWrap = document.createElement('span');
  textWrap.className = 'background-session-text';

  const { titleText, detailText } = resolveBackgroundSessionLabels(session, state);
  const title = document.createElement('span');
  title.className = 'background-session-title';
  title.textContent = titleText;
  textWrap.appendChild(title);

  if (detailText) {
    const detail = document.createElement('span');
    detail.className = 'background-session-detail';
    detail.textContent = detailText;
    textWrap.appendChild(detail);
  }

  mainBtn.appendChild(textWrap);
  row.appendChild(mainBtn);

  if (session.parentSessionId) {
    row.appendChild(createJumpToParentButton(session.parentSessionId));
  }

  return row;
}

export function renderBackgroundSessionsSection(): void {
  const section = document.getElementById('background-sessions-section');
  const content = document.getElementById('background-sessions-content');
  const badge = document.getElementById('background-sessions-badge');
  if (!section || !content || !badge) return;

  const sessions = getBackgroundSessions();
  if (sessions.length === 0) {
    section.classList.add('hidden');
    content.replaceChildren();
    badge.textContent = '0';
    return;
  }

  section.classList.remove('hidden');
  badge.textContent = String(sessions.length);
  const hasNeedsInput = sessions.some((session) => session.backgroundState === 'needs_input');
  badge.classList.toggle('needs-input', hasNeedsInput);

  const activeSessionId = $activeSessionId.get();
  content.replaceChildren(
    ...sessions.map((session) => createBackgroundSessionRow(session, activeSessionId)),
  );
}

export function initBackgroundSessionsSection(onSelectSession: (sessionId: string) => void): void {
  selectSessionCallback = onSelectSession;
  const section = document.getElementById('background-sessions-section');
  const toggleBtn = document.getElementById('btn-toggle-background-sessions');
  if (section && toggleBtn) {
    try {
      if (localStorage.getItem(STORAGE_KEY) === 'true') {
        section.classList.add('collapsed');
      }
    } catch {
      // Ignore storage access failures.
    }
    toggleBtn.addEventListener('click', () => {
      const collapsed = section.classList.toggle('collapsed');
      try {
        localStorage.setItem(STORAGE_KEY, String(collapsed));
      } catch {
        // Ignore storage access failures.
      }
    });
  }

  $sessionList.subscribe(() => {
    renderBackgroundSessionsSection();
  });
  $activeSessionId.subscribe(() => {
    renderBackgroundSessionsSection();
  });
  renderBackgroundSessionsSection();
}
