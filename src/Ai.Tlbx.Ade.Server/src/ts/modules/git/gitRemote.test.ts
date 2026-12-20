import { describe, expect, it } from 'vitest';
import { detectGitRemoteProvider, parseGitRemotePresentation } from './gitRemote';

describe('gitRemote', () => {
  it('detects GitHub, GitLab, Forgejo, Gitea, Bitbucket, Azure DevOps, and generic hosts', () => {
    expect(detectGitRemoteProvider('github.com')).toBe('github');
    expect(detectGitRemoteProvider('gitlab.com')).toBe('gitlab');
    expect(detectGitRemoteProvider('gitlab.company.internal')).toBe('gitlab');
    expect(detectGitRemoteProvider('codeberg.org')).toBe('forgejo');
    expect(detectGitRemoteProvider('forgejo.example.org')).toBe('forgejo');
    expect(detectGitRemoteProvider('gitea.example.org')).toBe('gitea');
    expect(detectGitRemoteProvider('bitbucket.org')).toBe('bitbucket');
    expect(detectGitRemoteProvider('dev.azure.com')).toBe('azure');
    expect(detectGitRemoteProvider('git.example.de')).toBe('generic');
  });

  it('formats concise repository labels and rejects non-HTTP URLs', () => {
    const gh = parseGitRemotePresentation('https://github.com/tlbx-ai/tlbx');
    expect(gh).toEqual({
      provider: 'github',
      providerLabel: 'GitHub',
      href: 'https://github.com/tlbx-ai/tlbx',
      displayLabel: 'tlbx-ai/tlbx',
      host: 'github.com',
    });

    const selfHosted = parseGitRemotePresentation('https://git.example.de/team/app.git');
    expect(selfHosted?.provider).toBe('generic');
    expect(selfHosted?.displayLabel).toBe('git.example.de/team/app');

    const azure = parseGitRemotePresentation('https://dev.azure.com/myorg/myproj/_git/myrepo');
    expect(azure?.provider).toBe('azure');
    expect(azure?.displayLabel).toBe('myorg/myrepo');

    expect(parseGitRemotePresentation('javascript:alert(1)')).toBeNull();
    expect(parseGitRemotePresentation('file:///srv/git/repo')).toBeNull();
    expect(parseGitRemotePresentation('')).toBeNull();
  });
});
