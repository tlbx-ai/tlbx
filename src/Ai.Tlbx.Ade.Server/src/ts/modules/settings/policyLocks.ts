/**
 * Enterprise Policy Locks & Organization Policy Viewer
 *
 * Strictly inert in pedestrian mode (`!policy?.isCorporateManaged`): makes zero DOM mutations,
 * adds zero banners, and keeps the Organization Policy section hidden.
 * When corporate policy is active, disables locked controls, marks disabled panels read-only,
 * and populates the Organization Policy section under Settings -> Security.
 */

import { t } from '../i18n';
import { escapeHtml } from '../../utils';

export interface EnterprisePolicySnapshot {
  isCorporateManaged?: boolean;
  organizationName?: string | null;
  profileName?: string | null;
  policyVersion?: string | null;
  source?: string;
  sourceDetail?: string | null;
  signatureVerified?: boolean;
  egressMode?: string;
  oidcEnabled?: boolean;
  oidcProviderName?: string | null;
  allowLocalPasswordFallback?: boolean;
  auditEnabled?: boolean;
  auditViewerEnabled?: boolean;
  disabledCapabilities?: string[];
  lockedSettings?: Record<string, string>;
  effectivePolicy?: unknown;
}

interface AuditEventDto {
  timestampUtc: string;
  category: string;
  action: string;
  outcome: string;
  actor: string;
  policyKey?: string | null;
  target?: string | null;
  detail?: string | null;
}

interface AuditRecentDto {
  enabled: boolean;
  logTerminalInput: boolean;
  auditDirectory?: string | null;
  events: AuditEventDto[];
}

export const LOCKED_CONTROL_MAP: Readonly<Record<string, readonly string[]>> = {
  codexYoloDefault: ['setting-codex-yolo-default'],
  acpPromptSuggestionsViaAir: ['setting-acp-prompt-suggestions-via-air'],
  enableBench: ['setting-bench'],
  actionGraphsEnabled: ['setting-action-graphs'],
  computerUseEnabled: ['setting-computer-use-enabled'],
  allowElevatedExecution: ['setting-allow-elevated-execution'],
  updateChannel: ['setting-update-channel'],
  showUpdateNotification: ['setting-show-update-notification'],
  devMode: ['setting-dev-mode'],
  apiKeys: ['api-key-name', 'btn-create-api-key'],
  firewall: ['btn-add-firewall-rule', 'btn-remove-firewall-rule'],
};

const DISABLED_PANEL_CAPABILITIES: Readonly<Record<string, string>> = {
  link: 'link',
  mods: 'mods',
  secrets: 'vault',
  updates: 'updates',
};

let activePolicy: EnterprisePolicySnapshot | null = null;
let policyDetailsLoaded = false;

export function setActiveEnterprisePolicy(
  policy: EnterprisePolicySnapshot | null | undefined,
): void {
  activePolicy = policy?.isCorporateManaged ? policy : null;
  policyDetailsLoaded = false;
  if (activePolicy) {
    applyEnterprisePolicyLocks(activePolicy);
  }
}

export function getActiveEnterprisePolicy(): EnterprisePolicySnapshot | null {
  return activePolicy;
}

export function applyEnterprisePolicyLocks(
  policy: EnterprisePolicySnapshot | null = activePolicy,
): void {
  if (!policy?.isCorporateManaged) {
    return;
  }

  const orgName = policy.organizationName?.trim() || 'Organization';
  applyLockedControls(policy.lockedSettings ?? {}, orgName);
  applyDisabledPanels(new Set(policy.disabledCapabilities ?? []), orgName);
  renderOrganizationPolicySection(policy);
}

function applyLockedControls(locked: Record<string, string>, orgName: string): void {
  for (const [settingKey, reason] of Object.entries(locked)) {
    const controlIds = LOCKED_CONTROL_MAP[settingKey];
    if (!controlIds) continue;

    for (const id of controlIds) {
      lockControlById(id, orgName, reason);
    }
  }
}

function lockControlById(id: string, orgName: string, reason: string): void {
  const el = document.getElementById(id) as
    (HTMLInputElement | HTMLSelectElement | HTMLButtonElement) | null;
  if (!el) return;

  el.disabled = true;
  el.setAttribute('aria-disabled', 'true');
  el.title = reason;

  const row = el.closest('.setting-row');
  if (row) {
    row.classList.add('policy-locked-row');
    ensureRowLockNote(row, orgName, reason);
  }
}

function applyDisabledPanels(disabledCaps: ReadonlySet<string>, orgName: string): void {
  const disabledMsg = t('settings.policy.sectionDisabled', 'Disabled by {org} policy.').replace(
    '{org}',
    orgName,
  );
  for (const [panelName, capKey] of Object.entries(DISABLED_PANEL_CAPABILITIES)) {
    if (!disabledCaps.has(capKey)) continue;
    const panel = document.querySelector<HTMLElement>(`.settings-panel[data-panel="${panelName}"]`);
    if (!panel) continue;

    ensurePanelPolicyNotice(panel, disabledMsg);
    const interactive = panel.querySelectorAll<
      HTMLInputElement | HTMLSelectElement | HTMLButtonElement | HTMLTextAreaElement
    >('input, select, button, textarea');
    for (const ctrl of interactive) {
      ctrl.disabled = true;
      ctrl.setAttribute('aria-disabled', 'true');
    }
  }
}

function ensureRowLockNote(row: Element, orgName: string, reason: string): void {
  const existing = row.querySelector<HTMLElement>('.policy-lock-note');
  const text = `${t('settings.policy.managedBy', 'Managed by')} ${orgName}`;
  if (existing) {
    existing.textContent = text;
    existing.title = reason;
    return;
  }

  const note = document.createElement('span');
  note.className = 'policy-lock-note';
  note.textContent = text;
  note.title = reason;
  row.appendChild(note);
}

function ensurePanelPolicyNotice(panel: HTMLElement, message: string): void {
  let notice = panel.querySelector<HTMLElement>('.policy-panel-notice');
  if (!notice) {
    notice = document.createElement('p');
    notice.className = 'policy-panel-notice';
    const heading = panel.querySelector('h2');
    if (heading?.nextSibling) {
      panel.insertBefore(notice, heading.nextSibling);
    } else {
      panel.prepend(notice);
    }
  }
  notice.textContent = message;
}

function renderOrganizationPolicySection(policy: EnterprisePolicySnapshot): void {
  const section = document.getElementById('settings-enterprise-policy-section');
  if (!section) return;
  section.classList.remove('hidden');

  const setText = (id: string, value: string): void => {
    const el = document.getElementById(id);
    if (el) el.textContent = value;
  };

  setText('policy-org-name', policy.organizationName || 'Organization');
  setText('policy-profile-name', policy.profileName || 'custom');
  setText(
    'policy-source',
    policy.sourceDetail ? `${policy.source} (${policy.sourceDetail})` : (policy.source ?? 'os'),
  );
  setText('policy-egress-mode', policy.egressMode ?? 'unrestricted');
  setText(
    'policy-audit-status',
    policy.auditEnabled
      ? t('settings.policy.auditEnabled', 'Enabled (metadata only)')
      : t('settings.policy.disabled', 'Disabled'),
  );
  setText(
    'policy-disabled-list',
    policy.disabledCapabilities && policy.disabledCapabilities.length > 0
      ? policy.disabledCapabilities.join(', ')
      : t('settings.policy.none', 'None'),
  );

  if (!policyDetailsLoaded) {
    policyDetailsLoaded = true;
    void loadPolicyInspectDetails(policy);
  }
}

async function loadPolicyInspectDetails(policy: EnterprisePolicySnapshot): Promise<void> {
  const jsonEl = document.getElementById('policy-raw-json');
  if (jsonEl) {
    try {
      const resp = await fetch('/api/policy', { credentials: 'same-origin' });
      if (resp.ok) {
        const data = (await resp.json()) as EnterprisePolicySnapshot;
        jsonEl.textContent = JSON.stringify(data.effectivePolicy ?? data, null, 2);
      }
    } catch {
      jsonEl.textContent = JSON.stringify(policy, null, 2);
    }
  }

  const auditWrapper = document.getElementById('policy-audit-viewer');
  const auditList = document.getElementById('policy-audit-events');
  if (auditWrapper && auditList && policy.auditViewerEnabled) {
    auditWrapper.classList.remove('hidden');
    try {
      const resp = await fetch('/api/audit/recent?limit=30', { credentials: 'same-origin' });
      if (!resp.ok) return;
      const data = (await resp.json()) as AuditRecentDto;
      if (data.events.length === 0) {
        auditList.innerHTML = `<div class="setting-hint">${escapeHtml(t('settings.policy.noAuditEvents', 'No audit events recorded yet.'))}</div>`;
        return;
      }
      auditList.innerHTML = data.events
        .map((ev) => {
          const ts = escapeHtml(ev.timestampUtc.replace('T', ' ').slice(0, 19));
          const action = escapeHtml(ev.action);
          const outcome = escapeHtml(ev.outcome);
          const target = escapeHtml(ev.target ?? '');
          return `<div class="policy-audit-row"><span class="policy-audit-ts">${ts}</span><span class="policy-audit-action">${action}</span><span class="policy-audit-outcome" data-outcome="${outcome}">${outcome}</span><span class="policy-audit-target">${target}</span></div>`;
        })
        .join('');
    } catch {
      // Non-critical diagnostic view
    }
  }
}
