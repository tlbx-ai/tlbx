function encodeFilePathSegments(path: string): string {
  return path
    .split('/')
    .map((segment) => encodeURIComponent(segment))
    .join('/');
}

export function normalizeUrl(raw: string): string {
  let value = raw.trim();
  if (
    value.length >= 2 &&
    ((value.startsWith('"') && value.endsWith('"')) ||
      (value.startsWith("'") && value.endsWith("'")))
  ) {
    value = value.slice(1, -1).trim();
  }

  // Normalize existing file:// URLs (handle Windows backslashes / raw spaces).
  if (/^file:\/\//i.test(value)) {
    const rest = value.slice('file://'.length).replace(/\\/g, '/');
    return `file://${rest.replace(/ /g, '%20')}`;
  }

  // Auto-convert Windows drive paths (e.g. C:\Users\...\page.html or C:/Users/.../page.html).
  if (/^[A-Za-z]:[\\/]/.test(value)) {
    const normalized = value.replace(/\\/g, '/');
    const drive = normalized.slice(0, 2);
    const rest = normalized.slice(3);
    return `file:///${drive}/${encodeFilePathSegments(rest)}`;
  }

  // Auto-convert Unix absolute paths (e.g. /Users/.../page.html or /home/.../page.html).
  if (value.startsWith('/') && !value.startsWith('//')) {
    return `file:///${encodeFilePathSegments(value.slice(1))}`;
  }

  if (!value.includes('://')) {
    const isLocal =
      value.startsWith('localhost') || value.startsWith('127.0.0.1') || value.startsWith('[::1]');
    return `${isLocal ? 'http://' : 'https://'}${value}`;
  }
  return value;
}

export function decodeScreenshotDataUrl(dataUrl: string): Blob | null {
  const commaIndex = dataUrl.indexOf(',');
  if (commaIndex < 0) {
    return null;
  }

  const meta = dataUrl.slice(0, commaIndex);
  const mime = /^data:([^;]+)/.exec(meta)?.[1] ?? 'image/png';
  try {
    const binary = atob(dataUrl.slice(commaIndex + 1));
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) {
      bytes[i] = binary.charCodeAt(i);
    }
    return new Blob([bytes], { type: mime });
  } catch {
    return null;
  }
}
