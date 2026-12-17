export type GitRemoteProvider =
  'github' | 'gitlab' | 'forgejo' | 'gitea' | 'bitbucket' | 'azure' | 'generic';

export interface GitRemotePresentation {
  provider: GitRemoteProvider;
  providerLabel: string;
  href: string;
  displayLabel: string;
  host: string;
}

const PROVIDER_LABELS: Record<GitRemoteProvider, string> = {
  github: 'GitHub',
  gitlab: 'GitLab',
  forgejo: 'Forgejo',
  gitea: 'Gitea',
  bitbucket: 'Bitbucket',
  azure: 'Azure DevOps',
  generic: 'Git Remote',
};

const SVG_NS = 'http://www.w3.org/2000/svg';

export function detectGitRemoteProvider(hostname: string): GitRemoteProvider {
  const host = hostname.toLowerCase();
  if (host === 'github.com' || host.endsWith('.github.com') || host.startsWith('github.')) {
    return 'github';
  }
  if (host === 'gitlab.com' || host.endsWith('.gitlab.com') || host.includes('gitlab')) {
    return 'gitlab';
  }
  if (host === 'codeberg.org' || host.includes('forgejo')) {
    return 'forgejo';
  }
  if (host.includes('gitea')) {
    return 'gitea';
  }
  if (host === 'bitbucket.org' || host.endsWith('.bitbucket.org') || host.includes('bitbucket')) {
    return 'bitbucket';
  }
  if (host === 'dev.azure.com' || host.endsWith('.visualstudio.com')) {
    return 'azure';
  }
  return 'generic';
}

export function parseGitRemotePresentation(
  remoteUrl: string | null | undefined,
): GitRemotePresentation | null {
  if (!remoteUrl) return null;
  const trimmed = remoteUrl.trim();
  if (!trimmed) return null;

  let parsed: URL;
  try {
    parsed = new URL(trimmed);
  } catch {
    return null;
  }

  if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
    return null;
  }

  const host = parsed.hostname;
  if (!host) return null;

  const provider = detectGitRemoteProvider(host);
  const path = parsed.pathname.replace(/^\/+|\/+$/g, '').replace(/\.git$/i, '');

  let displayLabel: string;
  if (provider === 'azure') {
    const parts = path.split('/').filter(Boolean);
    const gitIdx = parts.indexOf('_git');
    if (gitIdx >= 1 && parts[gitIdx + 1]) {
      displayLabel = `${parts[0]}/${parts[gitIdx + 1]}`;
    } else {
      displayLabel = path || host;
    }
  } else if (provider === 'generic') {
    displayLabel = path ? `${host}/${path}` : host;
  } else {
    displayLabel = path || host;
  }

  return {
    provider,
    providerLabel: PROVIDER_LABELS[provider],
    href: parsed.toString(),
    displayLabel,
    host,
  };
}

function createSvgElement(
  viewBox: string,
  className: string,
  paths: Array<{ d: string; fill?: string; stroke?: string; strokeWidth?: string }>,
): SVGSVGElement {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('viewBox', viewBox);
  svg.setAttribute('class', className);
  svg.setAttribute('aria-hidden', 'true');
  for (const spec of paths) {
    const path = document.createElementNS(SVG_NS, 'path');
    path.setAttribute('d', spec.d);
    if (spec.fill) path.setAttribute('fill', spec.fill);
    if (spec.stroke) path.setAttribute('stroke', spec.stroke);
    if (spec.strokeWidth) path.setAttribute('stroke-width', spec.strokeWidth);
    svg.appendChild(path);
  }
  return svg;
}

export function createGitRemoteProviderIcon(provider: GitRemoteProvider): SVGSVGElement {
  switch (provider) {
    case 'github':
      return createSvgElement('0 0 16 16', 'git-remote-provider-icon', [
        {
          fill: 'currentColor',
          d: 'M8 0.5a7.5 7.5 0 0 0-2.37 14.62c.38.07.52-.16.52-.36v-1.27c-2.1.46-2.54-1.01-2.54-1.01-.34-.88-.84-1.11-.84-1.11-.69-.47.05-.46.05-.46.76.05 1.16.78 1.16.78.68 1.16 1.78.82 2.21.63.07-.49.26-.82.48-1.01-1.68-.19-3.44-.84-3.44-3.73 0-.82.29-1.5.78-2.02-.08-.19-.34-.96.07-2 0 0 .64-.2 2.08.77a7.2 7.2 0 0 1 3.78 0c1.44-.97 2.08-.77 2.08-.77.41 1.04.15 1.81.07 2 .49.52.78 1.2.78 2.02 0 2.9-1.76 3.54-3.45 3.72.27.24.51.7.51 1.41v2.09c0 .2.14.44.52.36A7.5 7.5 0 0 0 8 0.5Z',
        },
      ]);
    case 'gitlab':
      return createSvgElement('0 0 16 16', 'git-remote-provider-icon', [
        {
          fill: 'currentColor',
          d: 'M14.87 6.87 13.3 2.05a.42.42 0 0 0-.8 0l-1.56 4.82H5.06L3.5 2.05a.42.42 0 0 0-.8 0L1.13 6.87a.85.85 0 0 0 .31.95L8 12.6l6.56-4.78a.85.85 0 0 0 .31-.95Z',
        },
      ]);
    case 'forgejo':
      return createSvgElement('0 0 16 16', 'git-remote-provider-icon', [
        {
          fill: 'none',
          stroke: 'currentColor',
          strokeWidth: '1.6',
          d: 'M5 12.5V5.5M5 9.5c0-2 1.5-3 3.5-3H11M5 12.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3ZM5 2.5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3ZM11 5a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3Z',
        },
      ]);
    case 'gitea':
      return createSvgElement('0 0 16 16', 'git-remote-provider-icon', [
        {
          fill: 'currentColor',
          d: 'M3 4h8a1 1 0 0 1 1 1v.5h1.1a2.1 2.1 0 0 1 0 4.2H12v.3a3.5 3.5 0 0 1-3.5 3.5h-2A3.5 3.5 0 0 1 3 10V4Zm9 2.7v1.8h1a.9.9 0 0 0 0-1.8h-1Z',
        },
      ]);
    case 'bitbucket':
      return createSvgElement('0 0 16 16', 'git-remote-provider-icon', [
        {
          fill: 'currentColor',
          d: 'M1.8 2.2a.6.6 0 0 0-.59.7l1.75 10.4a.8.8 0 0 0 .79.67h8.5a.6.6 0 0 0 .59-.5l1.75-10.57a.6.6 0 0 0-.59-.7H1.8Zm7.95 7.9H6.25l-.73-3.8h4.96l-.73 3.8Z',
        },
      ]);
    case 'azure':
      return createSvgElement('0 0 16 16', 'git-remote-provider-icon', [
        {
          fill: 'currentColor',
          d: 'M14.5 3.6v8.8l-3.4 2.6-5.2-1.9v1.9L2.8 11l8.5.7V4.2l3.2-.6ZM11.1 1 5.6 4.4 2.1 6.3 1.5 10l2.2.8V7.1l7.4-3V1Z',
        },
      ]);
    case 'generic':
      return createSvgElement('0 0 16 16', 'git-remote-provider-icon', [
        {
          fill: 'none',
          stroke: 'currentColor',
          strokeWidth: '1.4',
          d: 'M8 1.5a6.5 6.5 0 1 0 0 13 6.5 6.5 0 0 0 0-13ZM1.8 8h12.4M8 1.5c1.8 1.9 2.7 4 2.7 6.5S9.8 12.6 8 14.5M8 1.5C6.2 3.4 5.3 5.5 5.3 8s.9 4.6 2.7 6.5',
        },
      ]);
  }
}

export function createExternalLinkIcon(): SVGSVGElement {
  return createSvgElement('0 0 12 12', 'git-remote-external-icon', [
    {
      fill: 'none',
      stroke: 'currentColor',
      strokeWidth: '1.4',
      d: 'M4.5 2.5h5v5M9.5 2.5 4 8M7.5 7.5v2h-5v-5h2',
    },
  ]);
}
