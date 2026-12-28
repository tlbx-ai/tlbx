import { sessionAutomation } from '../../api/client';
import type {
  SessionAutomationConfig,
  SessionAutomationStatus,
  SessionAutomationView,
} from '../../api/types';
import { $sessions, getSession } from '../../stores';
import { t } from '../i18n';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { showDropToast } from '../terminal/fileDrop';

let closeCurrent: (() => void) | undefined;
let opening = 0;

const label = (name: string): string => t(`automation.${name}`);

function describeError(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

// Preserve the controller's wall time, even when viewing a Link peer in another zone.
function wallTime(value: string | null | undefined): string {
  return value ? value.slice(0, 16).replace('T', ' ') : '—';
}

export async function openSessionAutomation(sessionId: string): Promise<void> {
  const request = ++opening;
  try {
    const initial = await sessionAutomation(sessionId, { type: 'get' });
    if (request !== opening || !getSession(sessionId)) return;
    closeCurrent?.();
    showEditor(sessionId, initial);
  } catch (error) {
    if (request === opening) showDropToast(describeError(error));
  }
}

export async function pauseSessionAutomation(sessionId: string, paused: boolean): Promise<void> {
  try {
    await sessionAutomation(sessionId, { type: 'pause', paused });
  } catch (error) {
    showDropToast(describeError(error));
  }
}

function showEditor(sessionId: string, initial: SessionAutomationView): void {
  const dialog = document.createElement('dialog');
  dialog.className = 'session-automation-dialog';
  dialog.setAttribute('aria-labelledby', 'automation-title');
  dialog.innerHTML = `
    <form>
      <header>
        <div><h2 id="automation-title"></h2><div class="automation-session"></div></div>
        <button type="button" class="automation-close">×</button>
      </header>
      <div class="automation-body">
        <div class="automation-stats" hidden></div>
        <label><span data-label="prompt"></span>
          <textarea name="prompt" rows="4" maxlength="100000" required autofocus></textarea>
        </label>
        <div class="automation-grid">
          <label><span data-label="schedule"></span>
            <select name="schedule">
              <option value="interval" data-label="interval"></option>
              <option value="daily" data-label="daily"></option>
              <option value="cron">Cron</option>
            </select>
          </label>
          <label class="automation-interval"><span data-label="every"></span>
            <span class="automation-inline">
              <input name="every" type="number" min="1" max="525600" required inputmode="numeric">
              <select name="unit">
                <option value="1" data-label="minutes"></option>
                <option value="60" data-label="hours"></option>
                <option value="1440" data-label="days"></option>
              </select>
            </span>
          </label>
          <label class="automation-cron"><span data-label="expression"></span>
            <input name="cron" maxlength="256" placeholder="0 9 * * MON-FRI" spellcheck="false" required>
          </label>
          <label class="automation-jitter"><span data-label="jitter"></span>
            <span class="automation-inline"><span>±</span>
              <input name="jitter" type="number" min="0" max="1440" required inputmode="numeric">
              <span data-label="minutes"></span>
            </span>
          </label>
          <div class="automation-daily">
            <div class="automation-times"></div>
            <button type="button" class="automation-add" data-label="addTime"></button>
          </div>
          <div class="automation-pause">
            <label class="automation-toggle"><input type="checkbox" name="quiet"><span data-label="quiet"></span></label>
            <div class="automation-inline automation-quiet-times">
              <input type="time" name="from" required><span>–</span><input type="time" name="until" required>
            </div>
          </div>
        </div>
        <div class="automation-preview" role="status"></div>
        <div class="automation-grid automation-limits">
          <label><span data-label="queue"></span><input type="number" name="queue" min="0" max="100000" required inputmode="numeric"></label>
          <label><span data-label="limit"></span><input type="number" name="limit" min="1" max="100000" inputmode="numeric"></label>
          <div class="automation-hint" data-label="queueHint"></div>
        </div>
        <p class="automation-hint" data-label="lifetime"></p>
        <p role="alert" hidden></p>
      </div>
      <footer>
        <button class="automation-remove" type="button" data-label="remove"></button>
        <button class="btn-secondary" type="button"></button>
        <button class="btn-primary" type="submit"></button>
      </footer>
    </form>`;
  const find = (selector: string): HTMLElement => {
    const el = dialog.querySelector<HTMLElement>(selector);
    if (!el) throw new Error(`Missing automation field ${selector}`);
    return el;
  };
  const form = find('form') as HTMLFormElement;
  const input = (name: string): HTMLInputElement =>
    find(`input[name="${name}"]`) as HTMLInputElement;
  const config = initial.config;
  const close = find('.automation-close');
  const cancel = find('.btn-secondary');
  const submit = find('.btn-primary') as HTMLButtonElement;
  const remove = find('.automation-remove') as HTMLButtonElement;
  const prompt = find('textarea') as HTMLTextAreaElement;
  const schedule = find('select[name="schedule"]') as HTMLSelectElement;
  const unit = find('select[name="unit"]') as HTMLSelectElement;

  function setLabels(): void {
    for (const element of dialog.querySelectorAll<HTMLElement>('[data-label]')) {
      element.textContent = label(element.dataset.label ?? '');
    }
    const session = getSession(sessionId);
    find('h2').textContent = label(config ? 'edit' : 'create');
    find('.automation-session').textContent = [
      session?.originPeerName,
      session?.name || session?.topic || sessionId,
      initial.timeZone,
      initial.hostTime.slice(11, 16),
    ]
      .filter(Boolean)
      .join(' · ');
    close.ariaLabel = t('dialog.close');
    cancel.textContent = t('dialog.cancel');
    submit.textContent = label(config ? 'save' : 'start');
    remove.hidden = !config;
    unit.ariaLabel = label('unit');
    input('from').ariaLabel = label('from');
    input('until').ariaLabel = label('until');
    input('limit').placeholder = '∞ ' + label('unlimited');
  }
  function loadFields(data: SessionAutomationConfig): void {
    prompt.value = data.prompt;
    schedule.value = data.schedule;
    const minutes = data.intervalMinutes || 30;
    unit.value = minutes % 1440 === 0 ? '1440' : minutes % 60 === 0 ? '60' : '1';
    input('every').value = String(minutes / Number(unit.value));
    input('cron').value = data.cron || '0 9 * * MON-FRI';
    input('jitter').value = String(data.jitterMinutes);
    input('quiet').checked = !!data.quietFrom;
    input('from').value = data.quietFrom ?? '02:00';
    input('until').value = data.quietUntil ?? '07:30';
    input('queue').value = String(data.queueLimit);
    input('limit').value = data.runLimit ? String(data.runLimit) : '';
    for (const value of data.dailyTimes.length ? data.dailyTimes : ['09:00']) addTime(value);
  }
  const times = find('.automation-times');
  const stats = find('.automation-stats');
  const preview = find('.automation-preview');
  const errorLine = find('[role="alert"]');
  let status = initial.status;
  let action: 'editing' | 'confirming' | 'saving' = 'editing';
  let previewSource: 'status' | 'draft' = 'draft';
  let previewTimer: number | undefined;
  let previewRequest: AbortController | undefined;

  function addTime(value: string): void {
    const row = document.createElement('span');
    const time = document.createElement('input');
    time.type = 'time';
    time.value = value;
    time.required = true;
    time.ariaLabel = label('daily');
    const del = document.createElement('button');
    del.type = 'button';
    del.textContent = '×';
    del.ariaLabel = label('removeTime');
    del.addEventListener('click', () => {
      if (times.childElementCount === 1) return;
      row.remove();
      changed();
    });
    row.append(time, del);
    times.append(row);
  }
  setLabels();
  loadFields(
    config ?? {
      prompt: '',
      schedule: 'interval',
      intervalMinutes: 30,
      dailyTimes: [],
      cron: '',
      jitterMinutes: 0,
      quietFrom: null,
      quietUntil: null,
      queueLimit: 3,
      runLimit: null,
    },
  );
  find('.automation-add').addEventListener('click', () => {
    addTime('');
    times.querySelector<HTMLInputElement>('span:last-child input')?.focus();
    changed();
  });

  function readConfig(): SessionAutomationConfig {
    return {
      prompt: prompt.value.trim(),
      schedule: schedule.value,
      intervalMinutes:
        schedule.value === 'interval' ? Number(input('every').value) * Number(unit.value) : 0,
      dailyTimes:
        schedule.value === 'daily'
          ? Array.from(times.querySelectorAll('input'), (time) => time.value)
          : [],
      cron: schedule.value === 'cron' ? input('cron').value.trim() : '',
      jitterMinutes: Number(input('jitter').value),
      quietFrom: input('quiet').checked ? input('from').value : null,
      quietUntil: input('quiet').checked ? input('until').value : null,
      queueLimit: Number(input('queue').value),
      runLimit: input('limit').value === '' ? null : Number(input('limit').value),
    };
  }

  function showMetrics(next: SessionAutomationStatus | null): void {
    status = next;
    stats.hidden = !status;
    if (!status) return;
    stats.textContent = [
      status.paused ? label('paused') : '',
      `${label('runs')} ${String(status.runs)}`,
      `${label('queued')} ${String(status.queued)}`,
      `${label('dropped')} ${String(status.dropped)}`,
      `${label('last')} ${wallTime(status.lastRunAt)}`,
    ]
      .filter(Boolean)
      .join('  ·  ');
  }

  function showNext(): void {
    preview.textContent = status?.paused
      ? label('paused')
      : `${label('next')}  ${wallTime(status?.nextRunAt)}`;
  }

  function toggleGroup(selector: string, on: boolean): void {
    const group = find(selector);
    group.hidden = !on;
    for (const el of group.querySelectorAll<HTMLInputElement | HTMLSelectElement>(
      'input, select',
    )) {
      el.disabled = !on;
    }
  }

  function changed(): void {
    toggleGroup('.automation-interval', schedule.value === 'interval');
    toggleGroup('.automation-cron', schedule.value === 'cron');
    toggleGroup('.automation-daily', schedule.value === 'daily');
    toggleGroup('.automation-quiet-times', input('quiet').checked);
    input('every').max = String(525600 / Number(unit.value));
    input('jitter').max = String(
      schedule.value === 'interval'
        ? Math.max(0, Math.min(1440, Number(input('every').value) * Number(unit.value) - 1))
        : 1440,
    );
    errorLine.hidden = true;
    if (action !== 'saving') action = 'editing';
    previewSource = 'draft';
    remove.textContent = label('remove');
    window.clearTimeout(previewTimer);
    previewRequest?.abort();
    preview.textContent = '';
    if (form.querySelector('input:invalid, select:invalid')) return;
    const draft = readConfig();
    if (
      config &&
      draft.schedule === config.schedule &&
      draft.intervalMinutes === config.intervalMinutes &&
      draft.cron === config.cron &&
      draft.dailyTimes.join() === config.dailyTimes.join() &&
      draft.jitterMinutes === config.jitterMinutes &&
      draft.quietFrom === config.quietFrom &&
      draft.quietUntil === config.quietUntil
    ) {
      previewSource = 'status';
      showNext();
      return;
    }
    previewTimer = window.setTimeout(() => {
      const request = new AbortController();
      previewRequest = request;
      void sessionAutomation(
        sessionId,
        { type: 'preview', config: { ...draft, prompt: '' } },
        request.signal,
      )
        .then((result) => {
          if (request.signal.aborted) return;
          preview.textContent =
            `${label('next')}  ${wallTime(result.status?.nextRunAt)}` +
            (draft.jitterMinutes ? `  ± ${String(draft.jitterMinutes)} min` : '');
        })
        .catch((error: unknown) => {
          if (!request.signal.aborted) preview.textContent = describeError(error);
        });
    }, 250);
  }

  function save(deleting: boolean): void {
    if (action === 'saving') return;
    action = 'saving';
    submit.disabled = remove.disabled = true;
    void sessionAutomation(
      sessionId,
      deleting ? { type: 'remove' } : { type: 'save', config: readConfig() },
    )
      .then(dismiss)
      .catch((error: unknown) => {
        errorLine.textContent = describeError(error);
        errorLine.hidden = false;
        errorLine.scrollIntoView({ block: 'nearest' });
      })
      .finally(() => {
        action = 'editing';
        remove.textContent = label('remove');
        submit.disabled = remove.disabled = false;
      });
  }
  form.addEventListener('input', (event) => {
    if (event.target === prompt) {
      prompt.setCustomValidity('');
      return;
    }
    changed();
  });
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    if (!prompt.value.trim()) {
      prompt.setCustomValidity(label('prompt'));
      prompt.reportValidity();
      return;
    }
    save(false);
  });
  dialog.addEventListener('keydown', (event) => {
    event.stopPropagation();
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      form.requestSubmit();
    }
  });
  remove.addEventListener('click', () => {
    if (action === 'confirming') save(true);
    else if (action === 'editing') {
      action = 'confirming';
      remove.textContent = label('confirm');
    }
  });
  close.addEventListener('click', dismiss);
  cancel.addEventListener('click', dismiss);
  dialog.addEventListener('cancel', (event) => {
    event.preventDefault();
    dismiss();
  });
  showMetrics(initial.status);
  changed();
  const unsubscribe = $sessions.listen((sessions) => {
    const live = sessions[sessionId];
    if (!live) {
      dismiss();
      return;
    }
    if (live.automation && live.automation !== status) {
      showMetrics(live.automation);
      if (previewSource === 'status') showNext();
    }
  });
  document.body.append(dialog);
  closeCurrent = dismiss;
  const release = registerBackButtonLayer(dismiss);
  function dismiss(): void {
    // A background browser can defer the native close event until it paints again.
    if (closeCurrent !== dismiss) return;
    closeCurrent = undefined;
    window.clearTimeout(previewTimer);
    previewRequest?.abort();
    unsubscribe();
    release();
    dialog.close();
    dialog.remove();
  }
  dialog.addEventListener('close', dismiss, { once: true });
  dialog.showModal();
}
