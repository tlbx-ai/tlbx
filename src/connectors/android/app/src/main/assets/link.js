// Installed at document start only on the configured Link and workspace origins.
(() => {
  const port = window.tlbxAndroid;
  if (!port) return;
  const send = (type, fields = {}) => port.postMessage(JSON.stringify({ type, ...fields }));
  const main = window === window.top;

  // Make the platform available before the workspace bundle initializes.
  if (!main) {
    const mark = () => { document.documentElement.dataset.tlbxAndroid = '1'; };
    if (document.documentElement) mark();
    else {
      const observer = new MutationObserver(() => {
        if (!document.documentElement) return;
        observer.disconnect();
        mark();
      });
      observer.observe(document, { childList: true });
    }
  }

  async function join({ key, scope, origin }) {
    if (location.origin !== origin || !document.querySelector('#overview-view:not(.hidden)')) return false;
    document.querySelector('#btn-join-scope-open')?.click();
    const field = document.querySelector('#m-invite');
    const submit = document.querySelector('#m-submit');
    if (!field || !submit) return false;
    field.value = key;
    field.blur();
    submit.click();
    field.value = '';
    for (let i = 0; i < 200; i++) {
      if (document.querySelector('#modal-error')) break;
      if (document.querySelector('#modal.hidden')) {
        return Array.from(document.querySelectorAll('#scopes-root [data-scope]'))
          .some(el => el.dataset.scope === scope);
      }
      await new Promise(resolve => setTimeout(resolve, 100));
    }
    document.querySelector('#m-cancel')?.click();
    return false;
  }

  function portal() {
    const root = document.querySelector('#scopes-root');
    const workspace = document.querySelector('#workspace-view');
    if (!root || !workspace) return;
    const sync = () => {
      if (!root.children.length) return;
      const groups = Array.from(root.querySelectorAll('.scope-section'), section => ({
        id: section.querySelector('[data-action="remove-scope"], [data-action="end-temp"]')?.dataset.scope || '',
        name: section.querySelector('.scope-name')?.textContent || '',
        computers: Array.from(section.querySelectorAll('.box-card:not(.device-card)'), card => ({
          node: card.dataset.node || '',
          name: card.querySelector('.box-name')?.textContent || '',
          platform: card.querySelector('.box-sub')?.textContent.split(' · ')[1] || '',
          online: card.dataset.action === 'connect-box',
        })),
      }));
      send('portal', { groups, active: !workspace.classList.contains('hidden') });
    };
    port.onmessage = async event => {
      const data = JSON.parse(event.data);
      if (data.type === 'join') {
        send('joined', { ok: await join(data).catch(() => false) });
        return;
      }
      if (data.type !== 'connect' && data.type !== 'remove') return;
      const action = data.type === 'connect' ? 'connect-box' : 'remove-scope';
      const target = Array.from(root.querySelectorAll('[data-action]')).find(el =>
        el.dataset.action === action && el.dataset.scope === data.scope &&
          (data.type === 'remove' || el.dataset.node === data.node));
      if (!target) return send('refresh');
      target.click();
      if (data.type === 'remove') document.querySelector('#m-confirm')?.click();
    };
    const observer = new MutationObserver(sync);
    observer.observe(root, { childList: true, subtree: true, attributes: true });
    observer.observe(workspace, { attributeFilter: ['class'] });
    window.addEventListener('pageshow', sync);
    sync();
  }

  function terminal() {
    const app = document.querySelector('#app.terminal-page');
    const header = document.querySelector('#mobile-topbar');
    if (!app || !header) return;
    const root = document.documentElement;
    const settings = document.createElement('button');
    settings.className = 'sidebar-header-icon-btn';
    settings.type = 'button';
    settings.innerHTML = '<svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><rect x="5" y="2" width="14" height="20" rx="3"/><path d="M10 18h4"/></svg>';
    settings.onclick = event => {
      if (event.isTrusted) send('settings', { consent: root.dataset.tlbxConsent === '1' });
    };
    document.querySelector('#btn-settings')?.before(settings);

    const syncFocus = () => send('focus', {
      active: root.dataset.tlbxKeys === '1' && !!document.activeElement?.matches(
        'textarea.xterm-helper-textarea, textarea.tlbx-terminal-input-proxy'),
    });
    document.addEventListener('focusin', syncFocus);
    document.addEventListener('focusout', () => setTimeout(syncFocus, 0));
    new MutationObserver(syncFocus).observe(root, { attributeFilter: ['data-tlbx-fold-keys', 'data-tlbx-keys'] });

    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = 1;
    const ctx = canvas.getContext('2d', { willReadFrequently: true });
    let previous = '';
    function syncTheme() {
      const style = getComputedStyle(app);
      const base = style.getPropertyValue('--bg-terminal').trim() || '#0b0d12';
      const top = getComputedStyle(header).backgroundColor;
      const bottom = style.getPropertyValue('--terminal-ui-background').trim() || base;
      const current = [base, top, bottom].join('|');
      if (current === previous || !ctx) return;
      previous = current;
      const rgb = color => {
        for (const layer of ['#0b0d12', base, color]) {
          ctx.fillStyle = layer;
          ctx.fillRect(0, 0, 1, 1);
        }
        const [r, g, b] = ctx.getImageData(0, 0, 1, 1).data;
        return (r << 16) | (g << 8) | b;
      };
      send('theme', { top: rgb(top), bottom: rgb(bottom) });
    }
    const colors = new MutationObserver(syncTheme);
    for (const node of [root, document.body, app, header]) {
      colors.observe(node, { attributeFilter: ['class', 'style', 'data-theme'] });
    }
    port.onmessage = event => {
      const data = JSON.parse(event.data);
      if (data.type === 'key') {
        window.dispatchEvent(new CustomEvent('tlbx:terminal-key', { detail: data.key }));
      } else if (data.type === 'revoke') {
        if (!window.dispatchEvent(new Event('tlbx:revoke-ai-consent', { cancelable: true }))) send('revoked');
      } else if (data.type === 'layout') {
        settings.title = data.title;
        settings.setAttribute('aria-label', data.title);
        if (data.hasHinge && !root.dataset.tlbxFoldKeys) root.dataset.tlbxFoldKeys = '1';
        root.toggleAttribute('data-tlbx-native-keys', data.keys);
        root.toggleAttribute('data-tlbx-prompt-only', data.promptOnly);
        for (const edge of ['start', 'end']) {
          if (data[edge] == null) root.style.removeProperty('--tlbx-fold-' + edge);
          else root.style.setProperty('--tlbx-fold-' + edge, String(data[edge]));
        }
        if (data.fold) root.dataset.tlbxFold = data.fold;
        else delete root.dataset.tlbxFold;
      }
    };
    const ready = () => {
      send('workspace');
      syncFocus();
      previous = '';
      syncTheme();
    };
    window.addEventListener('pagehide', () => send('leave'));
    window.addEventListener('pageshow', event => { if (event.persisted) ready(); });
    ready();
  }

  document.addEventListener('DOMContentLoaded', main ? portal : terminal, { once: true });
})();
