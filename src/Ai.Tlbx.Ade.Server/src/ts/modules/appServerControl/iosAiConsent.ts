import { getAppServerControlQuickSettingsDraft } from './quickSettings';
import { getSession } from '../../stores';
import { showConfirm } from '../../utils/dialog';
import { t } from '../i18n';

// A grant belongs to this workspace document. Never persist it in localStorage:
// different connected machines can share the same Link workspace origin.
const grants = new Set<string>();
const pending = new Map<string, Promise<boolean>>();
let generation = 0;
export const REVOKE_IOS_AI_CONSENT = 'tlbx:revoke-ai-consent';

function isIosWorkspace(): boolean {
  return typeof document !== 'undefined' && document.documentElement.dataset.tlbxIos === '1';
}

if (typeof window !== 'undefined') {
  if (isIosWorkspace()) document.documentElement.dataset.tlbxConsent = '1';
  window.addEventListener(REVOKE_IOS_AI_CONSENT, (event) => {
    event.preventDefault();
    generation++;
    grants.clear();
  });
}

const agents: Readonly<Record<string, string>> = {
  codex: 'OpenAI Codex',
  claude: 'Anthropic Claude',
  grok: 'xAI Grok',
  gemini: 'Google Gemini',
  antigravity: 'Google Antigravity',
  copilot: 'GitHub Copilot',
};

async function ask(
  purpose: 'agent' | 'voice' | 'transcription',
  provider: string,
  remember: boolean,
): Promise<void> {
  const key = JSON.stringify([purpose, provider]);
  if (grants.has(key)) return;
  const revision = generation;
  let prompt = pending.get(key);
  if (!prompt) {
    prompt = showConfirm(
      t(`iosConsent.${purpose}`).replace('{provider}', () => provider),
      {
        title: t('iosConsent.title'),
        explicitConsent: true,
        confirmLabel: t('iosConsent.allow'),
      },
    ).finally(() => pending.delete(key));
    pending.set(key, prompt);
  }
  if (!(await prompt) || revision !== generation) {
    throw new Error(t('appServerControl.request.cancelled'));
  }
  if (remember) grants.add(key);
}

export async function requireIosProviderConsent(
  profile?: string | null,
  model?: string | null,
): Promise<void> {
  if (!isIosWorkspace()) return;
  const id = profile?.trim().toLowerCase();
  if (id === 'terminal') return ask('agent', t('iosConsent.configured'), false);
  const known = id && Object.prototype.hasOwnProperty.call(agents, id) ? agents[id] : undefined;
  const provider = known ?? [id, model].filter(Boolean).join(' · ');
  // A free-form command has no stable destination to remember.
  await ask('agent', provider || t('iosConsent.configured'), Boolean(id));
}

export async function requireIosAgentConsent(sessionId: string): Promise<void> {
  if (!isIosWorkspace()) return;
  const session = getSession(sessionId);
  if (session?.appServerControlOnly === false) return;
  const profile = session?.profileHint;
  const model = getAppServerControlQuickSettingsDraft(sessionId).model;
  await requireIosProviderConsent(profile, model);
  if (
    getSession(sessionId)?.profileHint !== profile ||
    getAppServerControlQuickSettingsDraft(sessionId).model !== model
  ) {
    throw new Error(t('smartInput.richTargetChanged'));
  }
}

export async function requireIosAudioConsent(worker?: string): Promise<void> {
  if (!isIosWorkspace()) return;
  const provider = worker && worker !== 'openai' ? 'OpenAI + ' + worker : 'OpenAI';
  await ask(worker ? 'voice' : 'transcription', provider, true);
}
