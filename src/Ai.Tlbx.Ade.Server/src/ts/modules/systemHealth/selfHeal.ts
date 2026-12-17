import type { Session } from '../../types';

export interface SelfHealHarnessSnapshot {
  profile: string;
  name: string;
  installed: boolean;
  installedVersion?: string | null;
  latestVersion?: string | null;
  updateAvailable: boolean;
  executablePath?: string | null;
  updateCommand?: string | null;
}

export interface SelfHealContext {
  profile: string;
  harnessName: string;
  beforeVersion?: string | null | undefined;
  afterVersion?: string | null | undefined;
  latestVersion?: string | null | undefined;
  executablePath?: string | null | undefined;
  updateCommand?: string | null | undefined;
  message: string;
  output?: string | null | undefined;
  workspace?: string | null | undefined;
  reason: 'failed' | 'version_unchanged';
}

const KNOWN_AGENT_PROFILES = new Set([
  'antigravity',
  'codex',
  'claude',
  'copilot',
  'grok',
  'opencode',
]);

function normalizeAgentProfile(raw: string | null | undefined): string | null {
  const cleaned = raw?.trim().toLowerCase();
  if (!cleaned) return null;
  if (cleaned === 'claude-code') return 'claude';
  return KNOWN_AGENT_PROFILES.has(cleaned) ? cleaned : null;
}

export function didUpdateLeaveVersionUnchanged(args: {
  backendFlag?: boolean | undefined;
  beforeVersion?: string | null | undefined;
  afterVersion?: string | null | undefined;
  afterUpdateAvailable?: boolean | undefined;
}): boolean {
  if (args.backendFlag) return true;
  if (!args.afterUpdateAvailable) return false;
  const before = args.beforeVersion?.trim().toLowerCase();
  const after = args.afterVersion?.trim().toLowerCase();
  return Boolean(before && after && before === after);
}

function resolveSessionAgentProfile(session: Session): string | null {
  return (
    normalizeAgentProfile(session.profileHint) ??
    normalizeAgentProfile(session.surface) ??
    normalizeAgentProfile(session.foregroundName)
  );
}

export function resolveLastUsedAgentProfile(
  sessions: Record<string, Session>,
  activeSessionId: string | null,
  harnesses: SelfHealHarnessSnapshot[],
): string {
  if (activeSessionId) {
    const active = sessions[activeSessionId];
    if (active?.appServerControlOnly) {
      const profile = resolveSessionAgentProfile(active);
      if (profile) return profile;
    }
  }

  const agentSessions = Object.values(sessions)
    .filter((s) => s.appServerControlOnly && resolveSessionAgentProfile(s) !== null)
    .sort((a, b) => {
      const aTime = Date.parse(a.createdAt || '') || 0;
      const bTime = Date.parse(b.createdAt || '') || 0;
      return bTime - aTime;
    });

  for (const session of agentSessions) {
    const profile = resolveSessionAgentProfile(session);
    if (profile) return profile;
  }

  for (const preferred of ['antigravity', 'codex', 'claude', 'copilot', 'grok', 'opencode']) {
    const match = harnesses.find(
      (h) => h.installed && normalizeAgentProfile(h.profile) === preferred,
    );
    if (match) return preferred;
  }

  return 'codex';
}

function formatVersion(version: string | null | undefined): string {
  const trimmed = version?.trim();
  if (!trimmed) return 'unbekannt';
  return trimmed.startsWith('v') ? trimmed : `v${trimmed}`;
}

export function buildSelfHealPrompt(ctx: SelfHealContext): string {
  const fromVer = formatVersion(ctx.beforeVersion);
  const afterVer = formatVersion(ctx.afterVersion);
  const targetVer = formatVersion(ctx.latestVersion);
  const headline =
    ctx.reason === 'version_unchanged'
      ? `Das Update von ${ctx.harnessName} (${fromVer} -> ${targetVer}) lief zwar durch, aber die installierte Version ist danach immer noch ${afterVer}.`
      : `Das Update von ${ctx.harnessName} (${fromVer} -> ${targetVer}) ist fehlgeschlagen.`;

  const details: string[] = [
    headline,
    'Finde heraus, warum es nicht funktioniert (z. B. falscher PATH/Prefix, mehrfache Installationen, Berechtigungen, Cache oder Lock) und repariere es so, dass danach die aktuelle Version aktiv ist. Verifiziere das Ergebnis am Ende über die Binary-Version.',
    '',
    'Fehlerdetails:',
    `- Harness: ${ctx.harnessName} (${ctx.profile})`,
    `- Version vorher: ${fromVer}`,
    `- Version nachher: ${afterVer}`,
    `- Erwartete Version: ${targetVer}`,
  ];

  if (ctx.executablePath) {
    details.push(`- Binary-Pfad: ${ctx.executablePath}`);
  }
  if (ctx.updateCommand) {
    details.push(`- Update-Befehl: ${ctx.updateCommand}`);
  }
  if (ctx.workspace) {
    details.push(`- Workspace: ${ctx.workspace}`);
  }
  details.push(`- Meldung: ${ctx.message}`);

  const logTail = ctx.output?.trim();
  if (logTail) {
    details.push('', 'Log-Ausgabe:', '```', logTail.slice(-1500), '```');
  }

  return details.join('\n');
}
