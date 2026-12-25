import { describe, expect, it, beforeEach, afterEach } from 'vitest';
import {
  applyEnterprisePolicyLocks,
  getActiveEnterprisePolicy,
  setActiveEnterprisePolicy,
} from './policyLocks';

interface FakeElement {
  id: string;
  className: string;
  textContent: string;
  title: string;
  disabled: boolean;
  attributes: Record<string, string>;
  children: FakeElement[];
  parent: FakeElement | null;
  classList: {
    classes: Set<string>;
    add: (...names: string[]) => void;
    remove: (...names: string[]) => void;
    contains: (name: string) => boolean;
  };
  setAttribute: (k: string, v: string) => void;
  closest: (selector: string) => FakeElement | null;
  querySelector: (selector: string) => FakeElement | null;
  querySelectorAll: (selector: string) => FakeElement[];
  appendChild: (child: FakeElement) => FakeElement;
  insertBefore: (child: FakeElement, ref: FakeElement | null) => FakeElement;
  prepend: (child: FakeElement) => void;
  nextSibling: FakeElement | null;
}

function makeEl(id = '', initialClasses: string[] = []): FakeElement {
  const classes = new Set<string>(initialClasses);
  const el: FakeElement = {
    id,
    className: initialClasses.join(' '),
    textContent: '',
    title: '',
    disabled: false,
    attributes: {},
    children: [],
    parent: null,
    nextSibling: null,
    classList: {
      classes,
      add: (...names: string[]) => names.forEach((n) => classes.add(n)),
      remove: (...names: string[]) => names.forEach((n) => classes.delete(n)),
      contains: (name: string) => classes.has(name),
    },
    setAttribute: (k: string, v: string) => {
      el.attributes[k] = v;
    },
    closest: (selector: string) => {
      const cls = selector.startsWith('.') ? selector.slice(1) : selector;
      let cur: FakeElement | null = el.parent;
      while (cur) {
        if (cur.classList.contains(cls)) return cur;
        cur = cur.parent;
      }
      return null;
    },
    querySelector: (selector: string) => {
      const cls = selector.startsWith('.') ? selector.slice(1) : null;
      return (
        el.children.find((c) => (cls ? c.classList.contains(cls) || c.className === cls : false)) ??
        null
      );
    },
    querySelectorAll: () => el.children,
    appendChild: (child: FakeElement) => {
      child.parent = el;
      el.children.push(child);
      return child;
    },
    insertBefore: (child: FakeElement) => {
      child.parent = el;
      el.children.unshift(child);
      return child;
    },
    prepend: (child: FakeElement) => {
      child.parent = el;
      el.children.unshift(child);
    },
  };
  return el;
}

describe('Enterprise policyLocks', () => {
  const elements = new Map<string, FakeElement>();
  const panels = new Map<string, FakeElement>();
  const origDocument = globalThis.document;
  const origFetch = globalThis.fetch;

  beforeEach(() => {
    elements.clear();
    panels.clear();

    const yoloRow = makeEl('', ['setting-row']);
    const yoloInput = makeEl('setting-codex-yolo-default');
    yoloRow.appendChild(yoloInput);
    elements.set('setting-codex-yolo-default', yoloInput);

    const policySection = makeEl('settings-enterprise-policy-section', ['settings-section', 'hidden']);
    elements.set('settings-enterprise-policy-section', policySection);
    for (const id of [
      'policy-org-name',
      'policy-profile-name',
      'policy-source',
      'policy-egress-mode',
      'policy-audit-status',
      'policy-disabled-list',
    ]) {
      elements.set(id, makeEl(id));
    }

    const linkPanel = makeEl('', ['settings-panel']);
    const linkBtn = makeEl('link-create-btn');
    linkPanel.appendChild(linkBtn);
    panels.set('.settings-panel[data-panel="link"]', linkPanel);

    globalThis.document = {
      getElementById: (id: string) => elements.get(id) ?? null,
      querySelector: (sel: string) => panels.get(sel) ?? null,
      createElement: () => makeEl(),
    } as unknown as Document;

    globalThis.fetch = (async () =>
      ({ ok: false, json: async () => ({}) }) as Response) as typeof fetch;
  });

  afterEach(() => {
    setActiveEnterprisePolicy(null);
    globalThis.document = origDocument;
    globalThis.fetch = origFetch;
  });

  it('does nothing in pedestrian mode (zero DOM mutations)', () => {
    setActiveEnterprisePolicy({ isCorporateManaged: false, source: 'none' });
    applyEnterprisePolicyLocks();

    expect(getActiveEnterprisePolicy()).toBeNull();
    expect(elements.get('setting-codex-yolo-default')?.disabled).toBe(false);
    expect(elements.get('settings-enterprise-policy-section')?.classList.contains('hidden')).toBe(
      true,
    );
  });

  it('locks controls, disables killed panels, and reveals Organization Policy when corporate managed', () => {
    setActiveEnterprisePolicy({
      isCorporateManaged: true,
      organizationName: 'Acme Corp',
      profileName: 'airgapped',
      source: 'windows-hklm-registry',
      egressMode: 'airgapped',
      auditEnabled: true,
      disabledCapabilities: ['link', 'vault'],
      lockedSettings: {
        codexYoloDefault: 'Unattended YOLO mode is disabled by organization policy',
      },
    });

    const yolo = elements.get('setting-codex-yolo-default')!;
    expect(yolo.disabled).toBe(true);
    expect(yolo.attributes['aria-disabled']).toBe('true');

    const section = elements.get('settings-enterprise-policy-section')!;
    expect(section.classList.contains('hidden')).toBe(false);
    expect(elements.get('policy-org-name')?.textContent).toBe('Acme Corp');
    expect(elements.get('policy-profile-name')?.textContent).toBe('airgapped');
    expect(elements.get('policy-egress-mode')?.textContent).toBe('airgapped');

    const linkPanel = panels.get('.settings-panel[data-panel="link"]')!;
    expect(linkPanel.children.some((c) => c.className === 'policy-panel-notice')).toBe(true);
  });
});
