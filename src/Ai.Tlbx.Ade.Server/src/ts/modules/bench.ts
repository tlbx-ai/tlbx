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
  topic: string | null;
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
    const size = Math.round(Math.max(240, Math.min(width, window.innerWidth * 0.6)));
    panel.style.setProperty('--bench-width', String(size) + 'px');
    grip.setAttribute('aria-valuenow', String(size));
  }
  const remember = (): void => {
    setCookie('mm-bench-width', String(panel.offsetWidth));
    requestAnimationFrame(autoResizeAllTerminalsImmediate);
  };
  resize(Number(getCookie('mm-bench-width')) || 340);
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

export function initBench(selectSession: (id: string) => void): void {
  const panel = required(document.getElementById('bench'));
  const toggle = required(document.getElementById('btn-bench'));
  const list = required(document.getElementById('bench-items'));
  const error = required(document.getElementById('bench-error'));
  const blank = required(document.getElementById('bench-blank'));
  const done = document.getElementById('bench-done') as HTMLInputElement;
  const launch = required(document.getElementById('bench-start'));
  const cwd = document.getElementById('bench-directory') as HTMLInputElement;
  const prompt = document.getElementById('bench-instruction') as HTMLTextAreaElement;
  let scope: { id: string } | { topic: string } | null = null;
  let timer: number | undefined;
  let unregister: (() => void) | undefined;
  let generation = 0;
  let reading = false;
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
      render(items);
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
      blank.focus({ preventScroll: true });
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
    required(launch.querySelector('strong')).textContent = 'Codex · ' + title;
    cwd.value ||=
      $currentSettings.get()?.defaultWorkingDirectory.trim() ||
      getSession($activeSessionId.get() ?? '')?.currentDirectory ||
      '';
    error.textContent = '';
    (cwd.value ? prompt : cwd).focus();
  }

  function cancelLaunch(): void {
    prompt.value = '';
    scope = null;
    launch.hidden = true;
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
    note.rows = 1;
    const original = item && topic ? topic + ': ' + item.text : item?.text;
    note.value = original ?? first;
    note.placeholder = topic || t('bench.note');
    note.setAttribute('aria-label', note.placeholder);
    const fit = (): void => {
      if (CSS.supports('field-sizing', 'content')) return;
      note.style.height = 'auto';
      note.style.height = String(note.scrollHeight + 2) + 'px';
    };
    note.oninput = fit;
    note.onblur = () => {
      if (!note.value.trim() || note.value === original) note.remove();
    };
    note.onkeydown = (e) => {
      if (note.readOnly) return;
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        note.remove();
        return;
      }
      if (e.key !== 'Enter' || e.shiftKey || e.isComposing) return;
      e.preventDefault();
      const text = note.value.trim();
      if (!text || e.repeat) return;
      error.textContent = '';
      if (!item) {
        note.value = '';
        fit();
        captures = captures.then(async () => {
          try {
            await request('write', { topic, text });
            void refresh().then(() => {
              if (document.activeElement === note) note.scrollIntoView({ block: 'nearest' });
            });
          } catch (reason) {
            report(reason);
            const target = host.isConnected ? host : blank;
            const draft = target.querySelector('textarea');
            if (draft) {
              draft.value = text + (draft.value ? '\n' + draft.value : '');
              draft.dispatchEvent(new Event('input'));
            } else compose(target, topic, undefined, text);
          }
        });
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
          note.remove();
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
  done.onchange = () => void refresh();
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
      cancelLaunch();
      blank.querySelector('textarea')?.remove();
      error.textContent = '';
    }
  });

  async function edit(row: HTMLElement, id: string): Promise<void> {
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
            link.href =
              '/api/bench/files/' + encodeURIComponent(id) + '/' + encodeURIComponent(f.id);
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

  function render(items: Item[]): void {
    const groups = new Map<string, Item[]>();
    for (const item of items) {
      if (item.done && !done.checked) continue;
      const key = (item.topic ?? '').toLowerCase();
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key)?.push(item);
    }
    reconcileKeyedChildren(list, [...groups], {
      key: ([key]) => 'topic:' + key,
      create: () => {
        const group = document.createElement('section');
        const header = el('div', group, 'bench-row bench-topic');
        el('strong', header);
        btn(header, '↗').title = t('settings.hub.createSession');
        el('div', group, 'bench-rows');
        el('div', group, 'bench-line');
        return group;
      },
      patch: (group, [, rows]) => {
        const topic = rows[0]?.topic ?? '';
        const title = topic || t('bench.ungrouped');
        const count = rows.filter((r) => !r.done).length;
        required(group.querySelector('strong')).textContent = title + ' · ' + String(count);
        const run = required(group.querySelector('button'));
        run.hidden = count === 0;
        run.onclick = () => {
          start({ topic }, title + ' · ' + t('bench.open') + ' (' + String(count) + ')');
        };
        wireBlank(required(group.querySelector<HTMLElement>('.bench-line')), topic);
        reconcileKeyedChildren(required(group.querySelector<HTMLElement>('.bench-rows')), rows, {
          key: (r) => r.id,
          create: () => {
            const row = document.createElement('article');
            const line = el('div', row, 'bench-row');
            el('input', line).type = 'checkbox';
            btn(el('div', line, 'bench-copy'), '', 'bench-text');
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
            if (text.textContent !== r.text) text.textContent = r.text;
            text.onclick = () => {
              compose(required(text.parentElement), r.topic ?? '', r);
            };
            const details = required(row.querySelector<HTMLButtonElement>('.bench-details'));
            details.classList.toggle('has-data', r.hasDetail || r.files.length > 0);
            details.textContent =
              (r.hasDetail ? '≡' : '⌄') + (r.files.length ? ' ' + String(r.files.length) : '');
            details.title = t('fileBrowser.details');
            details.onclick = () => {
              const editor = row.querySelector('.bench-editor');
              if (editor) editor.remove();
              else void edit(row, r.id);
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
}
