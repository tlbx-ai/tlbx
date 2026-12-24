/**
 * Login Page Module
 *
 * Handles login form submission and certificate TOFU display.
 */

import { login, getBootstrapLogin } from '../api/client';
import { t, initI18n } from './i18n';
import { wrapConnectWorkspaceUrl } from './web/connectPreview';

const AUTH_RETURN_URL_KEY = 'midterm-auth-return-url';

export async function initLoginPage(): Promise<void> {
  const form = document.getElementById('login-form') as HTMLFormElement | null;
  const passwordInput = document.getElementById('password') as HTMLInputElement | null;
  const errorDiv = document.getElementById('error-message');
  const loginBtn = document.getElementById('login-btn') as HTMLButtonElement | null;

  if (!form || !passwordInput || !errorDiv || !loginBtn) return;

  // The browser's TLS viewer shows the workspace origin on Link. The
  // loopback certificate is verified on the host, not by this browser.
  const viaLink = window.location.pathname.startsWith('/remote/');
  const certInfoDiv = document.getElementById('cert-info');
  if (viaLink) {
    certInfoDiv?.remove();
    const host = document.querySelector<HTMLMetaElement>('meta[name="apple-mobile-web-app-title"]');
    const tagline = document.querySelector<HTMLElement>('.login-tagline');
    if (tagline && host?.content.startsWith('tlbx ')) {
      tagline.removeAttribute('data-i18n');
      tagline.textContent = host.content.slice(5);
    }
    // Never enable a password form when the workspace bridge failed.
    if (wrapConnectWorkspaceUrl('/') === '/') {
      errorDiv.dataset.i18n = 'auth.connectionError';
      showError(errorDiv, t('auth.connectionError', 'Connection error. Please try again.'));
      await initI18n();
      return;
    }
  } else {
    certInfoDiv?.classList.remove('hidden');
  }

  form.addEventListener('submit', (e) => {
    void handleLoginSubmit(e, passwordInput, errorDiv, loginBtn);
  });
  passwordInput.disabled = false;
  loginBtn.disabled = false;
  await initI18n();
  if (viaLink) return;

  if (certInfoDiv) void loadCertificateInfo(certInfoDiv, form, errorDiv);
  showOidcRedirectError(errorDiv);
  const copyButton = document.getElementById('cert-copy-btn');
  copyButton?.addEventListener('click', () => {
    const fingerprint = document.getElementById('cert-fingerprint')?.textContent ?? '';
    if (!/^(?:[0-9A-F]{2}:){31}[0-9A-F]{2}$/i.test(fingerprint)) return;
    void navigator.clipboard.writeText(fingerprint).then(
      () => {
        copyButton.textContent = t('trust.copied');
      },
      () => {
        copyButton.textContent = t('trust.copy');
      },
    );
  });
}

async function handleLoginSubmit(
  e: Event,
  passwordInput: HTMLInputElement,
  errorDiv: HTMLElement,
  loginBtn: HTMLButtonElement,
): Promise<void> {
  e.preventDefault();
  if (loginBtn.disabled) return;

  const password = passwordInput.value;
  if (!password) {
    showError(errorDiv, t('auth.passwordRequired', 'Password required'));
    return;
  }

  loginBtn.disabled = true;
  loginBtn.dataset.i18n = 'auth.loggingIn';
  loginBtn.textContent = t('auth.loggingIn', 'Logging in...');
  errorDiv.classList.add('hidden');

  try {
    const { data, response } = await login(password);

    if (response.ok && data?.success) {
      passwordInput.value = '';
      window.location.replace(consumeAuthReturnUrl());
    } else {
      showError(errorDiv, data?.error ?? t('auth.loginFailed', 'Login failed'));
      passwordInput.value = '';
      passwordInput.focus();
    }
  } catch {
    passwordInput.value = '';
    showError(errorDiv, t('auth.connectionError', 'Connection error. Please try again.'));
  } finally {
    loginBtn.disabled = false;
    loginBtn.dataset.i18n = 'auth.login';
    loginBtn.textContent = t('auth.login', 'Login');
  }
}

function consumeAuthReturnUrl(): string {
  // A Link login always returns to this exact frame, even when another
  // machine in the same workspace origin has also requested a login.
  const workspace = wrapConnectWorkspaceUrl('/');
  if (workspace !== '/') return workspace;
  try {
    const value = window.sessionStorage.getItem(AUTH_RETURN_URL_KEY);
    window.sessionStorage.removeItem(AUTH_RETURN_URL_KEY);
    if (value?.startsWith('/') && !value.startsWith('//') && !value.startsWith('/login')) {
      return value;
    }
  } catch {
    // Session storage can be unavailable in hardened/private browser contexts.
  }

  return '/';
}

function showError(errorDiv: HTMLElement, msg: string): void {
  errorDiv.textContent = msg;
  errorDiv.classList.remove('hidden');
}

interface OidcLoginConfig {
  enabled?: boolean;
  providerName?: string | null;
  allowLocalPasswordFallback?: boolean;
}

function showOidcRedirectError(errorDiv: HTMLElement): void {
  const oidcError = new URLSearchParams(window.location.search).get('oidc_error');
  if (oidcError) {
    showError(errorDiv, oidcError);
  }
}

function applyOidcLoginConfig(
  oidc: OidcLoginConfig | null | undefined,
  form: HTMLFormElement,
  errorDiv: HTMLElement,
): void {
  if (!oidc?.enabled) return;

  const oidcSection = document.getElementById('oidc-login-section');
  const oidcBtn = document.getElementById('oidc-login-btn');
  const oidcDivider = document.getElementById('oidc-login-divider');
  oidcSection?.classList.remove('hidden');

  if (oidcBtn && oidc.providerName) {
    oidcBtn.textContent = t('auth.signInWithProvider', 'Sign in with {provider}').replace(
      '{provider}',
      oidc.providerName,
    );
  }

  if (oidc.allowLocalPasswordFallback === false) {
    form.classList.add('hidden');
  } else {
    oidcDivider?.classList.remove('hidden');
  }

  if (errorDiv.textContent) {
    errorDiv.classList.remove('hidden');
  }
}

async function loadCertificateInfo(
  certInfoDiv: HTMLElement,
  form: HTMLFormElement,
  errorDiv: HTMLElement,
): Promise<void> {
  try {
    const { data } = await getBootstrapLogin();
    const oidc = (data as (typeof data & { oidc?: OidcLoginConfig | null }) | undefined)?.oidc;
    applyOidcLoginConfig(oidc, form, errorDiv);

    if (!data?.certificate?.fingerprint) throw new Error('Certificate unavailable');

    // Format fingerprint with colons every 2 chars
    const fp = data.certificate.fingerprint.match(/.{1,2}/g)?.join(':') ?? '';
    const fpEl = document.getElementById('cert-fingerprint');
    if (fpEl) fpEl.textContent = fp;

    // Format dates
    const formatDate = (iso: string | null): string => {
      if (!iso) return '';
      const d = new Date(iso);
      return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
    };

    const validFromEl = document.getElementById('cert-valid-from');
    const validUntilEl = document.getElementById('cert-valid-until');
    if (validFromEl)
      validFromEl.textContent = t('auth.certFrom') + ': ' + formatDate(data.certificate.notBefore);
    if (validUntilEl)
      validUntilEl.textContent = t('auth.certUntil') + ': ' + formatDate(data.certificate.notAfter);

    certInfoDiv.classList.remove('hidden');
  } catch {
    const fingerprint = document.getElementById('cert-fingerprint');
    if (fingerprint) fingerprint.textContent = t('trust.errorLoading');
  }
}
