import type { AppServerControlQuickSettingsOption } from '../../api/types';
import {
  getAppServerControlQuickSettingsDraft,
  getAppServerControlQuickSettingsEffective,
} from '../appServerControl/quickSettings';
import { getCurrentLocale, t } from '../i18n';
import type {
  AppServerControlHistoryEntry,
  AppServerControlRuntimeStatsSummary,
  SessionAppServerControlViewState,
} from './types';

const turnModelsBySession = new Map<string, Map<string, string>>();

function recordCurrentTurnModel(
  sessionId: string,
  state: SessionAppServerControlViewState | undefined,
): void {
  const turnId = state?.snapshot?.currentTurn.turnId?.trim();
  const model = state?.snapshot?.currentTurn.model?.trim();
  if (!sessionId || !turnId || !model) return;
  let sessionMap = turnModelsBySession.get(sessionId);
  if (!sessionMap) {
    sessionMap = new Map();
    turnModelsBySession.set(sessionId, sessionMap);
  }
  sessionMap.set(turnId, model);
  if (sessionMap.size > 128) {
    const oldest = sessionMap.keys().next().value;
    if (oldest !== undefined) sessionMap.delete(oldest);
  }
}

export function formatModelDisplayLabel(
  rawModel: string | null | undefined,
  catalogOptions?: readonly AppServerControlQuickSettingsOption[] | null,
): string {
  const value = rawModel?.trim();
  if (!value) return '';
  const lower = value.toLowerCase();
  const match = catalogOptions?.find((opt) => opt.value.trim().toLowerCase() === lower);
  if (match?.label.trim()) return match.label.trim();
  if (/[A-Z]/.test(value) && value.includes(' ')) return value;
  const gptMatch = value.match(/^gpt-(.+)$/i);
  if (gptMatch?.[1]) {
    const suffix = gptMatch[1]
      .split('-')
      .map((part) => (/^\d/.test(part) ? part : part.charAt(0).toUpperCase() + part.slice(1)))
      .join(' ');
    return `GPT-${suffix}`;
  }
  if (/^(?:gemini|claude|grok|o\d|sonnet|opus|haiku)-/i.test(value)) {
    return value
      .split('-')
      .map((part) => (/^\d/.test(part) ? part : part.charAt(0).toUpperCase() + part.slice(1)))
      .join(' ');
  }
  return value;
}

function readCachedTurnModel(sessionId: string, turnId: string | undefined): string | undefined {
  if (!sessionId || !turnId) return undefined;
  return turnModelsBySession.get(sessionId)?.get(turnId);
}

function readQuickSettingsFallback(sessionId: string): {
  model: string | null | undefined;
  catalog: readonly AppServerControlQuickSettingsOption[] | undefined;
} {
  if (!sessionId) return { model: undefined, catalog: undefined };
  const effective = getAppServerControlQuickSettingsEffective(sessionId);
  const draft = getAppServerControlQuickSettingsDraft(sessionId);
  return {
    model: effective.model ?? draft.model,
    catalog: effective.modelOptions ?? draft.modelOptions,
  };
}

function resolveRawSessionModel(
  turnId: string | undefined,
  state: SessionAppServerControlViewState | undefined,
  sessionId: string,
): {
  rawModel: string | null;
  catalog: readonly AppServerControlQuickSettingsOption[] | undefined;
} {
  const snapshot = state?.snapshot;
  const fallback = readQuickSettingsFallback(sessionId);
  const candidates = [
    readCachedTurnModel(sessionId, turnId),
    snapshot?.currentTurn.model,
    snapshot?.quickSettings.model,
    fallback.model,
  ];
  const rawModel = candidates.find((item): item is string => Boolean(item?.trim())) ?? null;
  const catalog = snapshot?.quickSettings.modelOptions ?? fallback.catalog;
  return { rawModel, catalog };
}

export function resolveTurnModelDisplayLabel(
  entry: Pick<AppServerControlHistoryEntry, 'kind' | 'sourceTurnId'>,
  state: SessionAppServerControlViewState | undefined,
  sessionId: string,
): string {
  if (entry.kind !== 'user' && entry.kind !== 'assistant') return '';
  recordCurrentTurnModel(sessionId, state);
  const { rawModel, catalog } = resolveRawSessionModel(
    entry.sourceTurnId?.trim(),
    state,
    sessionId,
  );
  return formatModelDisplayLabel(rawModel, catalog);
}

function appServerControlText(key: string, fallback: string): string {
  const translated = t(key);
  return !translated || translated === key ? fallback : translated;
}

function appServerControlFormat(
  key: string,
  fallback: string,
  replacements: Record<string, string | number>,
): string {
  return Object.entries(replacements).reduce(
    (text, [name, value]) => text.split(`{${name}}`).join(String(value)),
    appServerControlText(key, fallback),
  );
}

export function formatTokenCount(value: number): string {
  if (value >= 1000) {
    const compact = (value / 1000).toFixed(value >= 100000 ? 0 : 1);
    return `${compact.replace(/\.0$/, '')}k`;
  }

  return String(value);
}

export function formatPercent(value: number | null): string {
  return value === null ? '--' : `${Math.round(value)}%`;
}

function formatTokenWindowPercent(usedTokens: number, windowTokenLimit: number): string {
  if (windowTokenLimit <= 0) {
    return '--';
  }

  const percent = (usedTokens / windowTokenLimit) * 100;
  if (!Number.isFinite(percent)) {
    return '--';
  }

  return percent >= 10 ? `${Math.round(percent)}%` : `${percent.toFixed(1).replace(/\.0$/, '')}%`;
}

function formatTokenWindowCompact(stats: AppServerControlRuntimeStatsSummary): string {
  if (stats.windowTokenLimit === null) {
    return '--';
  }

  if (stats.windowUsedTokens === null) {
    return appServerControlFormat('appServerControl.usage.window', 'Window {limit}', {
      limit: formatTokenCount(stats.windowTokenLimit),
    });
  }

  return appServerControlFormat('appServerControl.usage.windowOf', '{percent} of {limit}', {
    percent: formatTokenWindowPercent(stats.windowUsedTokens, stats.windowTokenLimit),
    limit: formatTokenCount(stats.windowTokenLimit),
  });
}

function formatTokenWindowDetail(stats: AppServerControlRuntimeStatsSummary): string {
  if (stats.windowTokenLimit === null) {
    return appServerControlFormat('appServerControl.usage.window', 'Window {limit}', {
      limit: '--',
    });
  }

  if (stats.windowUsedTokens === null) {
    return appServerControlFormat('appServerControl.usage.window', 'Window {limit}', {
      limit: formatTokenCount(stats.windowTokenLimit),
    });
  }

  return appServerControlFormat(
    'appServerControl.usage.contextDetail',
    'Context {percent} of {limit} ({used} used)',
    {
      percent: formatTokenWindowPercent(stats.windowUsedTokens, stats.windowTokenLimit),
      limit: formatTokenCount(stats.windowTokenLimit),
      used: formatTokenCount(stats.windowUsedTokens),
    },
  );
}

export function buildRuntimeStatLabels(
  stats: AppServerControlRuntimeStatsSummary,
  detail: boolean,
): string[] {
  const labels: string[] = [];
  if (stats.windowTokenLimit !== null) {
    labels.push(detail ? formatTokenWindowDetail(stats) : formatTokenWindowCompact(stats));
  }
  if (stats.accumulatedInputTokens !== null) {
    const label = detail
      ? appServerControlText('appServerControl.usage.sessionIn', 'Session in')
      : appServerControlText('appServerControl.usage.inShort', 'in');
    labels.push(`${label} ${formatTokenCount(stats.accumulatedInputTokens)}`);
  }
  if (stats.accumulatedOutputTokens !== null) {
    const label = detail
      ? appServerControlText('appServerControl.usage.sessionOut', 'Session out')
      : appServerControlText('appServerControl.usage.outShort', 'out');
    labels.push(`${label} ${formatTokenCount(stats.accumulatedOutputTokens)}`);
  }
  if (stats.costAmount !== undefined && stats.costCurrency) {
    const amount = new Intl.NumberFormat(getCurrentLocale() || undefined, {
      maximumSignificantDigits: 6,
    }).format(stats.costAmount);
    labels.push(
      `${appServerControlText('appServerControl.usage.cost', 'Session cost')} ${amount} ${stats.costCurrency}`,
    );
  }
  return labels;
}

export function anchorDisclosureToggleInViewport(
  details: HTMLDetailsElement,
  summary: HTMLElement,
  unpinAutoScroll: () => void,
  performMutation: () => void,
): void {
  unpinAutoScroll();
  const viewport = details.closest<HTMLElement>('.agent-history-viewport');
  const summaryTopBefore = viewport ? summary.getBoundingClientRect().top : null;
  performMutation();
  if (!viewport || summaryTopBefore == null) {
    return;
  }
  const restoreAnchor = () => {
    if (!details.isConnected || !viewport.isConnected) return;
    const drift = summary.getBoundingClientRect().top - summaryTopBefore;
    if (Math.abs(drift) > 1) {
      const maxScrollTop = Math.max(0, viewport.scrollHeight - viewport.clientHeight);
      viewport.scrollTop = Math.max(0, Math.min(maxScrollTop, viewport.scrollTop + drift));
    }
  };
  restoreAnchor();
  if (typeof requestAnimationFrame === 'function') {
    requestAnimationFrame(restoreAnchor);
  }
}
