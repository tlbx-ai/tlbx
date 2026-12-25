import { showConfirm } from '../../utils/dialog';

interface ElevatedStatus {
  usesSudo: boolean;
  sudoPasswordStored: boolean;
}

const ENDPOINT = '/api/elevated/sudo-password';

export async function refreshSudoPasswordSettings(): Promise<void> {
  const section = document.getElementById('elevated-sudo-settings');
  const status = document.getElementById('sudo-password-status');
  const removeButton = document.getElementById('btn-remove-sudo-password');
  if (!section || !status || !removeButton) return;

  const response = await fetch('/api/elevated/status', { credentials: 'same-origin' });
  if (!response.ok) return;
  const data = (await response.json()) as ElevatedStatus;
  section.hidden = !data.usesSudo;
  status.textContent = data.sudoPasswordStored ? 'Stored' : 'Not stored';
  removeButton.hidden = !data.sudoPasswordStored;
}

export function bindSudoPasswordControls(): void {
  const form = document.getElementById('sudo-password-form') as HTMLFormElement | null;
  const input = document.getElementById('sudo-password-input') as HTMLInputElement | null;
  const error = document.getElementById('sudo-password-error');
  const saveButton = document.getElementById('btn-save-sudo-password') as HTMLButtonElement | null;
  const removeButton = document.getElementById('btn-remove-sudo-password');
  if (!form || !input || !error || !saveButton || !removeButton || form.dataset.bound) return;
  form.dataset.bound = 'true';

  const save = async (): Promise<void> => {
    error.hidden = true;
    saveButton.disabled = true;
    try {
      const response = await fetch(ENDPOINT, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ sudoPassword: input.value }),
      });
      if (!response.ok) {
        const body = (await response.json().catch(() => null)) as { error?: string } | null;
        throw new Error(body?.error ?? `HTTP ${response.status}`);
      }
      input.value = '';
      await refreshSudoPasswordSettings();
    } catch (err) {
      error.textContent = err instanceof Error ? err.message : String(err);
      error.hidden = false;
    } finally {
      saveButton.disabled = false;
    }
  };

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    if (input.value && !saveButton.disabled) void save();
  });

  removeButton.addEventListener('click', () => {
    void showConfirm('Remove the stored sudo password from this machine?').then(
      async (confirmed) => {
        if (!confirmed) return;
        await fetch(ENDPOINT, { method: 'DELETE', credentials: 'same-origin' });
        await refreshSudoPasswordSettings();
      },
    );
  });
}
