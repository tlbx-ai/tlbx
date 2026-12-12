import { getCurrentLocale, t } from '../i18n';
import { localizeEffortLabel } from '../smartInput/smartInputView';
import type {
  AppServerControlQuickSettingsSummary,
  AppServerControlUsageLimit,
  AppServerControlUsageSummary,
  UsageHistoryResponse,
} from '../../api/types';

export interface UsageViewText {
  (key: string): string;
}

interface QuotaBucket {
  id: string;
  windowLabel: string;
  remainingPercent: number | null;
  tone: 'ok' | 'warn' | 'low';
  resetsAt: string | null;
}

interface QuotaGroup {
  name: string;
  buckets: QuotaBucket[];
}

function formatNumber(value: number): string {
  return new Intl.NumberFormat(getCurrentLocale()).format(value);
}

function formatPercent(value: number): string {
  return Number.isInteger(value) ? `${value.toFixed(0)}%` : `${value.toFixed(1)}%`;
}

function formatRelativeDuration(isoDate: string): { relative: string; absolute: string } {
  const targetMs = Date.parse(isoDate);
  if (!Number.isFinite(targetMs)) return { relative: '', absolute: isoDate };
  const absolute = new Intl.DateTimeFormat(getCurrentLocale(), {
    month: 'short',
    day: 'numeric',
    hour: 'numeric',
    minute: '2-digit',
  }).format(new Date(targetMs));
  const remainingMs = targetMs - Date.now();
  if (remainingMs <= 0) return { relative: '', absolute };
  const totalMinutes = Math.ceil(remainingMs / 60000);
  const days = Math.floor(totalMinutes / 1440);
  const hours = Math.floor((totalMinutes % 1440) / 60);
  const minutes = totalMinutes % 60;
  const parts: string[] = [];
  if (days > 0) parts.push(`${days}d`);
  if (hours > 0 || days > 0) parts.push(`${hours}h`);
  parts.push(`${minutes}m`);
  return { relative: parts.join(' '), absolute };
}

function parseBucketLabel(
  limit: AppServerControlUsageLimit,
  fallbackGroup: string,
): {
  group: string;
  windowLabel: string;
} {
  const separator = ' Â· ';
  const raw = limit.label.trim();
  const idx = raw.indexOf(separator);
  if (idx > 0) {
    return {
      group: raw.slice(0, idx).trim() || fallbackGroup,
      windowLabel: raw.slice(idx + separator.length).trim() || raw,
    };
  }
  const window = limit.windowMinutes;
  const duration = window ? (window >= 1440 ? `${window / 1440}d` : `${window / 60}h`) : '';
  return {
    group: fallbackGroup,
    windowLabel:
      duration && (raw === 'primary' || raw === 'secondary')
        ? duration
        : raw || duration || limit.id,
  };
}

function groupLimits(
  limits: readonly AppServerControlUsageLimit[],
  fallbackGroup: string,
): QuotaGroup[] {
  const map = new Map<string, QuotaBucket[]>();
  for (const limit of limits) {
    const { group, windowLabel } = parseBucketLabel(limit, fallbackGroup);
    const remaining =
      limit.usedPercent == null ? null : Math.max(0, Math.min(100, 100 - limit.usedPercent));
    const tone: QuotaBucket['tone'] =
      remaining == null ? 'ok' : remaining <= 10 ? 'low' : remaining <= 25 ? 'warn' : 'ok';
    const bucket: QuotaBucket = {
      id: limit.id,
      windowLabel,
      remainingPercent: remaining,
      tone,
      resetsAt: limit.resetsAt ?? null,
    };
    const existing = map.get(group);
    if (existing) existing.push(bucket);
    else map.set(group, [bucket]);
  }
  return [...map.entries()].map(([name, buckets]) => ({ name, buckets }));
}

function createSkeletonCard(): HTMLElement {
  const card = document.createElement('section');
  card.className = 'agent-usage-card agent-usage-skeleton';
  card.setAttribute('aria-hidden', 'true');
  card.innerHTML = `
    <div class="agent-usage-skeleton-line agent-usage-skeleton-title"></div>
    <div class="agent-usage-skeleton-row">
      <div class="agent-usage-skeleton-line agent-usage-skeleton-label"></div>
      <div class="agent-usage-skeleton-line agent-usage-skeleton-value"></div>
    </div>
    <div class="agent-usage-skeleton-bar"></div>
    <div class="agent-usage-skeleton-row">
      <div class="agent-usage-skeleton-line agent-usage-skeleton-label"></div>
      <div class="agent-usage-skeleton-line agent-usage-skeleton-value"></div>
    </div>
    <div class="agent-usage-skeleton-bar"></div>
  `;
  return card;
}

function createBucketRow(bucket: QuotaBucket, text: UsageViewText): HTMLElement {
  const row = document.createElement('div');
  row.className = 'agent-usage-bucket';

  const head = document.createElement('div');
  head.className = 'agent-usage-bucket-head';
  const label = document.createElement('span');
  label.className = 'agent-usage-bucket-label';
  label.textContent = bucket.windowLabel === '7d' ? text('weekly') : bucket.windowLabel;
  const pct = document.createElement('span');
  pct.className = 'agent-usage-bucket-pct';
  pct.dataset.tone = bucket.tone;
  pct.textContent =
    bucket.remainingPercent == null
      ? text('notReported')
      : `${formatPercent(bucket.remainingPercent)} ${text('remaining')}`;
  head.append(label, pct);

  const track = document.createElement('div');
  track.className = 'agent-usage-bar-track';
  const fill = document.createElement('div');
  fill.className = 'agent-usage-bar-fill';
  fill.dataset.tone = bucket.tone;
  fill.style.width = `${bucket.remainingPercent ?? 0}%`;
  track.append(fill);

  row.append(head, track);

  const meta = document.createElement('div');
  meta.className = 'agent-usage-bucket-meta';
  if (bucket.resetsAt) {
    const { relative, absolute } = formatRelativeDuration(bucket.resetsAt);
    const left = document.createElement('span');
    left.textContent = relative ? `${text('resets')} Â· ${relative}` : text('resets');
    const right = document.createElement('span');
    right.className = 'agent-usage-bucket-time';
    right.textContent = absolute;
    meta.append(left, right);
  } else if (bucket.remainingPercent === 100) {
    const ready = document.createElement('span');
    ready.className = 'agent-usage-bucket-ready';
    ready.textContent = `100% ${text('remaining')}`;
    meta.append(ready);
  }
  if (meta.childElementCount > 0) row.append(meta);
  return row;
}

function appendContextBreakdown(
  card: HTMLElement,
  usage: AppServerControlUsageSummary,
  text: UsageViewText,
): void {
  const input = Math.max(0, usage.inputTokens ?? 0);
  const cached = Math.max(0, usage.cachedReadTokens ?? 0);
  const reasoning = Math.max(0, usage.reasoningTokens ?? 0);
  const output = Math.max(0, usage.outputTokens ?? 0);
  const splitTotal = input + cached + reasoning + output;
  if (splitTotal <= 0) return;

  const segs = [
    { key: 'input', label: text('input'), value: input },
    { key: 'cached', label: text('cachedRead'), value: cached },
    { key: 'reasoning', label: text('reasoning'), value: reasoning },
    { key: 'output', label: text('output'), value: output },
  ].filter((s) => s.value > 0);
  if (segs.length <= 1) return;

  const segTrack = document.createElement('div');
  segTrack.className = 'agent-usage-breakdown-bar';
  const legend = document.createElement('div');
  legend.className = 'agent-usage-breakdown-legend';
  for (const seg of segs) {
    const share = Math.max(1, Math.round((seg.value / splitTotal) * 100));
    const bar = document.createElement('span');
    bar.className = `agent-usage-breakdown-seg is-${seg.key}`;
    bar.style.width = `${share}%`;
    bar.title = `${seg.label}: ${formatNumber(seg.value)} (${share}%)`;
    segTrack.append(bar);

    const item = document.createElement('span');
    item.className = 'agent-usage-breakdown-item';
    const dot = document.createElement('span');
    dot.className = `agent-usage-breakdown-dot is-${seg.key}`;
    item.append(dot, document.createTextNode(`${seg.label} ${share}%`));
    legend.append(item);
  }
  card.append(segTrack, legend);
}

function createContextCard(
  usage: AppServerControlUsageSummary,
  text: UsageViewText,
): HTMLElement | null {
  if (usage.contextUsedTokens == null && usage.contextWindowTokens == null) return null;
  const used = usage.contextUsedTokens;
  const total = usage.contextWindowTokens;
  const pct = used != null && total ? Math.min(100, Math.round((used / total) * 100)) : null;
  const tone = pct == null ? 'info' : pct >= 92 ? 'low' : pct >= 80 ? 'warn' : 'info';

  const card = document.createElement('section');
  card.className = 'agent-usage-card agent-usage-context';

  const head = document.createElement('div');
  head.className = 'agent-usage-bucket-head';
  const label = document.createElement('span');
  label.className = 'agent-usage-card-title';
  label.textContent = text('context');
  const value = document.createElement('span');
  value.className = 'agent-usage-context-value';
  const ratio = `${used != null ? formatNumber(used) : 'â€”'} / ${total != null ? formatNumber(total) : 'â€”'}`;
  value.textContent = pct == null ? ratio : `${ratio} Â· ${pct}%`;
  head.append(label, value);

  const track = document.createElement('div');
  track.className = 'agent-usage-bar-track';
  const fill = document.createElement('div');
  fill.className = 'agent-usage-bar-fill';
  fill.dataset.tone = tone;
  fill.style.width = `${pct ?? 0}%`;
  track.append(fill);

  card.append(head, track);
  appendContextBreakdown(card, usage, text);
  return card;
}

function createMetricsGrid(
  usage: AppServerControlUsageSummary,
  text: UsageViewText,
): HTMLElement | null {
  const items: Array<{ label: string; value: string }> = [];
  if (usage.inputTokens != null)
    items.push({ label: text('input'), value: formatNumber(usage.inputTokens) });
  if (usage.outputTokens != null)
    items.push({ label: text('output'), value: formatNumber(usage.outputTokens) });
  if (usage.cachedReadTokens != null)
    items.push({ label: text('cachedRead'), value: formatNumber(usage.cachedReadTokens) });
  if (usage.cachedWriteTokens != null)
    items.push({ label: text('cachedWrite'), value: formatNumber(usage.cachedWriteTokens) });
  if (usage.reasoningTokens != null)
    items.push({ label: text('reasoning'), value: formatNumber(usage.reasoningTokens) });
  if (usage.costAmount != null && usage.costCurrency) {
    const formatted = new Intl.NumberFormat(getCurrentLocale(), {
      maximumSignificantDigits: 5,
    }).format(usage.costAmount);
    items.push({ label: text('cost'), value: `${formatted} ${usage.costCurrency}` });
  }
  if (items.length === 0) return null;

  return metricTiles(items);
}

function metricTiles(items: Array<{ label: string; value: string }>): HTMLElement {
  const grid = document.createElement('div');
  grid.className = 'agent-usage-metrics';
  for (const item of items) {
    const tile = document.createElement('div');
    tile.className = 'agent-usage-metric-tile';
    const label = document.createElement('span');
    label.className = 'agent-usage-metric-label';
    label.textContent = item.label;
    const value = document.createElement('strong');
    value.className = 'agent-usage-metric-value';
    value.textContent = item.value;
    tile.append(label, value);
    grid.append(tile);
  }
  return grid;
}

function activityCard(
  activity: NonNullable<AppServerControlUsageSummary['activity']>,
  text: UsageViewText,
): HTMLElement | null {
  const card = document.createElement('section');
  card.className = 'agent-usage-card';
  const compact = new Intl.NumberFormat(getCurrentLocale(), {
    notation: 'compact',
    maximumSignificantDigits: 3,
  });
  const items: Array<{ label: string; value: string }> = [];
  const add = (key: string, value: number | null | undefined, format = formatNumber): void => {
    if (value != null) items.push({ label: text(key), value: format(value) });
  };
  add('lifetime', activity.lifetimeTokens, (n) => compact.format(n));
  add('peak', activity.peakDailyTokens, (n) => compact.format(n));
  add('streak', activity.currentStreakDays);
  add('record', activity.longestStreakDays);
  add('longestTurn', activity.longestRunningTurnSec, (n) =>
    n < 60 ? `${n}s` : `${Math.floor(n / 3600)}h ${Math.floor(n / 60) % 60}m`,
  );

  const daily = activity.daily;
  const last = Object.keys(daily).sort().pop();
  if (!last && !items.length) return null;
  const header = document.createElement('div');
  header.className = 'agent-usage-card-header';
  const title = document.createElement('span');
  title.className = 'agent-usage-card-title';
  title.textContent = text('activity');
  header.append(title);
  card.append(header);
  if (last) {
    const date = new Date(last);
    const formatter = new Intl.DateTimeFormat(getCurrentLocale(), {
      dateStyle: 'medium',
      timeZone: 'UTC',
    });
    const readout = document.createElement('span');
    readout.className = 'agent-usage-metric-label';
    const end = formatter.format(date);
    readout.textContent = end;
    header.append(readout);
    const chart = document.createElement('div');
    chart.className = 'agent-usage-year';
    const peak = Math.max(1, ...Object.values(daily));
    const count = 52 * 7 + date.getUTCDay() + 1;
    date.setUTCDate(date.getUTCDate() - count + 1);
    for (let i = 0; i < count; i++, date.setUTCDate(date.getUTCDate() + 1)) {
      const tokens = daily[date.toISOString().slice(0, 10)];
      const cell = document.createElement('span');
      if (tokens != null) {
        cell.title = `${formatter.format(date)} Â· ${formatNumber(tokens)} tokens`;
        cell.style.setProperty(
          '--intensity',
          `${tokens ? 18 + 82 * Math.sqrt(tokens / peak) : 0}%`,
        );
      }
      chart.append(cell);
    }
    chart.onpointerover = (event) => {
      if (event.target instanceof HTMLElement) readout.textContent = event.target.title || end;
    };
    chart.onpointerleave = () => {
      readout.textContent = end;
    };
    card.append(chart);
  }
  if (items.length) card.append(metricTiles(items));
  return card;
}

function fastLabel(mode: string | undefined): string | null {
  if (mode !== 'on' && mode !== 'off') return null;
  const state = t(
    mode === 'on'
      ? 'smartInput.appServerControlFastModeOn'
      : 'smartInput.appServerControlFastModeOff',
  );
  return `${t('smartInput.appServerControlFastMode')} ${state}`;
}

function appendAccount(
  fragment: DocumentFragment,
  data: AppServerControlUsageSummary,
  settings: AppServerControlQuickSettingsSummary,
): void {
  const accountSummary = [data.accountLabel, data.accountPlan].filter(Boolean).join(' Â· ');
  if (accountSummary || data.unlimitedCredits || data.creditBalance != null) {
    const pill = document.createElement('div');
    pill.className = 'agent-usage-account';
    pill.textContent = accountSummary;
    if (settings.model) {
      const model = document.createElement('div');
      model.className = 'agent-usage-metric-value';
      model.textContent = [
        settings.modelOptions?.find((option) => option.value === settings.model)?.label ??
          settings.model,
        settings.effort ? localizeEffortLabel(settings.effort) : null,
        fastLabel(settings.fastMode),
      ]
        .filter(Boolean)
        .join(' Â· ');
      pill.prepend(model);
    }
    if (data.unlimitedCredits || data.creditBalance != null) {
      const credits = document.createElement('strong');
      credits.className = 'agent-usage-metric-value agent-usage-credit';
      credits.textContent = `${data.unlimitedCredits ? 'âˆž' : formatNumber(Math.round(data.creditBalance ?? 0))} Credits`;
      pill.append(credits);
    }
    fragment.append(pill);
  }
}

export function renderUsageView(
  container: HTMLElement,
  usage: AppServerControlUsageSummary | null | undefined,
  refreshing: boolean,
  error: string,
  text: UsageViewText,
  settings: AppServerControlQuickSettingsSummary,
): void {
  const data = usage ?? {};
  const fragment = document.createDocumentFragment();

  appendAccount(fragment, data, settings);
  const limits = data.limits ?? [];
  if (refreshing && limits.length === 0) {
    const status = document.createElement('div');
    status.className = 'agent-usage-loading-banner';
    const spinner = document.createElement('span');
    spinner.className = 'agent-usage-spinner';
    spinner.setAttribute('aria-hidden', 'true');
    const label = document.createElement('span');
    label.textContent = text('loading');
    status.append(spinner, label);
    fragment.append(status, createSkeletonCard(), createSkeletonCard());
  } else if (limits.length > 0) {
    const groups = groupLimits(limits, text('limits'));
    for (const [index, group] of groups.entries()) {
      const card = document.createElement('section');
      card.className = 'agent-usage-card';
      const header = document.createElement('div');
      header.className = 'agent-usage-card-header';
      const title = document.createElement('span');
      title.className = 'agent-usage-card-title';
      title.textContent = group.name;
      header.append(title);
      if (refreshing && index === 0) {
        const badge = document.createElement('span');
        badge.className = 'agent-usage-updating';
        const dot = document.createElement('span');
        dot.className = 'agent-usage-spinner';
        dot.setAttribute('aria-hidden', 'true');
        badge.append(dot, document.createTextNode(text('loading')));
        header.append(badge);
      }
      card.append(header);
      for (const bucket of group.buckets) {
        card.append(createBucketRow(bucket, text));
      }
      fragment.append(card);
    }
  } else {
    const empty = document.createElement('section');
    empty.className = 'agent-usage-card agent-usage-empty';
    const title = document.createElement('span');
    title.className = 'agent-usage-card-title';
    title.textContent = text('limits');
    const value = document.createElement('span');
    value.className = 'agent-usage-empty-text';
    value.textContent = error || text('notReported');
    empty.append(title, value);
    fragment.append(empty);
  }

  const activity = data.activity && activityCard(data.activity, text);
  if (activity) fragment.append(activity);
  const contextCard = createContextCard(data, text);
  if (contextCard) fragment.append(contextCard);

  const metricsGrid = createMetricsGrid(data, text);
  if (metricsGrid) fragment.append(metricsGrid);

  container.replaceChildren(fragment);
}

function formatCompactTokens(value: number): string {
  if (value >= 1_000_000) return `${(value / 1_000_000).toFixed(2)}M`;
  if (value >= 1_000) return `${(value / 1_000).toFixed(1)}k`;
  return String(value);
}

function formatUsd(cost: number, estimated?: boolean): string {
  const prefix = estimated ? '~' : '';
  if (cost <= 0) return '$0.00';
  if (cost < 0.01) return `${prefix}$${cost.toFixed(4)}`;
  return `${prefix}$${cost.toFixed(2)}`;
}

function createHistoryListCard(
  heading: string,
  rows: Array<{ label: string; title?: string; value: string }>,
): HTMLElement | null {
  if (rows.length === 0) return null;
  const card = document.createElement('section');
  card.className = 'agent-usage-card';
  const title = document.createElement('span');
  title.className = 'agent-usage-card-title';
  title.textContent = heading;
  card.append(title);
  for (const row of rows) {
    const line = document.createElement('div');
    line.className = 'agent-usage-history-row';
    const left = document.createElement('span');
    left.className = 'agent-usage-history-name';
    left.textContent = row.label;
    if (row.title) left.title = row.title;
    const right = document.createElement('span');
    right.className = 'agent-usage-history-val';
    right.textContent = row.value;
    line.append(left, right);
    card.append(line);
  }
  return card;
}

export function renderUsageHistoryView(
  container: HTMLElement,
  data: UsageHistoryResponse | null,
  loading: boolean,
  error: string,
  days: number,
  onChangeDays: (nextDays: number) => void,
  text: UsageViewText,
): void {
  const fragment = document.createDocumentFragment();

  const controls = document.createElement('div');
  controls.className = 'agent-usage-history-controls';
  for (const optionDays of [7, 30, 90]) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'agent-usage-period-btn';
    btn.dataset.active = String(days === optionDays);
    btn.textContent = `${optionDays}d`;
    btn.addEventListener('click', () => {
      onChangeDays(optionDays);
    });
    controls.append(btn);
  }
  fragment.append(controls);

  if (loading && !data) {
    fragment.append(createSkeletonCard());
    container.replaceChildren(fragment);
    return;
  }

  if (error) {
    const err = document.createElement('section');
    err.className = 'agent-usage-card agent-usage-empty';
    err.textContent = error;
    fragment.append(err);
    container.replaceChildren(fragment);
    return;
  }

  if (!data || data.period.recordCount === 0) {
    const empty = document.createElement('section');
    empty.className = 'agent-usage-card agent-usage-empty';
    const title = document.createElement('span');
    title.className = 'agent-usage-card-title';
    title.textContent = text('historyEmptyTitle');
    const body = document.createElement('span');
    body.className = 'agent-usage-empty-text';
    body.textContent = text('historyEmptyBody');
    empty.append(title, body);
    fragment.append(empty);
    container.replaceChildren(fragment);
    return;
  }

  const summaryGrid = document.createElement('div');
  summaryGrid.className = 'agent-usage-metrics';
  const summaryCards = [
    { label: text('historyToday'), totals: data.today },
    { label: text('history7d'), totals: data.last7Days },
    { label: `${days}d`, totals: data.period },
  ];
  for (const item of summaryCards) {
    const tile = document.createElement('div');
    tile.className = 'agent-usage-metric-tile';
    const label = document.createElement('span');
    label.className = 'agent-usage-metric-label';
    label.textContent = item.label;
    const value = document.createElement('strong');
    value.className = 'agent-usage-metric-value';
    value.textContent = formatUsd(item.totals.costUsd, item.totals.hasEstimatedCost);
    const sub = document.createElement('span');
    sub.className = 'agent-usage-history-sub';
    sub.textContent = `${formatCompactTokens(item.totals.totalTokens)} tok Â· ${item.totals.sessionCount}s`;
    tile.append(label, value, sub);
    summaryGrid.append(tile);
  }
  fragment.append(summaryGrid);

  const recentDays = data.daily.slice(-Math.min(days, 30));
  const maxTokens = Math.max(1, ...recentDays.map((d) => d.totalTokens));
  const chartCard = document.createElement('section');
  chartCard.className = 'agent-usage-card';
  const chartTitle = document.createElement('span');
  chartTitle.className = 'agent-usage-card-title';
  chartTitle.textContent = text('historyDaily');
  const chart = document.createElement('div');
  chart.className = 'agent-usage-daily-chart';
  for (const bucket of recentDays) {
    const col = document.createElement('div');
    col.className = 'agent-usage-daily-col';
    col.title = `${bucket.date}: ${formatNumber(bucket.totalTokens)} tok Â· ${formatUsd(bucket.costUsd)}`;
    const bar = document.createElement('div');
    bar.className = 'agent-usage-daily-bar';
    const heightPct =
      bucket.totalTokens > 0 ? Math.max(8, Math.round((bucket.totalTokens / maxTokens) * 100)) : 2;
    bar.style.height = `${heightPct}%`;
    bar.dataset.empty = String(bucket.totalTokens === 0);
    col.append(bar);
    chart.append(col);
  }
  chartCard.append(chartTitle, chart);
  fragment.append(chartCard);

  const byHarnessCard = createHistoryListCard(
    text('historyByHarness'),
    data.byProvider.map((row) => ({
      label: `${row.label} (${row.sessionCount})`,
      value: `${formatCompactTokens(row.totalTokens)} Â· ${formatUsd(row.costUsd, row.hasEstimatedCost)}`,
    })),
  );
  if (byHarnessCard) fragment.append(byHarnessCard);

  const byModelCard = createHistoryListCard(
    text('historyByModel'),
    data.byModel.slice(0, 8).map((row) => ({
      label: row.label,
      title: row.provider ? `${row.provider} Â· ${row.label}` : row.label,
      value: `${formatCompactTokens(row.totalTokens)} Â· ${formatUsd(row.costUsd, row.hasEstimatedCost)}`,
    })),
  );
  if (byModelCard) fragment.append(byModelCard);

  const sessionsCard = createHistoryListCard(
    text('historySessions'),
    data.topSessions.slice(0, 8).map((s) => ({
      label: s.topic || s.model || s.provider,
      title: [s.provider, s.model, s.workingDirectory].filter(Boolean).join(' Â· '),
      value: `${formatCompactTokens(s.totalTokens)} Â· ${formatUsd(s.costUsd, s.costEstimated)}`,
    })),
  );
  if (sessionsCard) fragment.append(sessionsCard);

  container.replaceChildren(fragment);
}
