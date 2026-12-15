export interface LauncherBreadcrumbSegment {
  label: string;
  fullPath: string;
}

/**
 * Splits a Windows, UNC, or POSIX directory path into clickable breadcrumb segments.
 */
export function parsePathBreadcrumbs(rawPath: string): LauncherBreadcrumbSegment[] {
  const trimmed = rawPath.startsWith('/') ? rawPath : rawPath.trim();
  if (!trimmed) {
    return [];
  }

  // UNC path: \\server\share\dir
  if (trimmed.startsWith('\\\\')) {
    const parts = trimmed.slice(2).split('\\').filter(Boolean);
    if (parts.length < 2) {
      return [{ label: trimmed, fullPath: trimmed }];
    }
    const shareRoot = `\\\\${parts[0]}\\${parts[1]}`;
    const segments: LauncherBreadcrumbSegment[] = [{ label: shareRoot, fullPath: shareRoot }];
    let acc = shareRoot;
    for (let i = 2; i < parts.length; i += 1) {
      const part = parts[i];
      if (!part) continue;
      acc = `${acc}\\${part}`;
      segments.push({ label: part, fullPath: acc });
    }
    return segments;
  }

  // Windows drive path: C:\repos\tlbx-1 or C:
  const driveMatch = trimmed.match(/^([A-Za-z]:)(?:[\\/](.*))?$/);
  if (driveMatch?.[1]) {
    const drive = driveMatch[1].toUpperCase();
    const driveRoot = `${drive}\\`;
    const rest = (driveMatch[2] ?? '').split(/[\\/]+/).filter(Boolean);
    const segments: LauncherBreadcrumbSegment[] = [{ label: drive, fullPath: driveRoot }];
    let acc = drive;
    for (const part of rest) {
      acc = `${acc}\\${part}`;
      segments.push({ label: part, fullPath: acc });
    }
    return segments;
  }

  // POSIX path: /home/user/repos
  if (trimmed.startsWith('/')) {
    const parts = trimmed.split('/').filter(Boolean);
    const segments: LauncherBreadcrumbSegment[] = [{ label: '/', fullPath: '/' }];
    let acc = '';
    for (const part of parts) {
      acc = `${acc}/${part}`;
      segments.push({ label: part, fullPath: acc });
    }
    return segments;
  }

  return [{ label: trimmed, fullPath: trimmed }];
}

export function normalizeLauncherPathKey(path: string): string {
  const trimmed = path.startsWith('/') ? path : path.trim();
  if (!trimmed) {
    return '';
  }

  if (/^[A-Za-z]:[\\/]?$/.test(trimmed)) {
    return `${trimmed.charAt(0).toUpperCase()}:\\`;
  }

  if (trimmed === '/') {
    return '/';
  }

  if (trimmed.startsWith('/')) return trimmed.replace(/\/+$/, '') || '/';
  const stripped = trimmed.replace(/[\\/]+$/, '');
  return /^[A-Za-z]:|^\\\\/.test(stripped) ? stripped.replace(/\//g, '\\').toLowerCase() : stripped;
}

export function getLauncherPathLeafName(path: string): string {
  const parts = parsePathBreadcrumbs(path);
  const last = parts[parts.length - 1];
  if (!last) return path;
  return /^[A-Za-z]:$/.test(last.label) ? last.fullPath : last.label;
}

export function pastedAddress(raw: string): string | null {
  const value = raw.trim();
  if (!value || /[\r\n\0]/.test(value)) return null;
  const path = /^(["']).*\1$/.test(value) ? value.slice(1, -1) : value;
  return /^(?:[a-z]:(?:[\\/]|$)|\\\\|\/|~(?:[\\/]|$)|file:\/\/)/i.test(path) ? path : null;
}
