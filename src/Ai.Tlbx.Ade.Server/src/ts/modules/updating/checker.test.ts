import { beforeEach, describe, expect, it, vi } from 'vitest';

const mocks = vi.hoisted(() => ({
  applyUpdate: vi.fn(),
  checkUpdate: vi.fn(),
  showConfirm: vi.fn(),
  showAlert: vi.fn(),
  beginServerRestartLifecycle: vi.fn(),
  beginUpdateProgressOverlay: vi.fn(),
  clearUpdateProgressOverlay: vi.fn(),
}));

vi.mock('../../api/client', () => ({ ...mocks }));
vi.mock('../../utils/dialog', () => ({ ...mocks }));
vi.mock('../../utils', () => ({ escapeHtml: (value: string) => value }));
vi.mock('../logging', () => ({ createLogger: () => ({ error: vi.fn() }) }));
vi.mock('../i18n', () => ({ t: (key: string) => key }));
vi.mock('../settings', () => ({}));
vi.mock('../navigation/backButtonGuard', () => ({}));
vi.mock('./runtime', () => ({ ...mocks }));

import { $updateInfo } from '../../stores';
import { applyFullUpdate, applyLocalUpdate, applyUpdate, handleUpdateInfo } from './checker';

describe('full update action', () => {
  const button = { id: 'btn-full-update', disabled: false, textContent: '' };
  const cardButton = { id: '', disabled: false, textContent: '' };

  beforeEach(() => {
    vi.clearAllMocks();
    button.disabled = false;
    $updateInfo.set(null);
    vi.stubGlobal('document', {
      querySelectorAll: () => [button, cardButton],
      getElementById: () => null,
    });
    vi.stubGlobal('localStorage', { setItem: vi.fn() });
    mocks.showConfirm.mockResolvedValue(true);
    mocks.applyUpdate.mockResolvedValue({ response: { ok: true } });
    mocks.checkUpdate.mockResolvedValue({ data: null });
  });

  it('does not start an update when confirmation is cancelled', async () => {
    mocks.showConfirm.mockResolvedValue(false);
    await applyFullUpdate();
    expect(mocks.applyUpdate).not.toHaveBeenCalled();
    expect(button.disabled).toBe(false);
  });

  it('shows failed discovery without claiming the installed version is latest', () => {
    const cards = { innerHTML: '' };
    const status = { classList: { toggle: vi.fn() } };
    vi.stubGlobal('document', {
      querySelectorAll: () => [],
      getElementById: (id: string) =>
        id === 'update-cards' ? cards : id === 'update-status-none' ? status : null,
    });
    handleUpdateInfo({
      available: false,
      checkError: 'GitHub HTTP 403',
      currentVersion: '10.17.25-dev',
      latestVersion: '10.17.25-dev',
    } as never);
    expect(cards.innerHTML).toContain('GitHub HTTP 403');
    expect(status.classList.toggle).toHaveBeenLastCalledWith('hidden', true);
    handleUpdateInfo({ available: false } as never);
    expect(status.classList.toggle).toHaveBeenLastCalledWith('hidden', false);
  });

  it('shows the server failure and allows retry without announcing a restart', async () => {
    mocks.applyUpdate.mockResolvedValue({
      response: { ok: false, status: 500 },
      error: { detail: 'Download failed' },
    });
    await applyFullUpdate();
    expect(mocks.showAlert).toHaveBeenCalledWith('update.applyFailed', {
      details: 'Download failed',
    });
    expect(mocks.beginServerRestartLifecycle).not.toHaveBeenCalled();
    expect(button.disabled).toBe(false);
  });
  it('restores every button after a rejected request and permits retry', async () => {
    mocks.applyUpdate.mockRejectedValueOnce(new Error('Network unavailable'));
    await applyUpdate();
    expect(mocks.showAlert).toHaveBeenCalledWith('update.applyFailed', {
      details: 'Network unavailable',
    });
    expect(cardButton.disabled).toBe(false);
    await applyUpdate();
    expect(mocks.applyUpdate).toHaveBeenCalledTimes(2);
  });
  it('prevents concurrent requests across different update buttons', async () => {
    let resolve!: (value: unknown) => void;
    mocks.applyUpdate.mockReturnValueOnce(
      new Promise((done) => {
        resolve = done;
      }),
    );
    const pending = applyUpdate();
    expect(cardButton.disabled).toBe(true);
    await applyLocalUpdate();
    await applyFullUpdate();
    expect(mocks.applyUpdate).toHaveBeenCalledTimes(1);
    resolve({ response: { ok: true } });
    await pending;
  });
  it('continues restart recovery when browser storage is blocked', async () => {
    vi.stubGlobal('localStorage', {
      setItem: () => {
        throw new Error('Storage denied');
      },
    });
    await applyUpdate();
    expect(mocks.beginServerRestartLifecycle).toHaveBeenCalled();
    expect(mocks.showAlert).not.toHaveBeenCalled();
  });

  it('refreshes a stale tab when the update finished before its click was handled', async () => {
    $updateInfo.set({
      available: true,
      currentVersion: '10.16.21-dev',
      latestVersion: '10.16.22-dev',
      type: 'webOnly',
    } as never);
    mocks.applyUpdate.mockResolvedValue({
      response: { ok: false, status: 400 },
      error: 'No update available',
    });
    mocks.checkUpdate.mockResolvedValue({
      data: {
        available: false,
        currentVersion: '10.16.22-dev',
        latestVersion: '10.16.22-dev',
      },
    });

    await applyUpdate();

    expect(mocks.showAlert).not.toHaveBeenCalled();
    expect(mocks.beginServerRestartLifecycle).toHaveBeenCalledWith('update', {
      updateType: 'webOnly',
      expectedServerVersion: '10.16.22-dev',
    });
    expect($updateInfo.get()?.available).toBe(false);
  });

  it('labels dev-to-stable downgrades clearly in the sidebar update panel', () => {
    const headerEl = { textContent: '' };
    const currentEl = { textContent: '' };
    const latestEl = { textContent: '' };
    const noteEl = { textContent: '', classList: { add: vi.fn(), remove: vi.fn() } };
    const updateBtn = { disabled: false, textContent: '' };
    const panel = {
      classList: { toggle: vi.fn(), add: vi.fn(), remove: vi.fn() },
      querySelector: (selector: string) => {
        if (selector === '.update-header') return headerEl;
        if (selector === '.update-current') return currentEl;
        if (selector === '.update-latest') return latestEl;
        if (selector === '.update-note') return noteEl;
        if (selector === '.update-btn') return updateBtn;
        return null;
      },
    };
    vi.stubGlobal('localStorage', { getItem: vi.fn(() => null), setItem: vi.fn() });
    vi.stubGlobal('document', {
      querySelectorAll: () => [],
      getElementById: (id: string) => (id === 'update-panel' ? panel : null),
    });

    handleUpdateInfo({
      available: true,
      isDowngrade: true,
      sessionsPreserved: false,
      currentVersion: '12.24.15-dev',
      latestVersion: '12.24.0',
      type: 'full',
    } as never);

    expect(headerEl.textContent).toBe('sidebar.switchToStable');
    expect(updateBtn.textContent).toBe('sidebar.downgradeRestart');
    expect(noteEl.textContent).toBe('sidebar.downgradeWarning');
    expect(currentEl.textContent).toBe('12.24.15-dev');
    expect(latestEl.textContent).toBe('12.24.0');
  });
});
