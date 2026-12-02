import { getSession } from '../../stores';
import { getAgentSessionResumeCapability } from '../agentView/sessionTools';
import { isHubSessionId } from '../hub/runtime';
import { t } from '../i18n';
import type { ResumeProvider } from '../providerResume';

export interface AppServerControlResumeConversationArgs {
  sessionId: string;
  provider: ResumeProvider;
  providerLabel?: string | null;
  workingDirectory: string;
}

type AppServerControlResumeConversationHandler = (
  args: AppServerControlResumeConversationArgs,
) => void | Promise<void>;

function resolveSessionWorkingDirectory(session: ReturnType<typeof getSession>): string {
  return session?.workspacePath?.trim() || session?.currentDirectory?.trim() || '';
}

export function getAppServerControlResumeArgs(
  sessionId: string,
): AppServerControlResumeConversationArgs | null {
  const session = getSession(sessionId);
  const workingDirectory = resolveSessionWorkingDirectory(session);
  const normalizedProfile = session?.profileHint?.trim().toLowerCase() ?? '';
  if (
    isHubSessionId(sessionId) ||
    !session?.appServerControlOnly ||
    !workingDirectory ||
    !normalizedProfile
  ) {
    return null;
  }

  if (normalizedProfile === 'claude' || normalizedProfile === 'codex') {
    return { sessionId, provider: normalizedProfile, workingDirectory };
  }

  const capability = getAgentSessionResumeCapability(sessionId);
  if (!capability.supported) return null;
  return {
    sessionId,
    provider: normalizedProfile,
    providerLabel: capability.agentName,
    workingDirectory,
  };
}

export function createAppServerControlResumeButton(
  args: AppServerControlResumeConversationArgs,
  handler: AppServerControlResumeConversationHandler,
): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'smart-input-appServerControl-action smart-input-appServerControl-resume';
  button.textContent = t('smartInput.resume');
  const label =
    args.provider === 'claude'
      ? t('sessionLauncher.claudeTitle')
      : args.provider === 'codex'
        ? t('sessionLauncher.codexTitle')
        : args.providerLabel?.trim() || args.provider;
  button.title = `${t('smartInput.resumeConversation')} ${label}`;
  button.setAttribute('aria-label', button.title);
  button.addEventListener('click', () => {
    void handler(args);
  });
  return button;
}
