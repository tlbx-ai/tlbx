import type { AppServerControlSwarm as Swarm } from '../../api/types';
import { getCurrentLocale, t } from '../i18n';

type Worker = Swarm['workers'][number];

function createSwarm(): HTMLDetailsElement {
  const panel = document.createElement('details');
  panel.className = 'session-swarm';
  for (const type of ['click', 'dblclick', 'pointerdown', 'mousedown', 'touchstart', 'keydown']) {
    panel.addEventListener(type, (event) => {
      event.stopPropagation();
    });
  }
  panel.addEventListener('dragstart', (event) => {
    event.preventDefault();
  });
  const summary = document.createElement('summary');
  const label = document.createElement('strong');
  label.textContent = 'Swarm';
  summary.append(label, document.createElement('span'));
  panel.append(summary, document.createElement('ul'));
  return panel;
}

function workerRow(worker: Worker): HTMLLIElement {
  const row = document.createElement('li');
  row.dataset.state = worker.state;
  const name = document.createElement('strong');
  name.textContent = worker.name;
  const status = document.createElement('span');
  status.textContent = t('swarm.' + worker.state, worker.state);
  const brief = document.createElement('div');
  brief.textContent = worker.brief;
  row.title = [worker.name, status.textContent, worker.brief].filter(Boolean).join(' · ');
  row.append(name, status, brief);
  return row;
}

export function syncSessionSwarm(item: HTMLElement, swarm: Swarm | null | undefined): void {
  let panel = item.querySelector<HTMLDetailsElement>(':scope > .session-swarm');
  if (!swarm?.workers.length) {
    panel?.remove();
    return;
  }
  panel ??= createSwarm();
  const locale = getCurrentLocale();
  if (panel.dataset.revision === swarm.revision && panel.lang === locale) return;
  const ended = swarm.workers.filter((worker) => worker.state === 'ended').length;
  const failed = swarm.workers.some(
    (worker) => worker.state === 'failed' || worker.state === 'stopFailed',
  );
  const done = ended === swarm.workers.length;
  const state = failed ? 'failed' : done ? 'ended' : 'started';
  // Preserve the user's toggle across incremental updates and unrelated sidebar renders.
  if (panel.dataset.swarmId !== swarm.id || panel.dataset.state !== state) {
    panel.open = !done;
  }
  panel.lang = locale;
  panel.dataset.swarmId = swarm.id;
  panel.dataset.revision = swarm.revision;
  panel.dataset.state = state;
  updateSummary(panel, swarm, failed, ended);
  panel.querySelector('ul')?.replaceChildren(...swarm.workers.map(workerRow));
  if (!panel.parentElement) item.append(panel);
}

function updateSummary(panel: HTMLElement, swarm: Swarm, failed: boolean, ended: number): void {
  const summary = panel.querySelector('summary');
  if (summary) {
    summary.title = swarm.title || 'Swarm';
    const count = summary.querySelector('span');
    if (count)
      count.textContent =
        (failed ? '⚠ ' : '') +
        String(ended) +
        '/' +
        String(swarm.workers.length) +
        ' ' +
        t('swarm.count', 'ended');
  }
}
