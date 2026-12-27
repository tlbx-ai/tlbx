import { t } from './i18n';

export type SessionSurfaceMode = 'terminal' | 'agent';
export type SessionAgentProfile =
  | 'codex'
  | 'claude'
  | 'claude-cloud'
  | 'grok'
  | 'antigravity'
  | 'copilot'
  | 'gemini'
  | 'opencode'
  | null;

export interface SessionSurfaceLike {
  appServerControlOnly?: boolean | null;
  profileHint?: string | null;
  supervisor?: {
    profile?: string | null;
  } | null;
}

export function normalizeAgentProfile(profile: string | null | undefined): SessionAgentProfile {
  const normalized = profile?.trim().toLowerCase();
  if (
    normalized === 'codex' ||
    normalized === 'claude' ||
    normalized === 'claude-cloud' ||
    normalized === 'grok' ||
    normalized === 'antigravity' ||
    normalized === 'copilot' ||
    normalized === 'gemini' ||
    normalized === 'opencode'
  ) {
    return normalized;
  }
  return null;
}

export function resolveSessionAgentProfile(
  session: SessionSurfaceLike | null | undefined,
): SessionAgentProfile {
  return normalizeAgentProfile(session?.profileHint ?? session?.supervisor?.profile);
}

export function isAgentSurfaceSession(session: SessionSurfaceLike | null | undefined): boolean {
  return session?.appServerControlOnly === true;
}

export function resolveSessionSurfaceMode(
  session: SessionSurfaceLike | null | undefined,
): SessionSurfaceMode {
  return isAgentSurfaceSession(session) ? 'agent' : 'terminal';
}

export function getAgentSurfaceLabel(session: SessionSurfaceLike | null | undefined): string {
  const profile = resolveSessionAgentProfile(session);
  if (profile === 'codex') {
    return t('sessionLauncher.codexTitle');
  }

  if (profile === 'claude') {
    return t('sessionLauncher.claudeTitle');
  }

  if (profile === 'claude-cloud') {
    return 'Claude Cloud';
  }

  if (profile === 'grok') {
    return 'Grok';
  }

  if (profile === 'antigravity') {
    return 'Antigravity';
  }

  if (profile === 'copilot') {
    return 'Copilot';
  }

  if (profile === 'gemini') {
    return 'Gemini';
  }

  if (profile === 'opencode') {
    return 'OpenCode';
  }

  return t('sessionTabs.agent');
}

export function getPrimarySurfaceLabel(session: SessionSurfaceLike | null | undefined): string {
  return resolveSessionSurfaceMode(session) === 'agent'
    ? getAgentSurfaceLabel(session)
    : t('session.terminal');
}

export function getSessionHarnessChipLabel(session: SessionSurfaceLike | null | undefined): string {
  if (!isAgentSurfaceSession(session)) {
    return 'TRM';
  }
  const profile = resolveSessionAgentProfile(session);
  switch (profile) {
    case 'antigravity':
      return 'AGY';
    case 'codex':
      return 'CODEX';
    case 'claude':
      return 'CLAUDE';
    case 'claude-cloud':
      return 'CLAUDE CLOUD';
    case 'grok':
      return 'GROK';
    case 'copilot':
      return 'COPILOT';
    case 'gemini':
      return 'GEMINI';
    case 'opencode':
      return 'OPENCODE';
    case null:
    default:
      return 'ACP';
  }
}
