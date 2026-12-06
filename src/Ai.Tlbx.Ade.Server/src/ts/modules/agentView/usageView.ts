import type { AppServerControlUsageLimit, AppServerControlUsageSummary } from '../../api/types';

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
  return new Intl.NumberFormat().format(value);
}

function formatPercent(value: number): string {
  return Number.isInteger(value) ? `${value.toFixed(0)}%` : `${value.toFixed(1)}%`;
}

function formatRelativeDuration(isoDate: string): { relative: string; absolute: string } {
  const targetMs = Date.parse(isoDate);
  if (!Number.isFinite(targetMs)) return { relative: '', absolute: isoDate };
  const absolute = new Intl.DateTimeFormat(undefined, {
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
  const separator = ' · ';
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
    windowLabel: raw || duration || limit.id,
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
  label.textContent = bucket.windowLabel;
  const pct = document.createElement('span');
  pct.className = 'agent-usage-bucket-pct';
  pct.dataset.tone = bucket.tone;
  pct.textContent =
    bucket.remainingPercent == null ? text('notReported') : formatPercent(bucket.remainingPercent);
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
    left.textContent = relative ? `${text('resets')} · ${relative}` : text('resets');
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
  const ratio = `${used != null ? formatNumber(used) : '—'} / ${total != null ? formatNumber(total) : '—'}`;
  value.textContent = pct == null ? ratio : `${ratio} · ${pct}%`;
  head.append(label, value);

  const track = document.createElement('div');
  track.className = 'agent-usage-bar-track';
  const fill = document.createElement('div');
  fill.className = 'agent-usage-bar-fill';
  fill.dataset.tone = tone;
  fill.style.width = `${pct ?? 0}%`;
  track.append(fill);

  card.append(head, track);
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
    const formatted = new Intl.NumberFormat(undefined, { maximumSignificantDigits: 5 }).format(
      usage.costAmount,
    );
    items.push({ label: text('cost'), value: `${formatted} ${usage.costCurrency}` });
  }
  if (items.length === 0) return null;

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

export function renderUsageView(
  container: HTMLElement,
  usage: AppServerControlUsageSummary | null | undefined,
  refreshing: boolean,
  error: string,
  text: UsageViewText,
): void {
  const data = usage ?? {};
  const fragment = document.createDocumentFragment();

  const accountSummary = [data.accountLabel, data.accountPlan].filter(Boolean).join(' · ');
  if (accountSummary) {
    const pill = document.createElement('div');
    pill.className = 'agent-usage-account';
    pill.textContent = accountSummary;
    fragment.append(pill);
  }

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

  const contextCard = createContextCard(data, text);
  if (contextCard) fragment.append(contextCard);

  const metricsGrid = createMetricsGrid(data, text);
  if (metricsGrid) fragment.append(metricsGrid);

  container.replaceChildren(fragment);
}
