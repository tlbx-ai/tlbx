import { isNativeWorkspace } from '../nativeWorkspace';
import { getAppServerControlQuickSettingsDraft } from './quickSettings';
import { getSession } from '../../stores';
import { showConfirm } from '../../utils/dialog';
import { t } from '../i18n';

const CONSENT_STORAGE_KEY = 'tlbx:native-ai-consent:v1';
const PERSISTENT_GRANT_VALUE = 'always';

const grants = new Set<string>();
const pending = new Map<string, Promise<boolean>>();
let generation = 0;
export const REVOKE_NATIVE_AI_CONSENT = 'tlbx:revoke-ai-consent';

function readPersistentGrant(): boolean {
  try {
    return (
      typeof localStorage !== 'undefined' &&
      localStorage.getItem(CONSENT_STORAGE_KEY) === PERSISTENT_GRANT_VALUE
    );
  } catch {
    return false;
  }
}

function writePersistentGrant(): void {
  try {
    if (typeof localStorage !== 'undefined') {
      localStorage.setItem(CONSENT_STORAGE_KEY, PERSISTENT_GRANT_VALUE);
    }
  } catch {
    // Best-effort persistence; in-memory grant still applies for the current document.
  }
}

function clearPersistentGrant(): void {
  try {
    if (typeof localStorage !== 'undefined') {
      localStorage.removeItem(CONSENT_STORAGE_KEY);
    }
  } catch {
    // Ignore storage failures during revocation.
  }
}

if (typeof window !== 'undefined') {
  if (isNativeWorkspace()) document.documentElement.dataset.tlbxConsent = '1';
  window.addEventListener(REVOKE_NATIVE_AI_CONSENT, (event) => {
    event.preventDefault();
    generation++;
    grants.clear();
    clearPersistentGrant();
  });
}

const agents: Readonly<Record<string, string>> = {
  codex: 'OpenAI Codex',
  claude: 'Anthropic Claude',
  'claude-cloud': 'Anthropic Claude Cloud',
  grok: 'xAI Grok',
  gemini: 'Google Gemini',
  antigravity: 'Google Antigravity',
  copilot: 'GitHub Copilot',
};

async function ask(purpose: 'agent' | 'voice' | 'transcription', provider: string): Promise<void> {
  if (grants.has(PERSISTENT_GRANT_VALUE) || readPersistentGrant()) {
    grants.add(PERSISTENT_GRANT_VALUE);
    return;
  }
  const revision = generation;
  let prompt = pending.get(PERSISTENT_GRANT_VALUE);
  if (!prompt) {
    const body =
      t(`iosConsent.${purpose}`).replace('{provider}', () => provider) +
      '\n\n' +
      t('iosConsent.rememberForever');
    prompt = showConfirm(body, {
      title: t('iosConsent.title'),
      explicitConsent: true,
      confirmLabel: t('iosConsent.allowAlways'),
    }).finally(() => pending.delete(PERSISTENT_GRANT_VALUE));
    pending.set(PERSISTENT_GRANT_VALUE, prompt);
  }
  if (!(await prompt) || revision !== generation) {
    throw new Error(t('appServerControl.request.cancelled'));
  }
  grants.add(PERSISTENT_GRANT_VALUE);
  writePersistentGrant();
}

export async function requireNativeProviderConsent(
  profile?: string | null,
  model?: string | null,
): Promise<void> {
  if (!isNativeWorkspace()) return;
  const id = profile?.trim().toLowerCase();
  if (id === 'terminal') return ask('agent', t('iosConsent.configured'));
  const known = id && Object.prototype.hasOwnProperty.call(agents, id) ? agents[id] : undefined;
  const provider = known ?? [id, model].filter(Boolean).join(' · ');
  await ask('agent', provider || t('iosConsent.configured'));
}

export async function requireNativeAgentConsent(sessionId: string): Promise<void> {
  if (!isNativeWorkspace()) return;
  const session = getSession(sessionId);
  if (session?.appServerControlOnly === false) return;
  const profile = session?.profileHint;
  const model = getAppServerControlQuickSettingsDraft(sessionId).model;
  await requireNativeProviderConsent(profile, model);
  if (
    getSession(sessionId)?.profileHint !== profile ||
    getAppServerControlQuickSettingsDraft(sessionId).model !== model
  ) {
    throw new Error(t('smartInput.richTargetChanged'));
  }
}

export async function requireNativeAudioConsent(worker?: string): Promise<void> {
  if (!isNativeWorkspace()) return;
  const provider = worker && worker !== 'openai' ? 'OpenAI + ' + worker : 'OpenAI';
  await ask(worker ? 'voice' : 'transcription', provider);
}
