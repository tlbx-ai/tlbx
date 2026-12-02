import { getSession } from '../../stores';
import { getAgentSessionResumeCapability } from '../agentView/sessionTools';
import { isHubSessionId } from '../hub/runtime';
import type { ResumeProvider } from '../providerResume';

export interface AppServerControlResumeConversationArgs {
  sessionId: string;
  provider: ResumeProvider;
  providerLabel?: string | null;
  workingDirectory: string;
}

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
