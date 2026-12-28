// Installed at document start only on the configured Link and workspace origins.
(() => {
  const port = window.tlbxAndroid;
  if (!port) return;
  const send = (type, fields = {}) => port.postMessage(JSON.stringify({ type, ...fields }));
  const main = window === window.top;

  // Make the platform available before the workspace bundle initializes.
  const activeNotifs = new Map();
  let notifPermission = window.__tlbxAndroidNotifPerm || 'default';
  const pendingPermResolvers = [];

  const HYDRATE_STYLE_CSS =
    'html[data-tlbx-hydrating="1"] #empty-state,html[data-tlbx-hydrating="1"] #touch-controller{display:none!important}' +
    'html[data-tlbx-hydrating="1"]:not(.tlbx-app-refreshing) body::after{content:"";position:fixed;left:50%;top:50%;width:36px;height:36px;margin:-18px 0 0 -18px;border-radius:50%;border:2px solid rgba(255,255,255,.12);border-top-color:rgba(255,255,255,.78);pointer-events:none;z-index:40;animation:tlbx-hydrate-spin .85s linear infinite}' +
    '@keyframes tlbx-hydrate-spin{to{transform:rotate(360deg)}}';

  if (!main) {
    const mark = () => {
      document.documentElement.dataset.tlbxAndroid = '1';
      document.documentElement.dataset.tlbxHydrating = '1';
      if (!document.getElementById('tlbx-android-hydrate-style') && document.head) {
        const s = document.createElement('style');
        s.id = 'tlbx-android-hydrate-style';
        s.textContent = HYDRATE_STYLE_CSS;
        document.head.appendChild(s);
      }
    };
    if (document.documentElement) mark();
    else {
      const observer = new MutationObserver(() => {
        if (!document.documentElement) return;
        observer.disconnect();
        mark();
      });
      observer.observe(document, { childList: true });
    }

    // Android WebView does not provide window.Notification; bridge browser Notification API
    // calls cleanly to native Android NotificationManager (with tap-to-open-session support).
    if (!('Notification' in window) || typeof window.Notification !== 'function') {
      let nextNotifSeq = 1;
      class AndroidNotification extends EventTarget {
        static get permission() { return notifPermission; }
        static get maxActions() { return 0; }
        static requestPermission(callback) {
          if (notifPermission === 'granted') {
            if (typeof callback === 'function') try { callback('granted'); } catch {}
            return Promise.resolve('granted');
          }
          return new Promise(resolve => {
            pendingPermResolvers.push(result => {
              if (typeof callback === 'function') try { callback(result); } catch {}
              resolve(result);
            });
            try { send('requestNotifPermission'); } catch {}
          });
        }
        constructor(title, options = {}) {
          super();
          this._id = 'n-' + (nextNotifSeq++);
          this.title = String(title ?? '');
          this.body = String(options?.body ?? '');
          this.tag = String(options?.tag ?? '');
          this.icon = String(options?.icon ?? '');
          this.requireInteraction = Boolean(options?.requireInteraction);
          this.silent = Boolean(options?.silent);
          this.data = options?.data ?? null;
          this.onclick = null;
          this.onclose = null;
          this.onerror = null;
          this.onshow = null;
          activeNotifs.set(this._id, this);
          if (this.tag) activeNotifs.set('tag:' + this.tag, this);
          if (notifPermission === 'granted' && !this.silent) {
            try {
              send('notify', {
                id: this._id,
                tag: this.tag,
                title: this.title,
                body: this.body,
                important: this.requireInteraction,
              });
            } catch {}
            queueMicrotask(() => {
              const ev = new Event('show');
              this.dispatchEvent(ev);
              this.onshow?.(ev);
            });
          }
        }
        close() {
          activeNotifs.delete(this._id);
          if (this.tag && activeNotifs.get('tag:' + this.tag) === this) activeNotifs.delete('tag:' + this.tag);
          try { send('notifyCancel', { id: this._id, tag: this.tag }); } catch {}
          const ev = new Event('close');
          this.dispatchEvent(ev);
          this.onclose?.(ev);
        }
      }
      window.Notification = AndroidNotification;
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
      const active = !workspace.classList.contains('hidden');
      if (!root.children.length && !active) return;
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
      send('portal', { groups, active });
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

    // ---- Wear OS / Pixel Watch telemetry & remote action bridge ----
    let lastWatchJson = '';
    let watchTimer = null;
    let watchSyncInFlight = false;
    let watchSyncQueuedForce = false;
    let watchSyncQueued = false;
    let watchPollInterval = null;

    function trimText(value, maxLen = 140) {
      const clean = String(value || '').replace(/\s+/g, ' ').trim();
      return clean.length > maxLen ? clean.slice(0, maxLen - 1) + '…' : clean;
    }

    function stripMarkdown(raw) {
      return String(raw || '')
        .replace(/```[\s\S]*?```/g, ' [code] ')
        .replace(/`([^`]+)`/g, '$1')
        .replace(/!\[[^\]]*\]\([^)]*\)/g, '')
        .replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
        .replace(/^\s{0,3}(?:#{1,6}|>|-|\*|\d+\.)\s+/gm, '')
        .replace(/[*_~]+/g, '')
        .replace(/\s+/g, ' ')
        .trim();
    }

    function sessionTitle(session) {
      return trimText(
        session.topic || session.name || session.terminalTitle || session.foregroundDisplayName || session.id || 'Session',
        96,
      );
    }

    function sessionProfile(session) {
      return trimText(
        session.profileHint || session.supervisor?.profile || session.foregroundProcessIdentity || session.shellType || '',
        20,
      );
    }

    function isSessionActive(session) {
      const sup = session.supervisor || {};
      const state = String(sup.state || '').toLowerCase();
      if (state === 'busy-turn' || state === 'running' || state === 'starting') return true;
      if (state === 'idle-prompt' || state === 'idle' || state === 'done') return false;
      if (typeof sup.currentHeat === 'number' && sup.currentHeat > 0.15) return true;
      if (typeof sup.textActivityAgeMs === 'number' && sup.textActivityAgeMs < 15000) return true;
      return false;
    }

    function sessionLastTimestamp(session) {
      const sup = session.supervisor || {};
      const candidates = [sup.lastTextOutputAt, sup.lastOutputAt, sup.lastInputAt, session.createdAt];
      let latest = 0;
      for (const value of candidates) {
        if (typeof value === 'string' && value.length > 0) {
          const parsed = Date.parse(value);
          if (!Number.isNaN(parsed) && parsed > latest) latest = parsed;
        }
      }
      return latest;
    }

    function isAcpSession(session) {
      return Boolean(session && (session.appServerControlOnly || session.hasAppServerControlHistory || session.agentControlled));
    }

    function readDomAcpApprovals() {
      const panels = Array.from(document.querySelectorAll('.agent-request-panel-open'));
      return panels.map((panel, index) => {
        const summary = trimText(
          panel.querySelector('.agent-request-summary')?.textContent ||
            panel.querySelector('.agent-request-question')?.textContent ||
            panel.querySelector('.agent-request-eyebrow')?.textContent ||
            'Agent approval',
          120,
        );
        const tool = trimText(panel.querySelector('.agent-request-tool')?.textContent || '', 60);
        const canApprove = !!panel.querySelector('.agent-view-btn-primary:not(:disabled)');
        return {
          kind: 'acp',
          id: `dom-acp-${index}`,
          sessionId: '',
          peerNodeId: '',
          label: tool || 'Agent',
          purpose: summary,
          command: '',
          requiresPassword: false,
          canApprove,
        };
      });
    }

    function readHostName() {
      const raw = document.querySelector('#server-hostname, .mobile-topbar-host, [data-host-name]')?.textContent
        || document.title
        || '';
      const clean = trimText(
        raw
          .replace(/\s*[-–—|·]\s*tlbx.*$/i, '')
          .replace(/^tlbx\s*[-–—|·]?\s*/i, '')
          .replace(/^[\s\-–—|·]+|[\s\-–—|·]+$/g, ''),
        40,
      );
      return clean || 'tlbx';
    }

    async function fetchJsonSafe(url) {
      try {
        const res = await fetch(url, { credentials: 'same-origin', cache: 'no-store' });
        if (!res.ok) return null;
        return await res.json();
      } catch {
        return null;
      }
    }

    async function emitWatchState(force = false) {
      if (watchSyncInFlight) {
        watchSyncQueued = true;
        if (force) watchSyncQueuedForce = true;
        return;
      }
      watchSyncInFlight = true;
      try {
        const [sessionsPayload, elevatedPayload] = await Promise.all([
          fetchJsonSafe('/api/sessions'),
          fetchJsonSafe('/api/elevated/snapshot'),
        ]);

        const rawSessions = Array.isArray(sessionsPayload)
          ? sessionsPayload
          : Array.isArray(sessionsPayload?.sessions)
            ? sessionsPayload.sessions
            : [];
        const visibleSessions = rawSessions.filter(s => s && s.isRunning !== false && !s.isBackground);
        const allSessions = visibleSessions.length > 0 ? visibleSessions : rawSessions.filter(s => s && s.isRunning !== false);
        allSessions.sort((a, b) => sessionLastTimestamp(b) - sessionLastTimestamp(a));

        const activeList = [];
        const inactiveList = [];
        for (const session of allSessions) {
          if (isSessionActive(session)) activeList.push(session);
          else inactiveList.push(session);
        }

        const lastInactive = inactiveList[0] || null;
        const secondInactive = inactiveList[1] || null;

        const approvals = [];
        const elevatedItems = Array.isArray(elevatedPayload?.items)
          ? elevatedPayload.items
          : Array.isArray(elevatedPayload)
            ? elevatedPayload
            : [];
        for (const item of elevatedItems) {
          if (!item || item.state !== 'pending') continue;
          const cmd = trimText([item.executable, ...(Array.isArray(item.args) ? item.args : [])].filter(Boolean).join(' '), 90);
          approvals.push({
            kind: 'elevated',
            id: String(item.requestId || ''),
            sessionId: String(item.sessionId || ''),
            peerNodeId: String(item.originPeerNodeId || ''),
            label: trimText(item.sessionLabel || item.originPeerName || item.hostPrivilegeLabel || 'Elevated', 40),
            purpose: trimText(item.purpose || cmd || 'Elevated command', 120),
            command: cmd,
            requiresPassword: item.requiresPassword === true,
            canApprove: item.requiresPassword !== true,
          });
        }

        for (const acp of readDomAcpApprovals()) {
          approvals.push(acp);
        }

        const topSessions = allSessions.slice(0, 8);
        const compactSessions = topSessions.map(s => ({
          id: String(s.id || ''),
          topic: sessionTitle(s),
          active: isSessionActive(s),
          needsAttention: s.supervisor?.needsAttention === true,
          profile: sessionProfile(s),
          isAcp: isAcpSession(s),
          output: trimText(stripMarkdown(s.supervisor?.programMessage || ''), 150),
        }));

        const attentionSession = allSessions.find(s => s.supervisor?.needsAttention) || null;
        const focusSession = attentionSession || lastInactive || activeList[0] || null;
        const focusState = approvals.length > 0
          ? 'approval'
          : attentionSession
            ? 'attention'
            : lastInactive
              ? 'ready'
              : activeList.length > 0
                ? 'working'
                : 'idle';
        const focusOutput = trimText(stripMarkdown(focusSession?.supervisor?.programMessage || ''), 150);

        const payload = {
          connected: true,
          hostName: readHostName(),
          totalSessions: allSessions.length,
          activeSessions: activeList.length,
          inactiveSessions: inactiveList.length,
          lastInactiveTopic: lastInactive ? sessionTitle(lastInactive) : '',
          lastInactiveSessionId: lastInactive ? String(lastInactive.id || '') : '',
          secondInactiveTopic: secondInactive ? sessionTitle(secondInactive) : '',
          focusState,
          focusTopic: focusSession ? sessionTitle(focusSession) : '',
          focusProfile: focusSession ? sessionProfile(focusSession) : '',
          focusSessionId: focusSession ? String(focusSession.id || '') : '',
          focusOutput,
          approvals,
          sessions: compactSessions,
          updatedAt: Date.now(),
        };

        const fingerprint = JSON.stringify({ ...payload, updatedAt: 0 });
        if (force || fingerprint !== lastWatchJson) {
          lastWatchJson = fingerprint;
          send('watchState', payload);
        }
      } finally {
        watchSyncInFlight = false;
        if (watchSyncQueued) {
          const nextForce = watchSyncQueuedForce;
          watchSyncQueued = false;
          watchSyncQueuedForce = false;
          void emitWatchState(nextForce);
        }
      }
    }

    function scheduleWatchSync(delayMs = 250) {
      if (watchTimer) clearTimeout(watchTimer);
      watchTimer = setTimeout(() => {
        watchTimer = null;
        void emitWatchState(false);
      }, delayMs);
    }

    async function handleApprovalDecision(data) {
      const kind = String(data.kind || '');
      const approve = data.approve === true;
      if (kind === 'elevated' && data.id) {
        const peer = String(data.peerNodeId || '').trim();
        const id = encodeURIComponent(String(data.id));
        const base = peer
          ? `/api/connect/v3/peer-proxy/${encodeURIComponent(peer)}/api/elevated/${id}`
          : `/api/elevated/${id}`;
        const endpoint = approve ? `${base}/approve` : `${base}/deny`;
        const init = {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(approve ? { sudoPassword: null, rememberSudoPassword: false } : {}),
        };
        await fetch(endpoint, init).catch(() => null);
      } else if (kind === 'acp') {
        const index = Number(String(data.id || '').replace(/^dom-acp-/, ''));
        const panels = Array.from(document.querySelectorAll('.agent-request-panel-open'));
        const panel = Number.isInteger(index) && panels[index] ? panels[index] : panels[0];
        if (panel) {
          const btn = approve
            ? panel.querySelector('.agent-view-btn-primary:not(:disabled)')
            : panel.querySelector('.agent-request-button-row button:not(.agent-view-btn-primary):not(:disabled)');
          btn?.click();
        }
      }
      setTimeout(() => void emitWatchState(true), 350);
    }

    async function handleSendPrompt(data) {
      const text = String(data.text || '').trim();
      if (!text) return;
      let sessionId = String(data.sessionId || '').trim();
      if (!sessionId) {
        const sessionsPayload = await fetchJsonSafe('/api/sessions');
        const list = Array.isArray(sessionsPayload?.sessions) ? sessionsPayload.sessions : [];
        sessionId = String(list[0]?.id || '');
      }
      if (!sessionId) return;
      await fetch(`/api/sessions/${encodeURIComponent(sessionId)}/input/prompt`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ prompt: text, submit: true }),
      }).catch(() => null);
      setTimeout(() => void emitWatchState(true), 400);
    }

    async function handleInstantSession(data) {
      const text = String(data.text || '').trim();
      if (!text) {
        send('instantSessionResult', { ok: false, error: 'Empty prompt' });
        return;
      }
      try {
        const [settings, installations] = await Promise.all([
          fetchJsonSafe('/api/settings'),
          fetchJsonSafe('/api/agent-controller/installations'),
        ]);
        const startDir = String(
          settings?.defaultAgentStartDir || settings?.defaultWorkingDirectory || '',
        ).trim();
        const installedList = Array.isArray(installations) ? installations : [];
        const preferred =
          installedList.find(i => /codex/i.test(String(i?.profile || ''))) ||
          installedList.find(i => /antigravity|claude|gemini/i.test(String(i?.profile || ''))) ||
          installedList[0];
        const profile = String(preferred?.profile || 'codex');

        const bootBody = {
          appServerControlOnly: true,
          agentControlled: true,
          injectGuidance: true,
          profile,
        };
        if (startDir) bootBody.workingDirectory = startDir;

        const bootRes = await fetch('/api/workers/bootstrap', {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(bootBody),
        });
        if (!bootRes.ok) {
          send('instantSessionResult', { ok: false, error: `Bootstrap HTTP ${bootRes.status}` });
          return;
        }
        const bootJson = await bootRes.json().catch(() => null);
        const sessionId = String(
          bootJson?.session?.id || bootJson?.sessionId || bootJson?.id || '',
        ).trim();
        if (!sessionId) {
          send('instantSessionResult', { ok: false, error: 'Missing session ID' });
          return;
        }

        const turnRes = await fetch(`/api/sessions/${encodeURIComponent(sessionId)}/agent-control/turn`, {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ text }),
        });
        send('instantSessionResult', {
          ok: turnRes.ok,
          sessionId,
          error: turnRes.ok ? '' : `Turn HTTP ${turnRes.status}`,
        });
        setTimeout(() => void emitWatchState(true), 400);
      } catch (err) {
        send('instantSessionResult', { ok: false, error: String(err) });
      }
    }

    async function handleSendCtrlC(data) {
      const sessionId = String(data.sessionId || '').trim();
      if (!sessionId) return;
      await fetch(`/api/sessions/${encodeURIComponent(sessionId)}/input/keys`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ keys: ['C-c'] }),
      }).catch(() => null);
      setTimeout(() => void emitWatchState(true), 400);
    }

    async function handleInterruptSession(data) {
      const sessionId = String(data.sessionId || '').trim();
      if (!sessionId) return;
      const id = encodeURIComponent(sessionId);
      if (data.isAcp === true) {
        await fetch(`/api/sessions/${id}/agent-control/interrupt`, {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({}),
        }).catch(() => null);
      } else {
        await handleSendCtrlC(data);
        return;
      }
      setTimeout(() => void emitWatchState(true), 400);
    }

    async function handleSessionHistory(data) {
      const sessionId = String(data.sessionId || '').trim();
      if (!sessionId) return;
      const sessionsPayload = await fetchJsonSafe('/api/sessions');
      const rawSessions = Array.isArray(sessionsPayload)
        ? sessionsPayload
        : Array.isArray(sessionsPayload?.sessions)
          ? sessionsPayload.sessions
          : [];
      const session = rawSessions.find(s => s && String(s.id) === sessionId) || null;
      const acp = session ? isAcpSession(session) : true;
      const active = session ? isSessionActive(session) : false;
      const id = encodeURIComponent(sessionId);
      const items = [];

      if (acp) {
        const history = await fetchJsonSafe(
          `/api/sessions/${id}/agent-control/history?count=12&includeMetadata=false&order=newestFirst`,
        );
        const entries = Array.isArray(history?.history) ? [...history.history].reverse() : [];
        for (const entry of entries) {
          if (!entry) continue;
          const kind = String(entry.kind || entry.role || '').toLowerCase();
          if (kind !== 'user' && kind !== 'assistant') continue;
          const text = trimText(stripMarkdown(entry.body || entry.text || ''), 480);
          if (!text) continue;
          items.push({ role: kind === 'user' ? 'user' : 'assistant', text });
        }
        const streamText = typeof history?.streams?.assistantText === 'string'
          ? trimText(stripMarkdown(history.streams.assistantText), 480)
          : '';
        if (streamText) {
          const last = items[items.length - 1];
          if (!last || last.role !== 'assistant' || last.text !== streamText) {
            items.push({ role: 'assistant', text: streamText });
          }
        }
      } else {
        try {
          const res = await fetch(`/api/sessions/${id}/buffer/tail?lines=36&stripAnsi=true`, {
            credentials: 'same-origin',
            cache: 'no-store',
          });
          if (res.ok) {
            const raw = (await res.text()).replace(/\r/g, '').trim();
            if (raw) {
              const tailLines = raw.split('\n').slice(-28).join('\n');
              items.push({ role: 'terminal', text: tailLines.slice(-1800) });
            }
          }
        } catch {
          // ignore
        }
      }

      send('sessionHistory', {
        sessionId,
        isAcp: acp,
        active,
        items: items.slice(-12),
      });
    }

    async function handleWatchVoiceStart(data) {
      const bridge = window.__tlbxWatchVoice;
      if (!bridge || typeof bridge.start !== 'function') {
        send('watchVoiceEvent', {
          event: { type: 'error', message: 'Voice bridge unavailable on tlbx server' },
        });
        return;
      }
      const sink = {
        onAudio: base64Pcm => send('watchVoiceAudio', { audio: base64Pcm }),
        onClearAudio: () => send('watchVoiceClearAudio'),
        onEvent: ev => send('watchVoiceEvent', { event: ev }),
      };
      const voice = typeof data.voice === 'string' && data.voice.trim() ? data.voice.trim() : undefined;
      try {
        const started = await bridge.start(sink, voice);
        if (!started) {
          send('watchVoiceEvent', {
            event: { type: 'error', message: 'Could not start voice session' },
          });
        }
      } catch (err) {
        send('watchVoiceEvent', {
          event: { type: 'error', message: err instanceof Error ? err.message : 'Voice start failed' },
        });
      }
    }

    async function handleRecordingUploadStart(data) {
      const reqId = String(data.reqId || '');
      try {
        const res = await fetch('/api/ai/recordings/upload/start', {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(data.meta || {}),
        });
        if (!res.ok) {
          send('recordingUploadResult', { reqId, ok: false, error: `HTTP ${res.status}` });
          return;
        }
        const json = await res.json();
        send('recordingUploadResult', {
          reqId,
          ok: true,
          uploadId: String(json?.uploadId || ''),
          alreadyExists: json?.alreadyExists === true,
        });
      } catch (err) {
        send('recordingUploadResult', { reqId, ok: false, error: String(err) });
      }
    }

    async function handleRecordingUploadChunk(data) {
      const reqId = String(data.reqId || '');
      const uploadId = encodeURIComponent(String(data.uploadId || ''));
      try {
        const raw = atob(String(data.chunkBase64 || ''));
        const bytes = new Uint8Array(raw.length);
        for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
        const res = await fetch(`/api/ai/recordings/upload/${uploadId}/chunk`, {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/octet-stream' },
          body: bytes,
        });
        send('recordingUploadResult', { reqId, ok: res.ok, status: res.status });
      } catch (err) {
        send('recordingUploadResult', { reqId, ok: false, error: String(err) });
      }
    }

    async function handleRecordingUploadComplete(data) {
      const reqId = String(data.reqId || '');
      const uploadId = encodeURIComponent(String(data.uploadId || ''));
      try {
        const res = await fetch(`/api/ai/recordings/upload/${uploadId}/complete`, {
          method: 'POST',
          credentials: 'same-origin',
        });
        if (res.ok) {
          window.dispatchEvent(new CustomEvent('tlbx:recordings-changed'));
        }
        send('recordingUploadResult', { reqId, ok: res.ok, status: res.status });
      } catch (err) {
        send('recordingUploadResult', { reqId, ok: false, error: String(err) });
      }
    }

    let watchStartupReady = false;
    let watchLastEmitAt = 0;
    const watchDomObserver = new MutationObserver(() => {
      if (!watchStartupReady) return;
      const since = Date.now() - watchLastEmitAt;
      scheduleWatchSync(since < 5000 ? 5000 - since : 1500);
    });
    const observeIfPresent = selector => {
      const el = document.querySelector(selector);
      if (el) watchDomObserver.observe(el, { childList: true, subtree: true, attributes: true, characterData: true });
    };
    window.addEventListener('tlbx:elevated-state-changed', () => {
      if (watchStartupReady) scheduleWatchSync(300);
    });

    port.onmessage = event => {
      const data = JSON.parse(event.data);
      if (data.type === 'key') {
        window.dispatchEvent(new CustomEvent('tlbx:terminal-key', { detail: data.key }));
      } else if (data.type === 'revoke') {
        if (!window.dispatchEvent(new Event('tlbx:revoke-ai-consent', { cancelable: true }))) send('revoked');
      } else if (data.type === 'watchRefresh') {
        void emitWatchState(true);
      } else if (data.type === 'approvalDecision') {
        void handleApprovalDecision(data);
      } else if (data.type === 'sendPrompt') {
        void handleSendPrompt(data);
      } else if (data.type === 'instantSession') {
        void handleInstantSession(data);
      } else if (data.type === 'sendCtrlC') {
        void handleSendCtrlC(data);
      } else if (data.type === 'interruptSession') {
        void handleInterruptSession(data);
      } else if (data.type === 'sessionHistory') {
        void handleSessionHistory(data);
      } else if (data.type === 'watchVoiceStart') {
        void handleWatchVoiceStart(data);
      } else if (data.type === 'watchVoiceAudio') {
        window.__tlbxWatchVoice?.pushAudio?.(String(data.audio || ''));
      } else if (data.type === 'watchVoiceConfirm') {
        window.__tlbxWatchVoice?.confirmTool?.(String(data.requestId || ''), data.approved === true);
      } else if (data.type === 'watchVoiceStop') {
        void window.__tlbxWatchVoice?.stop?.();
      } else if (data.type === 'recordingUploadStart') {
        void handleRecordingUploadStart(data);
      } else if (data.type === 'recordingUploadChunk') {
        void handleRecordingUploadChunk(data);
      } else if (data.type === 'recordingUploadComplete') {
        void handleRecordingUploadComplete(data);
      } else if (data.type === 'notifPermission') {
        notifPermission = data.permission === 'granted' ? 'granted' : 'denied';
        for (const resolve of pendingPermResolvers.splice(0)) resolve(notifPermission);
      } else if (data.type === 'notifClick') {
        const inst = (data.id && activeNotifs.get(data.id)) || (data.tag && activeNotifs.get('tag:' + data.tag));
        if (inst) {
          const ev = new Event('click');
          inst.dispatchEvent(ev);
          inst.onclick?.(ev);
        } else if (typeof data.tag === 'string' && data.tag.startsWith('tlbx-terminal-')) {
          const sid = data.tag.slice('tlbx-terminal-'.length);
          const item = sid && document.querySelector(`#session-list [data-session-id="${CSS.escape(sid)}"]`);
          item?.click?.();
        }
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
    const clearHydrating = () => {
      delete root.dataset.tlbxHydrating;
      document.getElementById('tlbx-android-hydrate-style')?.remove();
    };
    const ensureHydrateStyle = () => {
      if (root.dataset.tlbxHydrating !== '1' || document.getElementById('tlbx-android-hydrate-style')) return;
      const s = document.createElement('style');
      s.id = 'tlbx-android-hydrate-style';
      s.textContent = HYDRATE_STYLE_CSS;
      (document.head || root).appendChild(s);
    };
    ensureHydrateStyle();

    let firstContentReported = false;
    let watchBootFallback = null;
    const startWatchBackgroundSync = (delayMs = 300) => {
      if (watchBootFallback) {
        clearTimeout(watchBootFallback);
        watchBootFallback = null;
      }
      if (watchStartupReady) return;
      watchStartupReady = true;
      observeIfPresent('#elevated-approval-bar');
      observeIfPresent('#session-list');
      setTimeout(() => {
        watchLastEmitAt = Date.now();
        void emitWatchState(true).finally(() => clearHydrating());
        if (!watchPollInterval) {
          watchPollInterval = setInterval(() => {
            watchLastEmitAt = Date.now();
            void emitWatchState(false);
          }, 30000);
        }
      }, delayMs);
    };

    const detectRenderedContent = () => {
      if (document.querySelector('.agent-history-entry')) return 'acp';
      if (document.querySelector('.xterm-rows > div')) return 'terminal';
      if (document.querySelector('#login-overlay:not(.hidden),#settings-view:not(.hidden)')) return 'ui';
      return '';
    };
    const firstContentObserver = new MutationObserver(() => {
      if (firstContentReported) return;
      const kind = detectRenderedContent();
      if (!kind) return;
      firstContentReported = true;
      firstContentObserver.disconnect();
      clearHydrating();
      send('perf', { milestone: 'firstContent', detail: kind });
      startWatchBackgroundSync(250);
    });

    const ready = () => {
      send('workspace');
      syncFocus();
      previous = '';
      syncTheme();
      const initialKind = detectRenderedContent();
      if (initialKind) {
        firstContentReported = true;
        clearHydrating();
        send('perf', { milestone: 'firstContent', detail: initialKind });
        startWatchBackgroundSync(250);
      } else {
        firstContentObserver.observe(app, { childList: true, subtree: true });
        watchBootFallback = setTimeout(() => startWatchBackgroundSync(0), 4000);
      }
    };
    window.addEventListener('pagehide', () => {
      if (watchPollInterval) {
        clearInterval(watchPollInterval);
        watchPollInterval = null;
      }
      send('leave');
    });
    window.addEventListener('pageshow', event => { if (event.persisted) ready(); });
    ready();
  }

  document.addEventListener('DOMContentLoaded', main ? portal : terminal, { once: true });
})();
