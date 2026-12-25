import { $activeSessionId, $currentSettings, getSession } from '../stores';
import { showConfirm } from '../utils/dialog';
import { reconcileKeyedChildren } from '../utils/domReconcile';
import { getCookie, setCookie } from '../utils/cookies';
import { requireNativeProviderConsent } from './appServerControl/nativeAiConsent';
import { t } from './i18n';
import { registerBackButtonLayer } from './navigation/backButtonGuard';
import { closeSidebar } from './sidebar/collapse';
import { autoResizeAllTerminalsImmediate } from './terminal/scaling';

function required<T>(node: T | null): T {
  if (node === null) throw new Error('Missing Bench element');
  return node;
}

interface Item {
  id: string;
  text: string;
  topic: string;
  pinned: boolean;
  done: boolean;
  revision: number;
  detail?: string | null;
  hasDetail: boolean;
  sessionId?: string | null;
  files: { id: string; name: string; size: number }[];
}

async function request<T>(action: string, body: object): Promise<T> {
  const response = await fetch('/api/bench/' + action, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
  const text = await response.text();
  if (!response.ok) throw new Error(text || response.statusText);
  return (text ? JSON.parse(text) : null) as T;
}

function el<K extends keyof HTMLElementTagNameMap>(
  tag: K,
  parent: HTMLElement,
  cls = '',
): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  node.className = cls;
  parent.append(node);
  return node;
}

function btn(parent: HTMLElement, label: string, cls = ''): HTMLButtonElement {
  const b = el('button', parent, cls);
  b.type = 'button';
  b.textContent = t(label);
  return b;
}

function base64(file: File): Promise<string> {
  return new Promise((resolve, reject) => {
    if (file.size > 10 * 1024 * 1024) {
      reject(new Error(t('smartInput.attachmentUploadFailed') + ' · max. 10 MiB'));
      return;
    }
    const reader = new FileReader();
    reader.onload = () => {
      resolve((typeof reader.result === 'string' ? reader.result : '').split(',')[1] ?? '');
    };
    reader.onerror = () => {
      reject(new Error(reader.error?.message ?? t('smartInput.attachmentUploadFailed')));
    };
    reader.readAsDataURL(file);
  });
}

function initResize(panel: HTMLElement, grip: HTMLElement): void {
  function resize(width: number): void {
    const size = Math.round(Math.max(260, Math.min(width, window.innerWidth * 0.6)));
    panel.style.setProperty('--bench-width', String(size) + 'px');
    grip.setAttribute('aria-valuenow', String(size));
  }
  const remember = (): void => {
    setCookie('mm-bench-width', String(panel.offsetWidth));
    requestAnimationFrame(autoResizeAllTerminalsImmediate);
  };
  resize(
    Number(getCookie('mm-bench-width')) || Math.min(440, Math.max(340, window.innerWidth * 0.35)),
  );
  grip.onpointerdown = (e) => {
    grip.setPointerCapture(e.pointerId);
    e.preventDefault();
  };
  grip.onpointermove = (e) => {
    if (grip.hasPointerCapture(e.pointerId)) resize(e.clientX - panel.getBoundingClientRect().left);
  };
  grip.onlostpointercapture = remember;
  grip.onkeydown = (e) => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    e.preventDefault();
    resize(panel.offsetWidth + (e.key === 'ArrowLeft' ? -20 : 20));
    remember();
  };
}

async function edit(
  row: HTMLElement,
  id: string,
  refresh: () => Promise<void>,
  error: HTMLElement,
  report: (reason: unknown) => void,
): Promise<void> {
  const editor = el('div', row, 'bench-editor');
  editor.textContent = '…';
  try {
    const item = (await request<{ items: Item[] }>('read', { id })).items[0];
    if (!item || !editor.isConnected) {
      editor.remove();
      return;
    }
    editor.textContent = '';
    const detail = el('textarea', editor);
    detail.placeholder = t('fileBrowser.details');
    detail.rows = 1;
    detail.value = item.detail ?? '';
    const files = el('div', editor);
    const actions = el('div', editor, 'bench-row');
    const change = btn(actions, 'actionGraphs.edit');
    function readOnly(locked: boolean): void {
      detail.readOnly = locked;
      change.hidden = !locked;
    }
    readOnly(Boolean(item.detail));
    change.onclick = () => {
      readOnly(false);
      detail.focus();
    };
    detail.onblur = () => {
      readOnly(Boolean(detail.value));
    };
    const attach = btn(actions, 'bench.attach');
    const input = el('input', editor);
    input.type = 'file';
    input.hidden = true;
    const remove = btn(actions, 'actionGraphs.deleteNode', 'bench-delete');

    // Serialize blur and attachment changes against the last committed revision.
    let pending = Promise.resolve();
    function write(change: object): void {
      pending = pending
        .then(async () => {
          if (!item) return;
          error.textContent = '';
          const updated = await request<Item | null>('write', {
            id,
            revision: item.revision,
            ...change,
          });
          if (updated) {
            Object.assign(item, updated);
            renderFiles();
          } else editor.remove();
          void refresh();
        })
        .catch(report);
    }
    detail.onchange = () => {
      write({ detail: detail.value });
    };
    detail.onkeydown = (event) => {
      if (event.key === 'Escape') detail.value = item.detail ?? '';
      if (event.key === 'Escape' || (event.key === 'Enter' && (event.ctrlKey || event.metaKey))) {
        event.preventDefault();
        event.stopPropagation();
        detail.blur();
      }
    };
    function renderFiles(): void {
      if (!item) return;
      reconcileKeyedChildren(files, item.files, {
        key: (f) => f.id,
        create: () => {
          const line = document.createElement('div');
          line.className = 'bench-row';
          el('a', line);
          btn(line, '×').title = t('smartInput.removeAttachment');
          return line;
        },
        patch: (line, f) => {
          const link = required(line.querySelector('a'));
          link.href = '/api/bench/files/' + encodeURIComponent(id) + '/' + encodeURIComponent(f.id);
          link.download = f.name;
          link.textContent = f.name + ' · ' + String(Math.ceil(f.size / 1024)) + ' KiB';
          required(line.querySelector('button')).onclick = () => {
            void showConfirm(f.name, {
              title: t('smartInput.removeAttachment'),
              danger: true,
            }).then((ok) => {
              if (ok) write({ removeFileId: f.id });
            });
          };
        },
      });
    }
    renderFiles();
    attach.onclick = () => {
      input.click();
    };
    input.onchange = () => {
      const file = input.files?.[0];
      input.value = '';
      if (!file) return;
      void base64(file)
        .then((fileBase64) => {
          write({ fileName: file.name, fileBase64 });
        })
        .catch(report);
    };
    remove.onclick = () =>
      void showConfirm(item.text, { title: t('actionGraphs.deleteNode'), danger: true }).then(
        (ok) => {
          if (ok) write({ delete: true });
        },
      );
  } catch (e) {
    editor.remove();
    report(e);
  }
}

export function initBench(selectSession: (id: string) => void): () => void {
  const panel = required(document.getElementById('bench'));
  const toggle = required(document.getElementById('btn-bench'));
  const list = required(document.getElementById('bench-items'));
  const error = required(document.getElementById('bench-error'));
  const blank = required(document.getElementById('bench-blank'));
  const launch = required(document.getElementById('bench-start'));
  const cwd = document.getElementById('bench-directory') as HTMLInputElement;
  const prompt = document.getElementById('bench-instruction') as HTMLTextAreaElement;
  let scope: { id: string } | { topic: string } | null = null;
  let timer: number | undefined;
  let unregister: (() => void) | undefined;
  let generation = 0;
  let reading = false;
  const own = new Set<string>();
  let activeLine: HTMLTextAreaElement | null = null;
  let pendingWrites = 0;
  const page = required(document.getElementById('bench-page'));
  const savedNotice = required(document.getElementById('bench-saved'));
  let noticeTimeout: number | undefined;
  const pins = required(document.getElementById('bench-pins'));
  const incoming = required(document.getElementById('bench-incoming'));
  const draftJump = required(document.getElementById('bench-draft'));
  const interrupt = required(document.getElementById('bench-interrupt'));
  const jot = required(document.getElementById('bench-jot'));
  const folded = new Set<string>();
  let showCompleted = false;
  const arrivals = new Map<string, string>();
  let snapshot: Item[] | undefined;
  let previous: HTMLElement | null = null;
  let previousScroll = 0;

  function updateDraftJump(): void {
    const draft = Array.from(page.querySelectorAll<HTMLTextAreaElement>('.bench-inline')).find(
      (n) => {
        if (!n.value.trim()) return false;
        const bounds = n.getBoundingClientRect();
        return (
          bounds.bottom <= page.getBoundingClientRect().top + 32 ||
          bounds.top >= page.getBoundingClientRect().bottom
        );
      },
    );
    draftJump.hidden = !draft || !interrupt.hidden;
    if (draft) {
      draftJump.title = draft.value;
      draftJump.onclick = () => {
        const group = draft.closest('section');
        group?.querySelector<HTMLButtonElement>('.bench-fold[aria-expanded="false"]')?.click();
        draft.scrollIntoView({ block: 'center' });
        draft.focus({ preventScroll: true });
        draftJump.hidden = true;
      };
    }
  }
  page.addEventListener('scroll', updateDraftJump, { passive: true });
  page.addEventListener('focusin', updateDraftJump);
  new ResizeObserver(updateDraftJump).observe(page);
  page.addEventListener('input', updateDraftJump);
  function groupFor(key: string): HTMLElement | undefined {
    return Array.from(list.children).find(
      (node): node is HTMLElement =>
        node instanceof HTMLElement && node.dataset.reconcileKey === 'topic:' + key,
    );
  }

  function showArrivals(): void {
    incoming.hidden = arrivals.size === 0;
    incoming.textContent = '+' + String(arrivals.size);
    incoming.title = t('bench.incoming') + ' · ' + [...new Set(arrivals.values())].join(', ');
  }

  function reveal(id: string): void {
    const item = snapshot?.find((r) => r.id === id);
    if (!item) return;
    const key = item.topic.toLowerCase();
    folded.delete(key);
    for (const [other, topic] of arrivals) if (topic.toLowerCase() === key) arrivals.delete(other);
    render(snapshot ?? []);
    const row = groupFor(key)?.querySelector<HTMLElement>('[data-reconcile-key="' + id + '"]');
    row?.scrollIntoView({ block: 'center' });
    row?.querySelector<HTMLButtonElement>('.bench-text')?.focus({ preventScroll: true });
    updateDraftJump();
  }
  incoming.onclick = () => {
    const id = [...arrivals.keys()][0];
    if (id) reveal(id);
  };
  function resume(): void {
    interrupt.hidden = true;
    page.scrollTop = previousScroll;
    const target = previous?.isConnected ? previous : blank;
    target.focus({ preventScroll: true });
    if (target !== blank) target.scrollIntoView({ block: 'nearest' });
    previous = null;
    updateDraftJump();
  }
  function quickNote(): void {
    if (timer === undefined) open(true);
    if (interrupt.hidden) {
      previous = page.querySelector<HTMLElement>('textarea:focus') ?? activeLine;
      previousScroll = page.scrollTop;
      interrupt.hidden = false;
      if (previous?.isConnected) previous.scrollIntoView({ block: 'nearest' });
    }
    compose(jot);
  }
  required(document.getElementById('bench-quick')).onpointerdown = (e) => {
    e.preventDefault();
  };
  required(document.getElementById('bench-quick')).onclick = quickNote;
  required(document.getElementById('bench-resume')).onclick = resume;

  function trackArrivals(items: Item[]): void {
    const known = new Set(snapshot?.map((r) => r.id));
    const unseen = new Map<string, number>();
    const open = new Set<string>();
    for (const item of items) {
      if (item.done) continue;
      open.add(item.id);
      if (known.has(item.id) || own.has(item.id)) continue;
      const key = item.topic.toLowerCase();
      unseen.set(key, (unseen.get(key) ?? 0) + 1);
      if (snapshot) arrivals.set(item.id, item.topic);
    }
    for (const id of arrivals.keys()) if (!open.has(id)) arrivals.delete(id);
    for (const [key, count] of unseen) {
      if (count >= 8 && !groupFor(key)) folded.add(key);
    }
    own.clear();
  }

  function applySnapshot(items: Item[]): void {
    trackArrivals(items);
    const anchor = page.querySelector<HTMLElement>('textarea:focus') ?? activeLine;
    const y = anchor?.offsetHeight ? anchor.getBoundingClientRect().top : undefined;
    snapshot = items;
    render(items);
    placeWriter();
    if (y !== undefined && anchor?.isConnected && anchor.offsetHeight)
      page.scrollTop += anchor.getBoundingClientRect().top - y;
    updateDraftJump();
  }

  function placeWriter(): void {
    // Keep the live draft directly below the lines just saved, even when another topic arrives.
    const current = activeLine;
    if (current?.isConnected && current.dataset.topic !== undefined && interrupt.hidden) {
      const dest = groupFor(current.dataset.topic)?.querySelector<HTMLElement>('.bench-line');
      if (dest && !dest.hidden && current.parentElement !== dest && !dest.firstElementChild) {
        const focused = document.activeElement === current;
        const start = current.selectionStart;
        const end = current.selectionEnd;
        dest.append(current);
        if (focused) current.focus({ preventScroll: true });
        current.setSelectionRange(start, end);
      }
    }
  }

  const report = (reason: unknown): void => {
    error.textContent = reason instanceof Error ? reason.message : String(reason);
  };
  async function refresh(): Promise<void> {
    if (timer === undefined) return;
    const stamp = ++generation;
    reading = true;
    try {
      const { items } = await request<{ items: Item[] }>('read', {});
      if (stamp !== generation) return;
      applySnapshot(items);
    } catch (e) {
      if (stamp === generation) report(e);
    } finally {
      if (stamp === generation) reading = false;
    }
  }

  function open(visible: boolean): void {
    window.clearInterval(timer);
    timer = undefined;
    unregister?.();
    unregister = undefined;
    generation++;
    reading = false;
    toggle.setAttribute('aria-expanded', String(visible));
    panel.classList.toggle('hidden', !visible);
    if (visible) {
      closeSidebar();
      unregister = registerBackButtonLayer(() => {
        open(false);
      });
      timer = window.setInterval(() => {
        if (!document.hidden && !reading) void refresh();
      }, 5000);
      void refresh();
      (activeLine?.isConnected ? activeLine : blank).focus({ preventScroll: true });
    }
    requestAnimationFrame(autoResizeAllTerminalsImmediate);
  }

  function visit(id: string): void {
    if (window.matchMedia('(max-width: 768px)').matches) open(false);
    selectSession(id);
  }

  function start(target: NonNullable<typeof scope>, title: string): void {
    if (launch.inert) return;
    prompt.value = '';
    scope = target;
    launch.hidden = false;
    const heading = required(launch.querySelector('strong'));
    heading.title = title;
    heading.textContent = 'Codex · ' + title;
    cwd.value ||=
      $currentSettings.get()?.defaultWorkingDirectory.trim() ||
      getSession($activeSessionId.get() ?? '')?.currentDirectory ||
      '';
    error.textContent = '';
    (cwd.value ? prompt : cwd).focus();
    updateDraftJump();
  }

  function cancelLaunch(): void {
    prompt.value = '';
    scope = null;
    launch.hidden = true;
    updateDraftJump();
  }
  required(launch.querySelector('button')).onclick = cancelLaunch;
  launch.onkeydown = (e) => {
    if (e.isComposing) return;
    if (e.key === 'Escape') {
      e.stopPropagation();
      cancelLaunch();
    } else if (e.key === 'Enter' && !e.shiftKey && e.target === prompt) {
      e.preventDefault();
      if (cwd.value.trim()) send();
      else cwd.focus();
    }
  };
  required(document.getElementById('bench-send')).onclick = send;
  function send(): void {
    if (!scope || launch.inert || !prompt.value.trim() || !cwd.value.trim()) return;
    const body = { ...scope, instruction: prompt.value.trim(), workingDirectory: cwd.value.trim() };
    launch.inert = true;
    error.textContent = '';
    void requireNativeProviderConsent('codex')
      .then(() => request<{ sessionId: string }>('start', body))
      .then(({ sessionId }) => {
        prompt.value = '';
        scope = null;
        launch.hidden = true;
        visit(sessionId);
        void refresh();
      })
      .catch(report)
      .finally(() => {
        launch.inert = false;
      });
  }

  // Keep the next line writable while the previous one is travelling to the server.
  let captures = Promise.resolve();
  function compose(host: HTMLElement, topic?: string, item?: Item, first = ''): void {
    const existing = host.querySelector('textarea');
    if (existing) {
      existing.focus();
      return;
    }
    const note = el('textarea', host, 'bench-inline');
    if (host !== jot) activeLine = note;
    note.onfocus = () => {
      if (host !== jot) activeLine = note;
    };
    note.rows = 1;
    const original = item && topic ? topic + ': ' + item.text : item?.text;
    note.value = original ?? first;
    note.placeholder =
      host === jot ? t('bench.quick') + ' · ! ' + t('bench.pin') : topic || t('bench.note');
    note.setAttribute('aria-label', note.placeholder);
    const fit = (): void => {
      if (CSS.supports('field-sizing', 'content')) return;
      note.style.height = 'auto';
      note.style.height = String(note.scrollHeight + 2) + 'px';
    };
    note.oninput = fit;
    function dismiss(): void {
      note.onblur = null;
      if (activeLine === note) activeLine = null;
      note.remove();
      updateDraftJump();
    }
    note.onblur = () => {
      // Removing or moving a focused textarea fires blur during the DOM operation.
      // Let that operation finish before deciding whether the line is abandoned.
      const parent = note.parentElement;
      window.setTimeout(() => {
        if (note.parentElement !== parent || !note.isConnected || document.activeElement === note)
          return;
        if (host !== jot && note !== previous && (!note.value.trim() || note.value === original))
          dismiss();
      }, 0);
    };
    function capture(text: string, e: KeyboardEvent): void {
      const quick = host === jot;
      const pinned = e.ctrlKey || e.metaKey || /^!\s+/.test(text);
      const value = text.replace(/^!\s+/, '');
      const prefix = topic ? null : /^([^:\r\n]{1,80}):\s+/.exec(value);
      if (!quick && prefix) topic = prefix[1]?.trim();
      const targetTopic = quick ? undefined : topic;
      const body = { topic: prefix ? undefined : targetTopic, text: value, pinned };
      if (quick) {
        dismiss();
        resume();
      } else {
        note.value = '';
        note.dataset.topic = (topic ?? '').toLowerCase();
        note.placeholder = topic ? topic + ' …' : t('bench.note');
        fit();
      }
      pendingWrites++;
      captures = captures.then(async () => {
        try {
          const saved = await request<Item>('write', body);
          own.add(saved.id);
          if (quick && !pinned && timer !== undefined) {
            savedNotice.textContent = '✓ ' + saved.text;
            savedNotice.hidden = false;
            savedNotice.onclick = () => {
              reveal(saved.id);
            };
            window.clearTimeout(noticeTimeout);
            noticeTimeout = window.setTimeout(() => {
              savedNotice.hidden = true;
            }, 3500);
          }
          if (!quick) folded.delete(saved.topic.toLowerCase());
        } catch (reason) {
          report(reason);
          if (quick) quickNote();
          const target = note.parentElement ?? (host.isConnected ? host : blank);
          const draft = target.querySelector('textarea');
          if (draft) {
            draft.value = text + (draft.value ? '\n' + draft.value : '');
            draft.dispatchEvent(new Event('input'));
          } else compose(target, targetTopic, undefined, text);
        } finally {
          pendingWrites--;
          if (pendingWrites === 0 || pendingWrites % 10 === 0) {
            void refresh().then(() => {
              if (!quick && activeLine === note && note.isConnected)
                note.scrollIntoView({ block: 'nearest' });
            });
          }
        }
      });
    }
    note.onkeydown = (e) => {
      if (note.readOnly) return;
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        dismiss();
        if (host === jot) resume();
        return;
      }
      if (e.key !== 'Enter' || e.shiftKey || e.isComposing) return;
      e.preventDefault();
      const text = note.value.trim();
      if (!text || e.repeat) return;
      error.textContent = '';
      if (!item) {
        capture(text, e);
        return;
      }
      if (text === original) {
        dismiss();
        return;
      }
      note.readOnly = true;
      const prefix = /^([^:\r\n]{1,120}):\s+/.exec(text);
      void request('write', {
        id: item.id,
        revision: item.revision,
        topic: prefix?.[1] ?? '',
        text: text.slice(prefix?.[0].length ?? 0),
      })
        .then(() => {
          dismiss();
          void refresh();
        })
        .catch(report)
        .finally(() => {
          note.readOnly = false;
        });
    };
    note.focus();
    fit();
    note.setSelectionRange(note.value.length, note.value.length);
  }
  function wireBlank(host: HTMLElement, topic?: string): void {
    host.tabIndex = 0;
    host.setAttribute('role', 'button');
    host.setAttribute('aria-label', topic || t('bench.note'));
    host.onclick = (e) => {
      if (e.target === host) compose(host, topic);
    };
    host.onkeydown = (e) => {
      if (e.target !== host || e.ctrlKey || e.altKey || e.metaKey || e.isComposing) return;
      if (e.key === 'Enter' || e.key.length === 1) {
        e.preventDefault();
        compose(host, topic, undefined, e.key.trim().length === 1 ? e.key : '');
      }
    };
  }
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) void refresh();
  });
  wireBlank(blank);
  toggle.onclick = () => {
    open(timer === undefined);
  };
  required(document.getElementById('bench-close')).onclick = () => {
    open(false);
  };
  initResize(panel, required(document.getElementById('bench-resize')));
  $currentSettings.subscribe((settings) => {
    const enabled = settings?.enableBench === true;
    toggle.classList.toggle('hidden', !enabled);
    if (!enabled) {
      if (timer !== undefined) open(false);
      list.replaceChildren();
      pins.replaceChildren();
      jot.replaceChildren();
      interrupt.hidden = true;
      savedNotice.hidden = draftJump.hidden = true;
      savedNotice.textContent = '';
      draftJump.title = '';
      snapshot = undefined;
      activeLine = previous = null;
      arrivals.clear();
      folded.clear();
      showCompleted = false;
      own.clear();
      showArrivals();
      cancelLaunch();
      blank.querySelector('textarea')?.remove();
      error.textContent = '';
    }
  });

  function render(items: Item[]): void {
    showArrivals();
    reconcileKeyedChildren(
      pins,
      items.filter((i) => i.pinned && !i.done),
      {
        key: (i) => i.id,
        create: () => document.createElement('button'),
        patch: (jump, i) => {
          jump.type = 'button';
          jump.textContent = '★  ' + i.text;
          jump.title = i.text;
          jump.onclick = () => {
            reveal(i.id);
          };
        },
      },
    );
    const groups = new Map<string | null, Item[]>();
    const completed: Item[] = [];
    // The API is newest-first. A page of notes reads in the opposite direction.
    for (const item of [...items].reverse()) {
      if (item.done) {
        completed.push(item);
        continue;
      }
      const key = item.topic.toLowerCase();
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key)?.push(item);
    }
    if (completed.length) groups.set(null, completed);
    else showCompleted = false;
    reconcileKeyedChildren(list, [...groups], {
      key: ([key]) => (key === null ? 'completed' : 'topic:' + key),
      create: () => {
        const group = document.createElement('section');
        const header = el('div', group, 'bench-row bench-topic');
        btn(header, '', 'bench-fold');
        btn(header, '+', 'bench-add');
        btn(header, '↗', 'bench-launch').title = t('settings.hub.createSession');
        el('div', group, 'bench-rows');
        el('div', group, 'bench-line');
        return group;
      },
      patch: (group, [key, rows]) => {
        const topic = rows[0]?.topic ?? '';
        const title = key === null ? t('chat.toolsDone') : topic || t('bench.ungrouped');
        const count = rows.length;
        const fold = required(group.querySelector<HTMLButtonElement>('.bench-fold'));
        const add = required(group.querySelector<HTMLButtonElement>('.bench-add'));
        const run = required(group.querySelector<HTMLButtonElement>('.bench-launch'));
        const line = required(group.querySelector<HTMLElement>('.bench-line'));
        const content = required(group.querySelector<HTMLElement>('.bench-rows'));
        function expand(visible: boolean): void {
          if (key === null) showCompleted = visible;
          else if (visible) folded.delete(key);
          else folded.add(key);
          fold.setAttribute('aria-expanded', String(visible));
          content.hidden = !visible;
          line.hidden = !visible || key === null;
        }
        expand(key === null ? showCompleted : !folded.has(key));
        fold.textContent = title + ' · ' + String(count);
        fold.onclick = () => {
          expand(fold.getAttribute('aria-expanded') !== 'true');
          updateDraftJump();
        };
        add.hidden = key === null;
        add.title = t('bench.add') + ' · ' + title;
        add.onclick = () => {
          expand(true);
          compose(line, topic);
          line.scrollIntoView({ block: 'nearest' });
        };
        run.hidden = key === null;
        run.onclick = () => {
          start({ topic }, title + ' · ' + t('bench.open') + ' (' + String(count) + ')');
        };
        wireBlank(line, topic);
        reconcileKeyedChildren(content, rows, {
          key: (r) => r.id,
          create: () => {
            const row = document.createElement('article');
            const line = el('div', row, 'bench-row');
            el('input', line).type = 'checkbox';
            btn(el('div', line, 'bench-copy'), '', 'bench-text');
            btn(line, '', 'bench-pin');
            btn(line, '', 'bench-details');
            btn(line, '', 'bench-link');
            btn(line, '↗', 'bench-run').title = t('settings.hub.createSession');
            return row;
          },
          patch: (row, r) => {
            const check = required(row.querySelector('input'));
            const text = required(row.querySelector<HTMLButtonElement>('.bench-text'));
            const link = required(row.querySelector<HTMLButtonElement>('.bench-link'));
            const run = required(row.querySelector<HTMLButtonElement>('.bench-run'));
            check.checked = r.done;
            check.setAttribute('aria-label', t('chat.toolsDone') + ' · ' + r.text);
            check.onchange = () => {
              check.disabled = true;
              error.textContent = '';
              void request('write', { id: r.id, revision: r.revision, done: check.checked })
                .catch((e: unknown) => {
                  check.checked = r.done;
                  report(e);
                })
                .finally(() => {
                  check.disabled = false;
                  void refresh();
                });
            };
            const caption = r.done && r.topic ? r.topic + ': ' + r.text : r.text;
            if (text.textContent !== caption) text.textContent = caption;
            text.onclick = () => {
              compose(required(text.parentElement), r.topic, r);
            };
            const pin = required(row.querySelector<HTMLButtonElement>('.bench-pin'));
            pin.hidden = r.done;
            pin.textContent = r.pinned ? '★' : '☆';
            pin.title = t(r.pinned ? 'bench.unpin' : 'bench.pin');
            pin.setAttribute('aria-pressed', String(r.pinned));
            pin.onclick = () => {
              pin.disabled = true;
              void request('write', { id: r.id, revision: r.revision, pinned: !r.pinned })
                .catch(report)
                .finally(() => {
                  pin.disabled = false;
                  void refresh();
                });
            };
            const details = required(row.querySelector<HTMLButtonElement>('.bench-details'));
            details.classList.toggle('has-data', r.hasDetail || r.files.length > 0);
            details.textContent = r.files.length ? String(r.files.length) : '';
            details.setAttribute(
              'aria-expanded',
              String(Boolean(row.querySelector('.bench-editor'))),
            );
            details.title = t('fileBrowser.details');
            details.onclick = () => {
              const editor = row.querySelector('.bench-editor');
              details.setAttribute('aria-expanded', String(!editor));
              if (editor) editor.remove();
              else void edit(row, r.id, refresh, error, report);
            };
            const session = r.sessionId ? getSession(r.sessionId) : null;
            link.hidden = !session?.isRunning;
            if (session?.isRunning) {
              link.textContent = session.name || session.id;
              link.title = session.topic || session.id;
              link.onclick = () => {
                visit(session.id);
              };
            }
            run.hidden = r.done;
            run.onclick = () => {
              start({ id: r.id }, r.text);
            };
          },
        });
      },
    });
  }
  return quickNote;
}
