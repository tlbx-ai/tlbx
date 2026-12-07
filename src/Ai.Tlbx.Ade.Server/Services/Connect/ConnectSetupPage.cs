namespace Ai.Tlbx.Ade.Server.Services.Connect;

internal static class ConnectSetupPage
{
    public const string Html = """
        <section id="connect-setup" class="settings-section">
          <h3 data-i18n="connect.setup.title">tlbx Link</h3>
          <p class="setting-hint" data-i18n="connect.setup.description">Use this computer from another browser. One Link key opens every computer you set up with it.</p>
          <p id="connect-setup-status" class="setting-hint" role="status" aria-live="polite">Loading connection status…</p>
          <form id="connect-setup-unlock">
            <div class="setting-row"><label for="connect-setup-password" data-i18n="connect.setup.password">Installation password</label>
              <input id="connect-setup-password" type="password" autocomplete="current-password" maxlength="1024" required></div>
            <div class="connect-setup-actions"><button type="submit" class="btn-secondary" data-i18n="connect.setup.unlock">Unlock key setup</button></div>
          </form>
          <form id="connect-setup-form" hidden>
            <div class="setting-row"><label for="connect-setup-name" data-i18n="connect.setup.name">Computer name</label><input id="connect-setup-name" type="text" maxlength="100" autocomplete="off" required></div>
            <div class="setting-row"><label for="connect-setup-server" data-i18n="connect.setup.server">Link server</label><input id="connect-setup-server" type="url" value="https://lnk.tlbx.ai" autocomplete="off" required></div>
            <p id="connect-setup-replacement" class="setting-hint" data-i18n="connect.setup.replacement" hidden>Setting up again replaces this computer's Link registration and disconnects current browsers.</p>
            <div id="connect-setup-choice" class="connect-setup-actions">
              <button id="connect-setup-create" type="button" class="btn-primary" data-i18n="connect.setup.create">Create new Link key</button>
              <button id="connect-setup-existing" type="button" class="btn-secondary" data-i18n="connect.setup.useExisting">Use existing Link key</button>
              <button id="connect-setup-disconnect" type="button" class="btn-secondary" data-i18n="connect.setup.remove" hidden>Remove Link keys</button>
            </div>
            <p id="connect-setup-choice-hint" class="setting-hint" data-i18n="connect.setup.choiceHint">Create a new Link key for your first computer. Use your existing Link key for every further computer.</p>
            <div id="connect-setup-generated" hidden>
              <div class="setting-row"><label for="connect-setup-new-key" data-i18n="connect.setup.newKey">Your new Link key</label>
                <input id="connect-setup-new-key" type="text" readonly autocomplete="off" spellcheck="false"></div>
              <p class="setting-hint" data-i18n="connect.setup.storeHint">Store this key now in your password manager or another safe place. tlbx does not keep it. You need it in the Link app and to add further computers.</p>
              <div class="connect-setup-actions">
                <button id="connect-setup-copy" type="button" class="btn-secondary" data-i18n="connect.setup.copy">Copy key</button>
                <button id="connect-setup-download" type="button" class="btn-secondary" data-i18n="connect.setup.download">Download key</button>
                <button id="connect-setup-stored" type="button" class="btn-primary" data-i18n="connect.setup.stored">I have stored the key</button>
              </div>
            </div>
            <div id="connect-setup-entry" hidden>
              <div class="setting-row"><label for="connect-setup-key" data-i18n="connect.setup.keyInput">Link key</label>
                <input id="connect-setup-key" type="password" autocomplete="off" spellcheck="false" maxlength="200" placeholder="tlbx-k2-…"></div>
              <input id="connect-setup-file" type="file" accept=".txt,text/plain" hidden>
              <p id="connect-setup-reproduce" class="setting-hint" data-i18n="connect.setup.reproduceHint" hidden>Paste the key from where you stored it. This confirms that it was saved correctly.</p>
              <p id="connect-setup-warning" class="setting-hint"></p>
              <div class="connect-setup-actions">
                <button id="connect-setup-load-file" type="button" class="btn-secondary" data-i18n="connect.setup.loadFile">Load key file</button>
                <button id="connect-setup-activate" type="submit" class="btn-primary" data-i18n="connect.setup.activate" disabled>Activate Link on this computer</button>
                <button id="connect-setup-back" type="button" class="btn-secondary" data-i18n="connect.setup.back">Back</button>
              </div>
            </div>
          </form>
          <p class="setting-hint"><span data-i18n="connect.setup.localOnly">Local setup only. tlbx keeps only keys derived for this computer in its protected storage, never the Link key.</span> <a href="/connect-licenses.txt" target="_blank" rel="noopener" data-i18n="connect.setup.licenses">Transport licenses</a></p>
        </section>
        """;

    public const string JavaScript = """
        'use strict';
        (() => {
        const root = document.querySelector('#connect-setup');
        const t = key => window.__tlbxI18n.t(key);
        const find = id => root.querySelector('#connect-setup-' + id);
        const status = find('status'), unlock = find('unlock'), form = find('form'), password = find('password');
        const generatedPanel = find('generated'), entry = find('entry'), newKey = find('new-key'), keyInput = find('key'), activate = find('activate');
        let unlockToken = null, generated = null, unlockTimer, stopped = false, state, generation = 0;
        status.textContent = t('connect.setup.loading');
        const normalize = value => value.replace(/[\s-]/g, '').toUpperCase();
        function forgetKey() {
          generated = null; newKey.value = ''; keyInput.value = ''; find('file').value = ''; find('copy').textContent = t('connect.setup.copy');
          generatedPanel.hidden = true; entry.hidden = true; find('reproduce').hidden = true; activate.disabled = true;
          find('choice').hidden = false; find('choice-hint').hidden = false;
          find('create').disabled = false; find('existing').disabled = false;
        }
        function lock() { unlockToken = null; forgetKey(); form.hidden = true; unlock.hidden = false; password.value = ''; clearTimeout(unlockTimer); }
        async function request(path, body) {
          const response = await fetch(path, {method:body === undefined ? 'GET' : 'POST', cache:'no-store',
            headers:body === undefined ? {} : {'Content-Type':'application/json'}, body:body === undefined ? undefined : JSON.stringify(body)});
          if (!response.ok) { let problem; try { problem = await response.json(); } catch {} throw new Error(problem?.detail || t(response.status === 401 ? 'connect.setup.signIn' : 'connect.setup.requestFailed')); }
          return response.status === 204 ? null : response.json();
        }
        function linkOrigin() { try { return new URL(find('server').value.trim()).origin; } catch { return 'https://lnk.tlbx.ai'; } }
        function translateState() {
          status.textContent = state.lastError || (state.online ? t('connect.setup.connected').replace('{host}', new URL(state.serverUrl).host) : t(state.configured ? 'connect.setup.waiting' : 'connect.setup.empty'));
          find('warning').textContent = t('connect.setup.keyWarning').replace('{origin}', linkOrigin());
        }
        function show(next) {
          state = next;
          const nameInput = find('name');
          if (state.name) nameInput.value = state.name;
          else if (!nameInput.value.trim() && state.defaultName) nameInput.value = state.defaultName;
          let serverUrl = 'https://lnk.tlbx.ai';
          if (state.serverUrl) {
            try { const parsed = new URL(state.serverUrl); if (parsed.hostname.toLowerCase() !== 'connect.tlbx.ai') serverUrl = state.serverUrl; } catch {}
          }
          find('server').value = serverUrl;
          translateState();
          find('disconnect').hidden = !state.configured;
          find('replacement').hidden = !state.configured;
        }
        function openEntry(reproduce) {
          find('choice').hidden = true; find('choice-hint').hidden = true; generatedPanel.hidden = true;
          find('create').disabled = true; find('existing').disabled = true;
          entry.hidden = false; find('reproduce').hidden = !reproduce; keyInput.value = ''; find('file').value = ''; activate.disabled = true;
          find('warning').textContent = t('connect.setup.keyWarning').replace('{origin}', linkOrigin());
          keyInput.focus();
        }
        find('server').addEventListener('input', () => { find('warning').textContent = t('connect.setup.keyWarning').replace('{origin}', linkOrigin()); });
        unlock.addEventListener('submit', async event => {
          event.preventDefault(); const button = unlock.querySelector('button'); button.disabled = true;
          const attempt = generation;
          try { const grant = await request('/api/connect/unlock', {password:password.value}); if (attempt !== generation) return; unlockToken = grant.unlockToken;
            if (state) show(state);
            unlock.hidden = true; form.hidden = false; unlockTimer = setTimeout(lock, grant.expiresIn * 1000); find('name').focus();
          } catch(error) { if (attempt === generation) { lock(); status.textContent = error.message; } }
          finally { if (attempt === generation) { password.value = ''; button.disabled = false; } }
        });
        find('create').addEventListener('click', async () => {
          const button = find('create'), attempt = generation; button.disabled = true;
          try { const result = await request('/api/connect/generate', {unlockToken}); if (attempt !== generation) return;
            generated = result.key; newKey.value = generated;
            find('choice').hidden = true; find('choice-hint').hidden = true; generatedPanel.hidden = false; newKey.select();
          } catch(error) { if (attempt === generation) status.textContent = error.message; }
          finally { if (attempt === generation) button.disabled = false; }
        });
        find('copy').addEventListener('click', async () => {
          if (!generated) return;
          try { await navigator.clipboard.writeText(generated); find('copy').textContent = t('connect.setup.copied'); }
          catch { newKey.select(); }
        });
        find('download').addEventListener('click', () => {
          if (!generated) return;
          const slug = (find('name').value.trim() || state?.defaultName || 'tlbx').toLowerCase().replace(/[^a-z0-9_-]+/g, '-').replace(/^-+|-+$/g, '') || 'tlbx';
          const url = URL.createObjectURL(new Blob([generated + '\n'], { type: 'text/plain;charset=utf-8' }));
          const a = document.createElement('a'); a.href = url; a.download = slug + '-tlbx-link-key.txt';
          document.body.appendChild(a); a.click(); a.remove();
          setTimeout(() => URL.revokeObjectURL(url), 1000);
        });
        find('load-file').addEventListener('click', () => find('file').click());
        find('file').addEventListener('change', async () => {
          const file = find('file').files?.[0];
          if (!file || file.size > 4096) return;
          keyInput.value = (await file.text()).trim();
          find('file').value = '';
          keyInput.dispatchEvent(new Event('input'));
        });
        find('stored').addEventListener('click', () => { if (generated) { newKey.value = ''; openEntry(true); } });
        find('existing').addEventListener('click', () => { generated = null; openEntry(false); });
        find('back').addEventListener('click', forgetKey);
        keyInput.addEventListener('input', () => {
          const value = normalize(keyInput.value);
          const matches = generated ? value === normalize(generated) : value.startsWith('TLBXK2') && value.length >= 61;
          activate.disabled = !matches;
          if (generated && value.length >= normalize(generated).length && !matches) status.textContent = t('connect.setup.mismatch');
          else if (state) translateState();
        });
        form.addEventListener('submit', async event => {
          event.preventDefault(); if (activate.disabled) return;
          const token = unlockToken, attempt = generation; activate.disabled = true;
          try { await request('/api/connect/activate', {unlockToken:token, key:keyInput.value.trim(), name:find('name').value.trim(), serverUrl:find('server').value.trim()});
            if (attempt !== generation) return; lock(); show(await request('/api/connect/status'));
          } catch(error) { if (attempt === generation) { lock(); status.textContent = error.message; } }
        });
        find('disconnect').addEventListener('click', async () => {
          const button = find('disconnect'), token = unlockToken, attempt = generation; button.disabled = true;
          try { await request('/api/connect/disconnect', {unlockToken:token}); if (attempt !== generation) return; show(await request('/api/connect/status')); }
          catch(error) { if (attempt === generation) status.textContent = error.message; }
          finally { if (attempt === generation) { lock(); button.disabled = false; } }
        });
        window.addEventListener('tlbx-connect-setup-close', () => {
          generation++; lock();
          for (const button of root.querySelectorAll('button')) button.disabled = false;
          activate.disabled = true;
        });
        window.addEventListener('tlbx-connect-setup-open', () => {
          const attempt = generation;
          request('/api/connect/status').then(next => { if (attempt === generation) show(next); }).catch(error => { if (attempt === generation) status.textContent = error.message; });
        });
        document.addEventListener('tlbx-locale-changed', () => { if (state) translateState(); });
        window.addEventListener('pagehide', () => { stopped = true; generation++; lock(); });
        request('/api/connect/status').then(state => { if (!stopped) show(state); }).catch(error => { if (!stopped) status.textContent = error.message; });
        })();
        """;
}
