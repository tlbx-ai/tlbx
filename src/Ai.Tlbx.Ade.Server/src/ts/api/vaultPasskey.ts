import { VaultError } from './vault';
import { t } from '../modules/i18n';

export interface VaultPasskeyInfo {
  id: string;
  label: string;
  rpId: string;
  origin: string;
  createdAt: string;
  lastUsedAt: string | null;
}

export interface VaultPasskeyStatus {
  supported: boolean;
  available: boolean;
  rpId: string | null;
  credentials: VaultPasskeyInfo[];
  allCredentials: VaultPasskeyInfo[];
}

export interface VaultPasskeyAssertion {
  challengeId: string;
  credentialId: string;
  clientDataJson: string;
  authenticatorData: string;
  signature: string;
}

interface RegisterOptionsResponse {
  challengeId: string;
  challenge: string;
  rpId: string;
  rpName: string;
  userId: string;
  userName: string;
  userDisplayName: string;
  excludeCredentialIds: string[];
  timeoutMs: number;
}

interface AuthOptionsResponse {
  challengeId: string;
  challenge: string;
  rpId: string;
  allowCredentialIds: string[];
  timeoutMs: number;
}

const label = (key: string): string => t('settings.vault.' + key);

export function isBrowserPasskeySupported(): boolean {
  return (
    typeof window !== 'undefined' &&
    typeof window.PublicKeyCredential !== 'undefined' &&
    typeof navigator !== 'undefined' &&
    'credentials' in navigator &&
    typeof navigator.credentials.create === 'function' &&
    typeof navigator.credentials.get === 'function'
  );
}

export function getCurrentWebAuthnOrigin(): string {
  return typeof window !== 'undefined' ? window.location.origin : '';
}

export function defaultPasskeyLabel(): string {
  if (typeof navigator === 'undefined') return 'Passkey';
  const ua = navigator.userAgent || '';
  if (/Android/i.test(ua)) return 'Android Passkey';
  if (/iPhone|iPad|iPod/i.test(ua)) return 'Face ID / Touch ID';
  if (/Mac OS X|Macintosh/i.test(ua)) return 'Touch ID / Mac';
  if (/Windows/i.test(ua)) return 'Windows Hello';
  return 'Passkey';
}

function base64UrlToBuffer(value: string): ArrayBuffer {
  const padded = value.replace(/-/g, '+').replace(/_/g, '/');
  const padLen = (4 - (padded.length % 4)) % 4;
  const binary = atob(padded + '='.repeat(padLen));
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes.buffer;
}

function bufferToBase64Url(buffer: ArrayBuffer): string {
  const bytes = new Uint8Array(buffer);
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
}

async function passkeyPost<T>(path: string, body: object, signal: AbortSignal): Promise<T> {
  const response = await fetch('/api/vault/passkey/' + path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    cache: 'no-store',
    body: JSON.stringify(body),
    signal,
  });
  if (!response.ok) {
    const errors: Record<number, string> = {
      400: label('invalid'),
      401: label('passwordError'),
      403: label('passwordError'),
      404: label('passkeyFailed'),
      409: t('fileBrowser.nameConflict'),
      429: label('retry'),
    };
    throw new VaultError(errors[response.status] ?? t('connect.setup.requestFailed'));
  }
  if (response.status === 204) return undefined as T;
  return (await response.json()) as T;
}

function mapWebAuthnError(err: unknown): VaultError {
  if (err instanceof VaultError) return err;
  if (err instanceof DOMException) {
    if (err.name === 'NotAllowedError' || err.name === 'AbortError') {
      return new VaultError(label('passkeyCancelled'));
    }
    if (err.name === 'InvalidStateError') {
      return new VaultError(label('passkeyAlreadyRegistered'));
    }
  }
  return new VaultError(label('passkeyFailed'));
}

export async function getVaultPasskeyStatus(signal: AbortSignal): Promise<VaultPasskeyStatus> {
  const browserSupported = isBrowserPasskeySupported();
  try {
    const serverStatus = await passkeyPost<VaultPasskeyStatus>(
      'status',
      { origin: getCurrentWebAuthnOrigin() },
      signal,
    );
    return {
      ...serverStatus,
      supported: browserSupported && serverStatus.supported,
      available: browserSupported && serverStatus.supported && serverStatus.available,
    };
  } catch {
    return {
      supported: false,
      available: false,
      rpId: null,
      credentials: [],
      allCredentials: [],
    };
  }
}

export async function registerVaultPasskey(
  password: string,
  passkeyLabel: string,
  signal: AbortSignal,
): Promise<VaultPasskeyInfo> {
  if (!isBrowserPasskeySupported()) {
    throw new VaultError(label('passkeyUnsupported'));
  }
  const cleanLabel = passkeyLabel.trim() || defaultPasskeyLabel();
  const options = await passkeyPost<RegisterOptionsResponse>(
    'register/options',
    {
      password,
      origin: getCurrentWebAuthnOrigin(),
      label: cleanLabel,
    },
    signal,
  );

  let credential: Credential | null;
  try {
    credential = await navigator.credentials.create({
      signal,
      publicKey: {
        challenge: base64UrlToBuffer(options.challenge),
        rp: { id: options.rpId, name: options.rpName },
        user: {
          id: base64UrlToBuffer(options.userId),
          name: options.userName,
          displayName: options.userDisplayName,
        },
        pubKeyCredParams: [
          { type: 'public-key', alg: -7 },
          { type: 'public-key', alg: -257 },
        ],
        authenticatorSelection: {
          userVerification: 'required',
          residentKey: 'preferred',
        },
        excludeCredentials: options.excludeCredentialIds.map((id) => ({
          type: 'public-key',
          id: base64UrlToBuffer(id),
        })),
        timeout: options.timeoutMs,
        attestation: 'none',
      },
    });
  } catch (err) {
    throw mapWebAuthnError(err);
  }

  if (!(credential instanceof PublicKeyCredential)) {
    throw new VaultError(label('passkeyFailed'));
  }
  const response = credential.response as AuthenticatorAttestationResponse;
  return passkeyPost<VaultPasskeyInfo>(
    'register/verify',
    {
      challengeId: options.challengeId,
      credentialId: bufferToBase64Url(credential.rawId),
      clientDataJson: bufferToBase64Url(response.clientDataJSON),
      attestationObject: bufferToBase64Url(response.attestationObject),
      label: cleanLabel,
    },
    signal,
  );
}

export async function authenticateVaultPasskey(
  signal: AbortSignal,
): Promise<VaultPasskeyAssertion> {
  if (!isBrowserPasskeySupported()) {
    throw new VaultError(label('passkeyUnsupported'));
  }
  const options = await passkeyPost<AuthOptionsResponse>(
    'auth/options',
    { origin: getCurrentWebAuthnOrigin() },
    signal,
  );

  let credential: Credential | null;
  try {
    credential = await navigator.credentials.get({
      signal,
      publicKey: {
        challenge: base64UrlToBuffer(options.challenge),
        rpId: options.rpId,
        allowCredentials: options.allowCredentialIds.map((id) => ({
          type: 'public-key',
          id: base64UrlToBuffer(id),
        })),
        userVerification: 'required',
        timeout: options.timeoutMs,
      },
    });
  } catch (err) {
    throw mapWebAuthnError(err);
  }

  if (!(credential instanceof PublicKeyCredential)) {
    throw new VaultError(label('passkeyFailed'));
  }
  const response = credential.response as AuthenticatorAssertionResponse;
  return {
    challengeId: options.challengeId,
    credentialId: bufferToBase64Url(credential.rawId),
    clientDataJson: bufferToBase64Url(response.clientDataJSON),
    authenticatorData: bufferToBase64Url(response.authenticatorData),
    signature: bufferToBase64Url(response.signature),
  };
}

export async function deleteVaultPasskey(
  id: string,
  auth: { password?: string; passkey?: VaultPasskeyAssertion },
  signal: AbortSignal,
): Promise<void> {
  await passkeyPost<undefined>('delete', { id, ...auth }, signal);
}
