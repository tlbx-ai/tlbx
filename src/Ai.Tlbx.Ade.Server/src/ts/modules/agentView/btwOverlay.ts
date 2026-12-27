import { askAgentSideQuestion } from '../../api/client';
import type { AgentSideQuestionResponse } from '../../api/types';
import { renderMarkdownFragment } from '../../utils/markdown';

interface BtwTurn {
  id: number;
  question: string;
  loading: boolean;
  response?: AgentSideQuestionResponse;
  error?: string;
}

interface BtwPosition {
  left: number;
  top: number;
}

interface BtwSessionState {
  open: boolean;
  minimized: boolean;
  turns: BtwTurn[];
  draft: string;
  position: BtwPosition | null;
}

interface BtwDomRefs {
  root: HTMLElement;
  header: HTMLElement;
  countEl: HTMLSpanElement;
  clearBtn: HTMLButtonElement;
  minimizeBtn: HTMLButtonElement;
  messages: HTMLDivElement;
  form: HTMLFormElement;
  input: HTMLTextAreaElement;
  sendBtn: HTMLButtonElement;
}

const VIEWPORT_MARGIN = 8;
const stateBySession = new Map<string, BtwSessionState>();
const domBySession = new Map<string, BtwDomRefs>();
let nextTurnId = 1;
let resizeBound = false;

function getOrCreateState(sessionId: string): BtwSessionState {
  let state = stateBySession.get(sessionId);
  if (!state) {
    state = { open: true, minimized: false, turns: [], draft: '', position: null };
    stateBySession.set(sessionId, state);
  }
  return state;
}

function isAnyTurnLoading(state: BtwSessionState): boolean {
  return state.turns.some((turn) => turn.loading);
}

function clampPosition(left: number, top: number, el: HTMLElement): BtwPosition {
  const rect = el.getBoundingClientRect();
  const width = rect.width || 400;
  const height = rect.height || 180;
  const maxLeft = Math.max(VIEWPORT_MARGIN, window.innerWidth - width - VIEWPORT_MARGIN);
  const maxTop = Math.max(VIEWPORT_MARGIN, window.innerHeight - height - VIEWPORT_MARGIN);
  return {
    left: Math.min(Math.max(VIEWPORT_MARGIN, left), maxLeft),
    top: Math.min(Math.max(VIEWPORT_MARGIN, top), maxTop),
  };
}

function applyPosition(root: HTMLElement, position: BtwPosition | null): void {
  if (!position) {
    root.style.left = '';
    root.style.top = '';
    root.style.right = '24px';
    root.style.bottom = '112px';
    return;
  }
  const clamped = clampPosition(position.left, position.top, root);
  root.style.right = 'auto';
  root.style.bottom = 'auto';
  root.style.left = `${Math.round(clamped.left)}px`;
  root.style.top = `${Math.round(clamped.top)}px`;
}

function ensureResizeListener(): void {
  if (resizeBound || typeof window === 'undefined') return;
  resizeBound = true;
  window.addEventListener('resize', () => {
    for (const [sid, refs] of domBySession) {
      const state = stateBySession.get(sid);
      if (state?.position && !refs.root.hidden) {
        state.position = clampPosition(state.position.left, state.position.top, refs.root);
        applyPosition(refs.root, state.position);
      }
    }
  });
}

function bindDrag(header: HTMLElement, root: HTMLElement, sessionId: string): void {
  let dragStart: { pointerId: number; offsetX: number; offsetY: number } | null = null;

  header.addEventListener('pointerdown', (event: PointerEvent) => {
    if (dragStart || event.button !== 0) return;
    if (event.target instanceof Element && event.target.closest('button')) return;
    const rect = root.getBoundingClientRect();
    dragStart = {
      pointerId: event.pointerId,
      offsetX: event.clientX - rect.left,
      offsetY: event.clientY - rect.top,
    };
    root.classList.add('is-dragging');
    header.setPointerCapture(event.pointerId);
    event.preventDefault();
  });

  header.addEventListener('pointermove', (event: PointerEvent) => {
    if (!dragStart || event.pointerId !== dragStart.pointerId) return;
    const state = getOrCreateState(sessionId);
    const next = clampPosition(
      event.clientX - dragStart.offsetX,
      event.clientY - dragStart.offsetY,
      root,
    );
    state.position = next;
    applyPosition(root, next);
  });

  const endDrag = (event: PointerEvent): void => {
    if (!dragStart || event.pointerId !== dragStart.pointerId) return;
    dragStart = null;
    root.classList.remove('is-dragging');
    if (header.hasPointerCapture(event.pointerId)) {
      header.releasePointerCapture(event.pointerId);
    }
  };
  header.addEventListener('pointerup', endDrag);
  header.addEventListener('pointercancel', endDrag);
  header.addEventListener('lostpointercapture', endDrag);
}

function buildFollowUpPrompt(turns: readonly BtwTurn[], question: string): string {
  const completed = turns.filter((turn) => !turn.loading && turn.response?.answer);
  if (completed.length === 0) return question;
  const history = completed
    .slice(-6)
    .map((turn) => `Q: ${turn.question}\nA: ${turn.response?.answer ?? ''}`)
    .join('\n\n');
  return `Previous /btw side-chat:\n${history}\n\nFollow-up question: ${question}`;
}

function autoResizeInput(input: HTMLTextAreaElement): void {
  input.style.height = 'auto';
  input.style.height = `${Math.min(input.scrollHeight, 108)}px`;
}

function createIconButton(className: string, label: string, svg: string): HTMLButtonElement {
  const btn = document.createElement('button');
  btn.type = 'button';
  btn.className = className;
  btn.title = label;
  btn.setAttribute('aria-label', label);
  btn.innerHTML = svg;
  return btn;
}

function ensureDom(sessionId: string): BtwDomRefs {
  const existing = domBySession.get(sessionId);
  if (existing) return existing;

  ensureResizeListener();
  const root = document.createElement('aside');
  root.className = 'agent-btw-float';
  root.setAttribute('role', 'dialog');
  root.setAttribute('aria-label', '/btw Side Chat');

  const header = document.createElement('div');
  header.className = 'agent-btw-header';

  const grip = document.createElement('span');
  grip.className = 'agent-btw-grip';
  grip.setAttribute('aria-hidden', 'true');
  grip.innerHTML =
    '<svg width="10" height="14" viewBox="0 0 10 14" fill="currentColor"><circle cx="2.5" cy="2.5" r="1.1"/><circle cx="7.5" cy="2.5" r="1.1"/><circle cx="2.5" cy="7" r="1.1"/><circle cx="7.5" cy="7" r="1.1"/><circle cx="2.5" cy="11.5" r="1.1"/><circle cx="7.5" cy="11.5" r="1.1"/></svg>';

  const badge = document.createElement('span');
  badge.className = 'agent-btw-badge';
  badge.textContent = '/btw';

  const title = document.createElement('span');
  title.className = 'agent-btw-title';
  title.textContent = 'Side Chat';

  const countEl = document.createElement('span');
  countEl.className = 'agent-btw-count';

  const actions = document.createElement('div');
  actions.className = 'agent-btw-actions';

  const clearBtn = createIconButton(
    'agent-btw-icon-btn',
    'Clear side chat',
    '<svg width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d="M2.5 4h11M6 4V2.5h4V4M4.5 4v9a1 1 0 0 0 1 1h5a1 1 0 0 0 1-1V4"/></svg>',
  );
  clearBtn.addEventListener('click', () => {
    const state = getOrCreateState(sessionId);
    state.turns = [];
    renderBtwPanel(sessionId);
    refs.input.focus();
  });

  const minimizeBtn = createIconButton(
    'agent-btw-icon-btn',
    'Minimize',
    '<svg width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><path d="M3.5 8.5h9"/></svg>',
  );
  minimizeBtn.addEventListener('click', () => {
    const state = getOrCreateState(sessionId);
    state.minimized = !state.minimized;
    renderBtwPanel(sessionId);
    if (!state.minimized) refs.input.focus();
  });

  const closeBtn = createIconButton(
    'agent-btw-icon-btn',
    'Close',
    '<svg width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><path d="M4 4l8 8M12 4l-8 8"/></svg>',
  );
  closeBtn.addEventListener('click', () => {
    dismissBtwCard(sessionId);
  });

  actions.append(clearBtn, minimizeBtn, closeBtn);
  header.append(grip, badge, title, countEl, actions);
  bindDrag(header, root, sessionId);

  const messages = document.createElement('div');
  messages.className = 'agent-btw-messages';

  const form = document.createElement('form');
  form.className = 'agent-btw-composer';

  const input = document.createElement('textarea');
  input.className = 'agent-btw-input';
  input.rows = 1;
  input.placeholder = 'Ask a side question…';
  input.setAttribute('aria-label', 'Side question');

  const sendBtn = createIconButton(
    'agent-btw-send-btn',
    'Send side question',
    '<svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M8 12.5V3.5M4 7.5L8 3.5l4 4"/></svg>',
  );
  sendBtn.type = 'submit';

  const submitCurrent = (): void => {
    const question = input.value.trim();
    if (!question) return;
    const state = getOrCreateState(sessionId);
    if (isAnyTurnLoading(state)) return;
    input.value = '';
    state.draft = '';
    autoResizeInput(input);
    void submitBtwQuestion(sessionId, question);
  };

  input.addEventListener('input', () => {
    const state = getOrCreateState(sessionId);
    state.draft = input.value;
    autoResizeInput(input);
    sendBtn.disabled = !input.value.trim() || isAnyTurnLoading(state);
  });

  input.addEventListener('keydown', (event: KeyboardEvent) => {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      submitCurrent();
    } else if (event.key === 'Escape') {
      event.preventDefault();
      const state = getOrCreateState(sessionId);
      state.minimized = true;
      renderBtwPanel(sessionId);
    }
  });

  form.addEventListener('submit', (event: SubmitEvent) => {
    event.preventDefault();
    submitCurrent();
  });

  form.append(input, sendBtn);
  root.append(header, messages, form);
  document.body.append(root);

  const refs: BtwDomRefs = {
    root,
    header,
    countEl,
    clearBtn,
    minimizeBtn,
    messages,
    form,
    input,
    sendBtn,
  };
  domBySession.set(sessionId, refs);
  return refs;
}

function createTurnElement(turn: BtwTurn): HTMLElement {
  const item = document.createElement('div');
  item.className = 'agent-btw-turn';

  const qEl = document.createElement('div');
  qEl.className = 'agent-btw-turn-q';
  qEl.textContent = turn.question;
  item.append(qEl);

  const aEl = document.createElement('div');
  aEl.className = 'agent-btw-turn-a';
  if (turn.loading) {
    aEl.classList.add('is-loading');
    const spinner = document.createElement('span');
    spinner.className = 'agent-btw-spinner';
    const label = document.createElement('span');
    label.textContent = 'Answering (session context untouched)…';
    aEl.append(spinner, label);
  } else if (turn.error) {
    aEl.classList.add('is-error');
    aEl.textContent = turn.error;
  } else if (turn.response) {
    const md = document.createElement('div');
    md.className = 'agent-btw-markdown';
    md.innerHTML = renderMarkdownFragment(turn.response.answer || '(No answer returned)', {
      paginateTables: false,
    });
    aEl.append(md);

    const footer = document.createElement('div');
    footer.className = 'agent-btw-turn-meta';
    const seconds = (turn.response.durationMs / 1000).toFixed(1);
    const info = document.createElement('span');
    info.textContent = [turn.response.model, `${seconds}s`].filter(Boolean).join(' · ');

    const copyBtn = document.createElement('button');
    copyBtn.type = 'button';
    copyBtn.className = 'agent-btw-copy-btn';
    copyBtn.textContent = 'Copy';
    copyBtn.addEventListener('click', () => {
      void navigator.clipboard.writeText(turn.response?.answer ?? '');
      copyBtn.textContent = 'Copied';
      window.setTimeout(() => {
        copyBtn.textContent = 'Copy';
      }, 1400);
    });
    footer.append(info, copyBtn);
    aEl.append(footer);
  }
  item.append(aEl);
  return item;
}

function renderBtwPanel(sessionId: string): void {
  const state = stateBySession.get(sessionId);
  if (!state || !state.open) {
    dismissBtwCard(sessionId);
    return;
  }

  const refs = ensureDom(sessionId);
  refs.root.hidden = false;
  refs.root.classList.toggle('is-minimized', state.minimized);
  applyPosition(refs.root, state.position);

  const count = state.turns.length;
  refs.countEl.textContent = count > 0 ? `${count}` : '';
  refs.countEl.hidden = count === 0;
  refs.clearBtn.hidden = count === 0 || state.minimized;
  refs.minimizeBtn.title = state.minimized ? 'Expand' : 'Minimize';
  refs.minimizeBtn.setAttribute('aria-label', state.minimized ? 'Expand' : 'Minimize');
  refs.minimizeBtn.innerHTML = state.minimized
    ? '<svg width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="3" width="10" height="10" rx="1.5"/></svg>'
    : '<svg width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><path d="M3.5 8.5h9"/></svg>';

  refs.messages.hidden = state.minimized;
  refs.form.hidden = state.minimized;

  if (!state.minimized) {
    refs.messages.replaceChildren();
    if (count === 0) {
      const empty = document.createElement('div');
      empty.className = 'agent-btw-empty';
      empty.textContent = 'Ephemeral side chat using session context · never added to history.';
      refs.messages.append(empty);
    } else {
      for (const turn of state.turns) {
        refs.messages.append(createTurnElement(turn));
      }
      refs.messages.scrollTop = refs.messages.scrollHeight;
    }

    if (refs.input.value !== state.draft) {
      refs.input.value = state.draft;
      autoResizeInput(refs.input);
    }
    const busy = isAnyTurnLoading(state);
    refs.input.disabled = busy;
    refs.sendBtn.disabled = busy || !refs.input.value.trim();
  }
}

export async function submitBtwQuestion(sessionId: string, question: string): Promise<void> {
  const trimmed = question.trim();
  if (!trimmed) return;
  const state = getOrCreateState(sessionId);
  state.open = true;
  state.minimized = false;

  if (isAnyTurnLoading(state)) {
    state.draft = trimmed;
    renderBtwPanel(sessionId);
    return;
  }
  const promptPayload = buildFollowUpPrompt(state.turns, trimmed);
  const turn: BtwTurn = { id: nextTurnId++, question: trimmed, loading: true };
  state.turns.push(turn);
  renderBtwPanel(sessionId);

  try {
    const response = await askAgentSideQuestion(sessionId, promptPayload);
    turn.loading = false;
    turn.response = response;
  } catch (error) {
    turn.loading = false;
    turn.error = error instanceof Error ? error.message : String(error);
  }

  if (stateBySession.get(sessionId) === state && state.turns.includes(turn)) {
    renderBtwPanel(sessionId);
    domBySession.get(sessionId)?.input.focus();
  }
}

export function openBtwSideChat(sessionId: string, initialQuestion?: string): void {
  const state = getOrCreateState(sessionId);
  state.open = true;
  state.minimized = false;
  renderBtwPanel(sessionId);
  const trimmed = initialQuestion?.trim() ?? '';
  if (trimmed) {
    void submitBtwQuestion(sessionId, trimmed);
  } else {
    domBySession.get(sessionId)?.input.focus();
  }
}

export function showBtwLoading(sessionId: string, question: string): void {
  const state = getOrCreateState(sessionId);
  state.open = true;
  state.minimized = false;
  if (isAnyTurnLoading(state)) return;
  state.turns.push({ id: nextTurnId++, question, loading: true });
  renderBtwPanel(sessionId);
}

export function showBtwAnswer(
  sessionId: string,
  question: string,
  response: AgentSideQuestionResponse,
): void {
  const pending = stateBySession
    .get(sessionId)
    ?.turns.find((turn) => turn.loading && turn.question === question);
  if (!pending) return;
  pending.loading = false;
  pending.response = response;
  renderBtwPanel(sessionId);
}

export function showBtwError(sessionId: string, question: string, error: string): void {
  const pending = stateBySession
    .get(sessionId)
    ?.turns.find((turn) => turn.loading && turn.question === question);
  if (!pending) return;
  pending.loading = false;
  pending.error = error;
  renderBtwPanel(sessionId);
}

export function dismissBtwCard(sessionId: string): void {
  stateBySession.delete(sessionId);
  const existing = domBySession.get(sessionId);
  if (existing) {
    existing.root.remove();
    domBySession.delete(sessionId);
  }
}

export function syncBtwCardVisibility(activeSessionId: string | null): void {
  for (const [sid, refs] of domBySession) {
    const state = stateBySession.get(sid);
    refs.root.hidden = !state?.open || sid !== activeSessionId;
  }
}
