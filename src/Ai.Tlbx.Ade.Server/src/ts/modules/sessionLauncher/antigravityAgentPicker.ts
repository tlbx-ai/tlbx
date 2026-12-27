export interface AntigravityCustomAgent {
  name: string;
  scope: string;
  description?: string | null;
  path: string;
}

export interface AntigravityAgentPickerController {
  sync: (args: {
    provider: string;
    surfaceMode: string;
    workingDirectory: string | null;
    peerNodeId: string | null;
  }) => void;
  getSelectedAgent: () => string | null;
}

export function createAntigravityAgentPicker(
  hostContainer: HTMLElement,
): AntigravityAgentPickerController {
  const wrap = document.createElement('div');
  wrap.className = 'sl-agy-agent-picker';
  wrap.hidden = true;

  const label = document.createElement('label');
  label.className = 'sl-agy-agent-label';
  label.textContent = 'Agent:';

  const select = document.createElement('select');
  select.className = 'sl-agy-agent-select';
  select.setAttribute('aria-label', 'Antigravity custom agent');

  wrap.append(label, select);
  hostContainer.insertAdjacentElement('afterend', wrap);

  let selectedAgent: string | null = null;
  let lastFetchKey = '';
  let fetchSeq = 0;

  select.addEventListener('change', () => {
    selectedAgent = select.value.trim() || null;
  });

  function renderOptions(agents: AntigravityCustomAgent[]): void {
    if (agents.length === 0) {
      wrap.hidden = true;
      selectedAgent = null;
      select.replaceChildren();
      return;
    }

    const prev = selectedAgent;
    const defaultOpt = document.createElement('option');
    defaultOpt.value = '';
    defaultOpt.textContent = 'Default agent';

    const opts = [defaultOpt];
    for (const agent of agents) {
      const opt = document.createElement('option');
      opt.value = agent.name;
      const scopeTag = agent.scope === 'workspace' ? 'workspace' : 'global';
      opt.textContent = agent.description
        ? `${agent.name} (${scopeTag}) — ${agent.description}`
        : `${agent.name} (${scopeTag})`;
      opts.push(opt);
    }

    select.replaceChildren(...opts);
    if (prev && agents.some((a) => a.name === prev)) {
      select.value = prev;
    } else {
      select.value = '';
      selectedAgent = null;
    }
    wrap.hidden = false;
  }

  return {
    sync({ provider, surfaceMode, workingDirectory, peerNodeId }): void {
      if (provider !== 'antigravity' || surfaceMode !== 'acp') {
        fetchSeq++;
        lastFetchKey = '';
        select.replaceChildren();
        wrap.hidden = true;
        selectedAgent = null;
        return;
      }

      const cwd = workingDirectory?.trim() ?? '';
      const key = `${peerNodeId ?? 'local'}|${cwd}`;
      if (key === lastFetchKey) {
        wrap.hidden = select.options.length <= 1;
        return;
      }

      lastFetchKey = key;
      const seq = ++fetchSeq;
      const query = cwd ? `?workingDirectory=${encodeURIComponent(cwd)}` : '';
      const url = peerNodeId
        ? `/api/connect/v3/peer-proxy/${encodeURIComponent(peerNodeId)}/api/providers/antigravity/agents${query}`
        : `/api/providers/antigravity/agents${query}`;

      void fetch(url, { credentials: 'same-origin' })
        .then(async (res) => (res.ok ? ((await res.json()) as AntigravityCustomAgent[]) : []))
        .then((agents) => {
          if (seq !== fetchSeq) return;
          renderOptions(Array.isArray(agents) ? agents : []);
        })
        .catch(() => {
          if (seq !== fetchSeq) return;
          renderOptions([]);
        });
    },
    getSelectedAgent: () => (wrap.hidden ? null : selectedAgent),
  };
}
