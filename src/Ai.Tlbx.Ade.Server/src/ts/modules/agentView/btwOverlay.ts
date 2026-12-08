import type { AgentSideQuestionResponse } from '../../api/types';

export interface BtwState {
  question: string;
  loading: boolean;
  response?: AgentSideQuestionResponse;
  error?: string;
}

const stateBySession = new Map<string, BtwState>();
const cardBySession = new Map<string, HTMLElement>();

function getHostElement(sessionId: string): HTMLElement | null {
  const tile = document.querySelector<HTMLElement>(
    `.agent-view-panel[data-session-id="${CSS.escape(sessionId)}"]`,
  );
  if (tile) return tile;
  return document.getElementById('adaptive-footer-dock');
}

export function showBtwLoading(sessionId: string, question: string): void {
  stateBySession.set(sessionId, { question, loading: true });
  renderBtwCard(sessionId);
}

export function showBtwAnswer(
  sessionId: string,
  question: string,
  response: AgentSideQuestionResponse,
): void {
  stateBySession.set(sessionId, { question, loading: false, response });
  renderBtwCard(sessionId);
}

export function showBtwError(sessionId: string, question: string, error: string): void {
  stateBySession.set(sessionId, { question, loading: false, error });
  renderBtwCard(sessionId);
}

export function dismissBtwCard(sessionId: string): void {
  stateBySession.delete(sessionId);
  const existing = cardBySession.get(sessionId);
  if (existing) {
    existing.remove();
    cardBySession.delete(sessionId);
  }
}

export function syncBtwCardVisibility(activeSessionId: string | null): void {
  for (const [sid, card] of cardBySession) {
    if (card.parentElement?.id === 'adaptive-footer-dock') {
      card.hidden = sid !== activeSessionId;
    }
  }
}

function renderBtwCard(sessionId: string): void {
  const state = stateBySession.get(sessionId);
  if (!state) {
    dismissBtwCard(sessionId);
    return;
  }

  let card = cardBySession.get(sessionId);
  const host = getHostElement(sessionId);
  if (!host) return;

  if (!card) {
    card = document.createElement('aside');
    card.className = 'agent-btw-card';
    card.setAttribute('role', 'region');
    card.setAttribute('aria-label', 'Side question');
    cardBySession.set(sessionId, card);
  }

  if (card.parentElement !== host) {
    if (host.id === 'adaptive-footer-dock') {
      host.prepend(card);
    } else {
      host.append(card);
    }
  }
  card.hidden = false;
  card.replaceChildren();

  const header = document.createElement('div');
  header.className = 'agent-btw-header';

  const badge = document.createElement('span');
  badge.className = 'agent-btw-badge';
  badge.textContent = '/btw';

  const questionEl = document.createElement('span');
  questionEl.className = 'agent-btw-question';
  questionEl.textContent = state.question;
  questionEl.title = state.question;

  const actions = document.createElement('div');
  actions.className = 'agent-btw-actions';

  if (state.response?.answer) {
    const copyBtn = document.createElement('button');
    copyBtn.type = 'button';
    copyBtn.className = 'agent-btw-btn';
    copyBtn.textContent = 'Copy';
    copyBtn.addEventListener('click', () => {
      void navigator.clipboard.writeText(state.response?.answer ?? '');
      copyBtn.textContent = 'Copied';
      window.setTimeout(() => {
        copyBtn.textContent = 'Copy';
      }, 1400);
    });
    actions.append(copyBtn);
  }

  const closeBtn = document.createElement('button');
  closeBtn.type = 'button';
  closeBtn.className = 'agent-btw-close';
  closeBtn.setAttribute('aria-label', 'Dismiss');
  closeBtn.textContent = '×';
  closeBtn.addEventListener('click', () => {
    dismissBtwCard(sessionId);
  });
  actions.append(closeBtn);

  header.append(badge, questionEl, actions);
  card.append(header);

  const body = document.createElement('div');
  body.className = 'agent-btw-body';
  if (state.loading) {
    body.classList.add('is-loading');
    body.textContent = 'Answering side question (session context untouched)…';
  } else if (state.error) {
    body.classList.add('is-error');
    body.textContent = state.error;
  } else if (state.response) {
    body.textContent = state.response.answer || '(No answer returned)';
  }
  card.append(body);

  if (state.response) {
    const meta = document.createElement('div');
    meta.className = 'agent-btw-meta';
    const seconds = (state.response.durationMs / 1000).toFixed(1);
    const parts = [state.response.model, `${seconds}s`, 'Ephemeral · not added to history'];
    meta.textContent = parts.filter(Boolean).join(' · ');
    card.append(meta);
  }
}
