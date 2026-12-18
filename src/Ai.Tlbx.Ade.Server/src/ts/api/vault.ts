import { t } from '../modules/i18n';

export interface VaultSummary {
  name: string;
  description: string;
  tags: string[];
  fields: string[];
  binaryFields: string[];
}
export interface VaultEntry extends Omit<VaultSummary, 'fields'> {
  fields: Record<string, string>;
}

const label = (key: string): string => t('settings.vault.' + key);

export class VaultError extends Error {}
export function vaultFailure(reason: unknown): string {
  if (reason instanceof VaultError) return reason.message;
  return reason instanceof SyntaxError ? label('invalid') : t('connect.setup.requestFailed');
}

export async function vaultRequest<T>(
  action: string,
  signal: AbortSignal,
  data: object | string = {},
): Promise<T> {
  const response = await fetch('/api/vault/' + action, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    cache: 'no-store',
    body: typeof data === 'string' ? data : JSON.stringify(data),
    signal,
  });
  if (!response.ok) {
    const errors: Record<number, string> = {
      400: label('invalid'),
      401: label('passwordError'),
      403: label('passwordError'),
      409: t('fileBrowser.nameConflict'),
      429: label('retry'),
    };
    throw new VaultError(errors[response.status] ?? t('connect.setup.requestFailed'));
  }
  if (action === 'set' || action === 'delete') return undefined as T;
  return (await response.json()) as T;
}
