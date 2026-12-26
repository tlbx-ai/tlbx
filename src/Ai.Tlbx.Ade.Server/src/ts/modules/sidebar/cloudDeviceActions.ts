import { $currentSettings, getSession } from '../../stores';
import { escapeHtml } from '../../utils/dom';
import { showAlert } from '../../utils/dialog';
import { registerBackButtonLayer } from '../navigation/backButtonGuard';
import { t } from '../i18n';
import {
  expandSidebarCloudDevice,
  getSidebarCloudDevice,
  prepareCloudSessionLaunch,
  refreshSidebarCloudDevices,
  removeTrackedCloudSession,
  type CloudLaunchAction,
  type CloudSessionLaunchResponse,
  type SidebarCloudDevice,
  type SidebarCloudSession,
} from './cloudDevicesState';

export interface CloudSessionLaunchEventDetail {
  launch: CloudSessionLaunchResponse;
}

interface CloudPromptFormConfig {
  title: string;
  subtitle: string;
  primaryLabel: string;
  primaryPlaceholder: string;
  primaryRequired: boolean;
  envLabel: string;
  envPlaceholder: string;
  submitLabel: string;
  allowTeleport?: boolean;
}

interface CloudPromptFormResult {
  primary: string;
  environment: string;
  teleport: boolean;
}

function getEnvironmentFieldMeta(providerId: string): { label: string; placeholder: string } {
  switch (providerId) {
    case 'github':
      return {
        label: t('cloudDevices.repoLabel'),
        placeholder: 'owner/repo',
      };
    case 'google':
      return {
        label: t('cloudDevices.projectLabel'),
        placeholder: t('cloudDevices.projectPlaceholder'),
      };
    default:
      return {
        label: t('cloudDevices.environmentLabel'),
        placeholder: t('cloudDevices.environmentPlaceholder'),
      };
  }
}

function openCloudFormModal(config: CloudPromptFormConfig): Promise<CloudPromptFormResult | null> {
  return new Promise((resolve) => {
    const previousFocus = document.activeElement as HTMLElement | null;
    const id = `cloud-modal-${crypto.randomUUID()}`;
    const overlay = document.createElement('div');
    overlay.className = 'modal-overlay';
    let releaseBackButtonLayer: (() => void) | null = null;

    const teleportMarkup = config.allowTeleport
      ? `
        <label class="cloud-modal-checkbox">
          <input type="checkbox" id="${id}-teleport" />
          <span>${escapeHtml(t('cloudDevices.teleportOption'))}</span>
        </label>
      `
      : '';

    overlay.innerHTML = `
      <div class="modal dialog-modal cloud-device-modal">
        <div class="modal-content dialog-content" role="dialog" aria-modal="true" aria-labelledby="${id}-title">
          <div class="modal-header">
            <h3 id="${id}-title">${escapeHtml(config.title)}</h3>
            <button class="modal-close" type="button" data-role="cancel" aria-label="${escapeHtml(t('dialog.cancel'))}">&times;</button>
          </div>
          <form class="cloud-modal-form">
            <div class="modal-body">
              <p class="dialog-message cloud-modal-subtitle">${escapeHtml(config.subtitle)}</p>
              <label class="cloud-modal-field">
                <span>${escapeHtml(config.primaryLabel)}</span>
                <input
                  type="text"
                  id="${id}-primary"
                  class="text-prompt-input"
                  placeholder="${escapeHtml(config.primaryPlaceholder)}"
                  autocomplete="off"
                />
              </label>
              <label class="cloud-modal-field">
                <span>${escapeHtml(config.envLabel)}</span>
                <input
                  type="text"
                  id="${id}-env"
                  class="text-prompt-input"
                  placeholder="${escapeHtml(config.envPlaceholder)}"
                  autocomplete="off"
                />
              </label>
              ${teleportMarkup}
              <p class="text-prompt-error hidden" id="${id}-error" role="alert"></p>
            </div>
            <div class="modal-footer">
              <button type="button" class="btn-secondary" data-role="cancel">${escapeHtml(t('dialog.cancel'))}</button>
              <button type="submit" class="btn-primary">${escapeHtml(config.submitLabel)}</button>
            </div>
          </form>
        </div>
      </div>
    `;

    const form = overlay.querySelector<HTMLFormElement>('form');
    const primaryInput = overlay.querySelector<HTMLInputElement>(`#${id}-primary`);
    const envInput = overlay.querySelector<HTMLInputElement>(`#${id}-env`);
    const teleportInput = overlay.querySelector<HTMLInputElement>(`#${id}-teleport`);
    const errorEl = overlay.querySelector<HTMLElement>(`#${id}-error`);

    const close = (result: CloudPromptFormResult | null): void => {
      document.removeEventListener('keydown', onKey);
      releaseBackButtonLayer?.();
      releaseBackButtonLayer = null;
      overlay.remove();
      previousFocus?.focus({ preventScroll: true });
      resolve(result);
    };

    const onKey = (event: KeyboardEvent): void => {
      if (event.key === 'Escape') {
        event.preventDefault();
        close(null);
      }
    };

    overlay.addEventListener('click', (event) => {
      const target = event.target as HTMLElement;
      if (target === overlay || target.closest('[data-role="cancel"]')) {
        close(null);
      }
    });

    form?.addEventListener('submit', (event) => {
      event.preventDefault();
      const primary = primaryInput?.value.trim() ?? '';
      const environment = envInput?.value.trim() ?? '';
      if (config.primaryRequired && !primary) {
        if (errorEl) {
          errorEl.textContent = t('cloudDevices.fieldRequired');
          errorEl.classList.remove('hidden');
        }
        primaryInput?.focus();
        return;
      }
      close({
        primary,
        environment,
        teleport: teleportInput?.checked === true,
      });
    });

    document.addEventListener('keydown', onKey);
    document.body.appendChild(overlay);
    releaseBackButtonLayer = registerBackButtonLayer(() => {
      close(null);
    });
    primaryInput?.focus();
  });
}

export async function runCloudSessionLaunch(
  device: SidebarCloudDevice,
  action: CloudLaunchAction,
  options: {
    prompt?: string | null;
    externalId?: string | null;
    environmentId?: string | null;
    title?: string | null;
  } = {},
): Promise<void> {
  const settings = $currentSettings.get();
  try {
    const launch = await prepareCloudSessionLaunch(device.id, {
      action,
      prompt: options.prompt ?? null,
      externalId: options.externalId ?? null,
      environmentId: options.environmentId ?? null,
      title: options.title ?? null,
      shell: settings?.defaultShell ?? null,
    });
    expandSidebarCloudDevice(device.id);
    document.dispatchEvent(
      new CustomEvent<CloudSessionLaunchEventDetail>('tlbx-launch-cloud-session', {
        detail: { launch },
      }),
    );
    void refreshSidebarCloudDevices();
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    await showAlert(message, { title: device.name });
  }
}

export async function openCloudNewSessionDialog(device: SidebarCloudDevice): Promise<void> {
  const envMeta = getEnvironmentFieldMeta(device.id);
  const result = await openCloudFormModal({
    title: t('cloudDevices.newSessionTitle').replace('{name}', device.name),
    subtitle: t('cloudDevices.subscriptionNote').replace('{cli}', device.cliName),
    primaryLabel: t('cloudDevices.promptLabel'),
    primaryPlaceholder: t('cloudDevices.promptPlaceholder'),
    primaryRequired: device.id === 'github',
    envLabel: envMeta.label,
    envPlaceholder: envMeta.placeholder,
    submitLabel: t('cloudDevices.launch'),
  });
  if (!result) return;
  await runCloudSessionLaunch(device, 'create', {
    prompt: result.primary || null,
    environmentId: result.environment || null,
  });
}

export async function openCloudAttachDialog(device: SidebarCloudDevice): Promise<void> {
  const envMeta = getEnvironmentFieldMeta(device.id);
  const result = await openCloudFormModal({
    title: t('cloudDevices.attachSessionTitle').replace('{name}', device.name),
    subtitle: t('cloudDevices.attachHint'),
    primaryLabel: t('cloudDevices.sessionIdOrUrlLabel'),
    primaryPlaceholder:
      device.id === 'anthropic'
        ? 'https://claude.ai/code/session_... or session_...'
        : device.id === 'github'
          ? 'PR #123 or session UUID'
          : t('cloudDevices.sessionIdPlaceholder'),
    primaryRequired: true,
    envLabel: envMeta.label,
    envPlaceholder: envMeta.placeholder,
    submitLabel: t('cloudDevices.attach'),
    allowTeleport: device.supportsTeleport,
  });
  if (!result) return;
  await runCloudSessionLaunch(device, result.teleport ? 'teleport' : 'attach', {
    externalId: result.primary,
    environmentId: result.environment || null,
  });
}

export function activateCloudSession(
  device: SidebarCloudDevice,
  session: SidebarCloudSession,
  onSelectLocalSession: (sessionId: string) => void,
  onCloseSidebar: () => void,
): void {
  if (session.localSessionId && getSession(session.localSessionId)) {
    onSelectLocalSession(session.localSessionId);
    onCloseSidebar();
    return;
  }

  onCloseSidebar();
  const action: CloudLaunchAction = session.externalId
    ? 'attach'
    : device.supportsBrowse
      ? 'browse'
      : 'create';
  void runCloudSessionLaunch(device, action, {
    externalId: session.externalId ?? null,
    environmentId: session.environmentId ?? null,
    title: session.title,
  });
}

function showCloudPopoverMenu(
  anchor: HTMLElement,
  ariaLabel: string,
  x: number,
  y: number,
  items: Array<{ label: string; danger?: boolean; run: () => void }>,
): void {
  if (!anchor.isConnected || items.length === 0) return;
  anchor.parentElement
    ?.querySelector<HTMLElement>('.sidebar-peer-menu:popover-open')
    ?.hidePopover();

  const menu = document.createElement('div');
  menu.className = 'sidebar-peer-menu';
  menu.popover = 'auto';
  menu.setAttribute('role', 'menu');
  menu.setAttribute('aria-label', ariaLabel);

  for (const entry of items) {
    const button = document.createElement('button');
    button.type = 'button';
    button.setAttribute('role', 'menuitem');
    if (entry.danger) button.classList.add('danger');
    button.textContent = entry.label;
    button.addEventListener('click', () => {
      menu.hidePopover();
      entry.run();
    });
    menu.append(button);
  }

  menu.addEventListener('keydown', (event) => {
    event.stopPropagation();
    if (event.key === 'Escape') {
      event.preventDefault();
      menu.hidePopover();
      anchor.focus({ preventScroll: true });
    }
  });
  menu.addEventListener('focusout', (event) => {
    if (event.relatedTarget instanceof Node && menu.contains(event.relatedTarget)) return;
    if (menu.matches(':popover-open')) menu.hidePopover();
  });
  menu.addEventListener('toggle', () => {
    if (!menu.matches(':popover-open')) menu.remove();
  });

  anchor.after(menu);
  menu.showPopover();
  const rect = menu.getBoundingClientRect();
  menu.style.left = `${String(Math.max(4, Math.min(x, window.innerWidth - rect.width - 4)))}px`;
  menu.style.top = `${String(Math.max(4, Math.min(y, window.innerHeight - rect.height - 4)))}px`;
  menu.querySelector('button')?.focus({ preventScroll: true });
}

export function bindCloudDeviceMenu(header: HTMLButtonElement, deviceId: string): void {
  header.addEventListener('contextmenu', (event) => {
    const device = getSidebarCloudDevice(deviceId);
    if (!device) return;
    event.preventDefault();
    event.stopPropagation();
    const items: Array<{ label: string; run: () => void }> = [];
    if (device.supportsCreate) {
      items.push({
        label: t('cloudDevices.newSession'),
        run: () => {
          void openCloudNewSessionDialog(device);
        },
      });
    }
    if (device.supportsAttach) {
      items.push({
        label: t('cloudDevices.attachById'),
        run: () => {
          void openCloudAttachDialog(device);
        },
      });
    }
    if (device.supportsBrowse) {
      items.push({
        label: t('cloudDevices.browseCloud'),
        run: () => {
          void runCloudSessionLaunch(device, 'browse');
        },
      });
    }
    items.push({
      label: t('cloudDevices.refresh'),
      run: () => {
        void refreshSidebarCloudDevices(true);
      },
    });
    showCloudPopoverMenu(header, device.name, event.clientX, event.clientY, items);
  });
}

export function openCloudSessionMenu(
  anchor: HTMLElement,
  device: SidebarCloudDevice,
  session: SidebarCloudSession,
  x: number,
  y: number,
  onSelectLocalSession: (sessionId: string) => void,
  onCloseSidebar: () => void,
): void {
  const items: Array<{ label: string; danger?: boolean; run: () => void }> = [
    {
      label:
        session.localSessionId && getSession(session.localSessionId)
          ? t('cloudDevices.focusTerminal')
          : t('cloudDevices.openInTerminal'),
      run: () => {
        activateCloudSession(device, session, onSelectLocalSession, onCloseSidebar);
      },
    },
  ];

  if (device.supportsTeleport && session.externalId) {
    items.push({
      label: t('cloudDevices.teleportToLocal'),
      run: () => {
        onCloseSidebar();
        void runCloudSessionLaunch(device, 'teleport', {
          externalId: session.externalId ?? null,
          environmentId: session.environmentId ?? null,
          title: session.title,
        });
      },
    });
  }

  if (session.webUrl && session.webUrl.startsWith('https://')) {
    const safeUrl = session.webUrl;
    items.push({
      label: t('cloudDevices.openInWeb'),
      run: () => {
        window.open(safeUrl, '_blank', 'noopener,noreferrer');
      },
    });
  }

  if (session.source === 'tracked') {
    items.push({
      label: t('cloudDevices.removeTracked'),
      danger: true,
      run: () => {
        void removeTrackedCloudSession(session.id);
      },
    });
  }

  showCloudPopoverMenu(anchor, session.title, x, y, items);
}
