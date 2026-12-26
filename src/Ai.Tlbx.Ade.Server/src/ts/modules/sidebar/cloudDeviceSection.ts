import { getSession } from '../../stores';
import { reconcileKeyedChildren } from '../../utils/domReconcile';
import { t } from '../i18n';
import {
  activateCloudSession,
  bindCloudDeviceMenu,
  openCloudAttachDialog,
  openCloudNewSessionDialog,
  openCloudSessionMenu,
  runCloudSessionLaunch,
} from './cloudDeviceActions';
import {
  getSidebarCloudDevice,
  isSidebarCloudDeviceExpanded,
  toggleSidebarCloudDevice,
  type SidebarCloudDevice,
  type SidebarCloudSession,
} from './cloudDevicesState';

export interface CloudSectionCallbacks {
  onSelectLocalSession: (sessionId: string) => void;
  onCloseSidebar: () => void;
}

const CLOUD_ICON_SVG =
  '<svg class="sidebar-cloud-icon" viewBox="0 0 16 16" aria-hidden="true">' +
  '<path fill="currentColor" d="M4.5 13h7.25a3.25 3.25 0 0 0 .58-6.45A4.5 4.5 0 0 0 3.6 5.6a3 3 0 0 0 .9 7.4Z"/>' +
  '</svg>';

function setTextIfChanged(el: HTMLElement | null, text: string): void {
  if (el && el.textContent !== text) {
    el.textContent = text;
  }
}

function matchesCloudSessionFilter(
  device: SidebarCloudDevice,
  session: SidebarCloudSession,
  query: string,
): boolean {
  if (!query) return true;
  const q = query.toLowerCase();
  return (
    session.title.toLowerCase().includes(q) ||
    (session.subtitle?.toLowerCase().includes(q) ?? false) ||
    (session.externalId?.toLowerCase().includes(q) ?? false) ||
    device.name.toLowerCase().includes(q) ||
    device.providerLabel.toLowerCase().includes(q)
  );
}

function getStatusBadgeLabel(session: SidebarCloudSession, hasActiveLocal: boolean): string {
  if (hasActiveLocal) return t('cloudDevices.statusAttached');
  switch (session.status) {
    case 'running':
      return t('cloudDevices.statusRunning');
    case 'queued':
      return t('cloudDevices.statusQueued');
    case 'completed':
      return t('cloudDevices.statusCompleted');
    case 'failed':
      return t('cloudDevices.statusFailed');
    default:
      return session.source === 'live'
        ? t('cloudDevices.statusLive')
        : t('cloudDevices.statusTracked');
  }
}

function createCloudSessionRow(deviceId: string, callbacks: CloudSectionCallbacks): HTMLElement {
  const row = document.createElement('div');
  row.className = 'sidebar-cloud-session';
  row.setAttribute('role', 'button');
  row.tabIndex = 0;

  const dot = document.createElement('span');
  dot.className = 'sidebar-cloud-session-dot';
  dot.setAttribute('aria-hidden', 'true');

  const body = document.createElement('span');
  body.className = 'sidebar-cloud-session-body';

  const title = document.createElement('span');
  title.className = 'sidebar-cloud-session-title';

  const sub = document.createElement('span');
  sub.className = 'sidebar-cloud-session-sub';

  body.append(title, sub);

  const status = document.createElement('span');
  status.className = 'sidebar-cloud-session-status';

  const menuBtn = document.createElement('button');
  menuBtn.type = 'button';
  menuBtn.className = 'sidebar-cloud-session-menu-btn';
  menuBtn.textContent = '⋯';
  menuBtn.setAttribute('aria-haspopup', 'menu');
  menuBtn.setAttribute('aria-label', t('cloudDevices.sessionActions'));

  row.append(dot, body, status, menuBtn);

  const lookup = (): { device: SidebarCloudDevice; session: SidebarCloudSession } | null => {
    const device = getSidebarCloudDevice(deviceId);
    const sid = row.dataset.cloudSessionId;
    if (!device || !sid) return null;
    const session = device.sessions.find((item) => item.id === sid);
    return session ? { device, session } : null;
  };

  const triggerOpen = (): void => {
    const found = lookup();
    if (!found) return;
    activateCloudSession(
      found.device,
      found.session,
      callbacks.onSelectLocalSession,
      callbacks.onCloseSidebar,
    );
  };

  row.addEventListener('click', (event) => {
    if ((event.target as HTMLElement).closest('.sidebar-cloud-session-menu-btn')) return;
    triggerOpen();
  });

  row.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      triggerOpen();
    }
  });

  row.addEventListener('contextmenu', (event) => {
    const found = lookup();
    if (!found) return;
    event.preventDefault();
    event.stopPropagation();
    openCloudSessionMenu(
      row,
      found.device,
      found.session,
      event.clientX,
      event.clientY,
      callbacks.onSelectLocalSession,
      callbacks.onCloseSidebar,
    );
  });

  menuBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    const found = lookup();
    if (!found) return;
    const rect = menuBtn.getBoundingClientRect();
    openCloudSessionMenu(
      menuBtn,
      found.device,
      found.session,
      rect.right,
      rect.bottom + 2,
      callbacks.onSelectLocalSession,
      callbacks.onCloseSidebar,
    );
  });

  return row;
}

function patchCloudSessionRow(row: HTMLElement, session: SidebarCloudSession): void {
  row.dataset.cloudSessionId = session.id;
  const hasActiveLocal = Boolean(session.localSessionId && getSession(session.localSessionId));
  row.classList.toggle('is-attached', hasActiveLocal);
  row.dataset.status = hasActiveLocal ? 'attached' : session.status;

  setTextIfChanged(row.querySelector<HTMLElement>('.sidebar-cloud-session-title'), session.title);

  const subEl = row.querySelector<HTMLElement>('.sidebar-cloud-session-sub');
  const subtitle = session.subtitle?.trim() || '';
  if (subEl) {
    setTextIfChanged(subEl, subtitle);
    subEl.hidden = subtitle.length === 0;
  }

  const statusText = getStatusBadgeLabel(session, hasActiveLocal);
  setTextIfChanged(row.querySelector<HTMLElement>('.sidebar-cloud-session-status'), statusText);
  row.title = subtitle
    ? `${session.title} · ${subtitle} (${statusText})`
    : `${session.title} (${statusText})`;
}

function createCloudEmptyActions(deviceId: string): HTMLElement {
  const container = document.createElement('div');
  container.className = 'sidebar-cloud-empty';

  const label = document.createElement('span');
  label.className = 'sidebar-cloud-empty-text';

  const actions = document.createElement('div');
  actions.className = 'sidebar-cloud-empty-actions';

  const newBtn = document.createElement('button');
  newBtn.type = 'button';
  newBtn.className = 'sidebar-cloud-action-link';
  newBtn.dataset.role = 'new';
  newBtn.addEventListener('click', () => {
    const device = getSidebarCloudDevice(deviceId);
    if (device) void openCloudNewSessionDialog(device);
  });

  const attachBtn = document.createElement('button');
  attachBtn.type = 'button';
  attachBtn.className = 'sidebar-cloud-action-link';
  attachBtn.dataset.role = 'attach';
  attachBtn.addEventListener('click', () => {
    const device = getSidebarCloudDevice(deviceId);
    if (device) void openCloudAttachDialog(device);
  });

  const browseBtn = document.createElement('button');
  browseBtn.type = 'button';
  browseBtn.className = 'sidebar-cloud-action-link';
  browseBtn.dataset.role = 'browse';
  browseBtn.addEventListener('click', () => {
    const device = getSidebarCloudDevice(deviceId);
    if (device) void runCloudSessionLaunch(device, 'browse');
  });

  actions.append(newBtn, attachBtn, browseBtn);
  container.append(label, actions);
  return container;
}

export function createCloudDeviceCategorySection(deviceId: string): HTMLElement {
  const wrapper = document.createElement('section');
  wrapper.className =
    'sidebar-peer-category sidebar-cloud-category session-group session-group-flat';
  wrapper.dataset.cloudDeviceId = deviceId;

  const heading = document.createElement('div');
  heading.className = 'sidebar-server-heading sidebar-cloud-heading';

  const header = document.createElement('button');
  header.type = 'button';
  header.className = 'sidebar-peer-header sidebar-cloud-header';
  header.setAttribute('aria-haspopup', 'menu');
  header.innerHTML =
    CLOUD_ICON_SVG +
    '<span class="sidebar-peer-name"></span>' +
    '<span class="sidebar-cloud-badge"></span>' +
    '<span class="sidebar-cloud-count" hidden></span>';

  bindCloudDeviceMenu(header, deviceId);
  header.addEventListener('click', () => {
    const id = wrapper.dataset.cloudDeviceId ?? '';
    if (id) toggleSidebarCloudDevice(id);
  });

  const addBtn = document.createElement('button');
  addBtn.type = 'button';
  addBtn.className = 'sidebar-cloud-add-btn';
  addBtn.textContent = '+';
  addBtn.addEventListener('click', (event) => {
    event.stopPropagation();
    const device = getSidebarCloudDevice(deviceId);
    if (device) void openCloudNewSessionDialog(device);
  });

  heading.append(header, addBtn);
  wrapper.append(heading);

  const list = document.createElement('div');
  list.className = 'sidebar-peer-sessions sidebar-cloud-sessions session-group-items';
  wrapper.append(list);

  const empty = createCloudEmptyActions(deviceId);
  empty.hidden = true;
  wrapper.append(empty);

  return wrapper;
}

function patchCloudEmptyState(
  wrapper: HTMLElement,
  device: SidebarCloudDevice,
  searchQuery: string,
  visible: boolean,
): void {
  const emptyEl = wrapper.querySelector<HTMLElement>('.sidebar-cloud-empty');
  if (!emptyEl) return;
  emptyEl.hidden = !visible;
  if (!visible) return;

  const emptyText = searchQuery
    ? t('cloudDevices.noMatchingSessions')
    : device.supportsLiveList
      ? t('cloudDevices.noLiveSessions')
      : t('cloudDevices.noTrackedSessions');
  setTextIfChanged(emptyEl.querySelector<HTMLElement>('.sidebar-cloud-empty-text'), emptyText);

  const buttons: Array<[string, boolean, string]> = [
    ['new', device.supportsCreate, t('cloudDevices.newAction')],
    ['attach', device.supportsAttach, t('cloudDevices.attach')],
    ['browse', device.supportsBrowse, t('cloudDevices.browse')],
  ];
  for (const [role, enabled, label] of buttons) {
    const btn = emptyEl.querySelector<HTMLButtonElement>(`[data-role="${role}"]`);
    if (btn) {
      btn.hidden = !enabled;
      setTextIfChanged(btn, label);
    }
  }
}

export function patchCloudDeviceCategorySection(
  wrapper: HTMLElement,
  device: SidebarCloudDevice,
  searchQuery: string,
  callbacks: CloudSectionCallbacks,
): void {
  wrapper.dataset.cloudDeviceId = device.id;
  wrapper.dataset.cloudProvider = device.id;
  const filteredSessions = device.sessions.filter((session) =>
    matchesCloudSessionFilter(device, session, searchQuery),
  );
  const expanded =
    isSidebarCloudDeviceExpanded(device.id) || Boolean(searchQuery && filteredSessions.length > 0);
  const hasVisibleSessions = expanded && filteredSessions.length > 0;

  wrapper.classList.toggle('expanded', expanded);
  wrapper.classList.toggle('offline', !device.online);
  wrapper.classList.toggle('is-empty', !hasVisibleSessions);

  const header = wrapper.querySelector<HTMLButtonElement>('.sidebar-cloud-header');
  if (header) {
    header.setAttribute('aria-expanded', expanded ? 'true' : 'false');
    header.title = `${device.name} · ${device.badge} (${device.cliName})`;
  }

  setTextIfChanged(wrapper.querySelector<HTMLElement>('.sidebar-peer-name'), device.name);
  setTextIfChanged(wrapper.querySelector<HTMLElement>('.sidebar-cloud-badge'), device.badge);

  const countEl = wrapper.querySelector<HTMLElement>('.sidebar-cloud-count');
  if (countEl) {
    countEl.hidden = device.sessions.length === 0;
    setTextIfChanged(countEl, String(device.sessions.length));
  }

  const addBtn = wrapper.querySelector<HTMLButtonElement>('.sidebar-cloud-add-btn');
  if (addBtn) {
    addBtn.hidden = !device.supportsCreate;
    const addLabel = t('cloudDevices.newSessionTitle').replace('{name}', device.name);
    addBtn.title = addLabel;
    addBtn.setAttribute('aria-label', addLabel);
  }

  const list = wrapper.querySelector<HTMLElement>('.sidebar-cloud-sessions');
  if (list) {
    list.hidden = !hasVisibleSessions;
    reconcileKeyedChildren(list, hasVisibleSessions ? filteredSessions : [], {
      key: (session) => `cloud-session:${session.id}`,
      create: () => createCloudSessionRow(device.id, callbacks),
      patch: patchCloudSessionRow,
    });
  }

  patchCloudEmptyState(wrapper, device, searchQuery, expanded && !hasVisibleSessions);
}
