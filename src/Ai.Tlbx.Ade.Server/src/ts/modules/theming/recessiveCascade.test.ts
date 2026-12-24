import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { MidTermSettingsPublic } from '../../types';
import { applyBackgroundAppearance, resolveActiveBackgroundImageUrl } from './backgroundAppearance';
import { applyCssTheme, CSS_THEMES } from './cssThemes';

interface StubNode {
  tagName: string;
  id: string;
  textContent: string;
  attributes: Record<string, string>;
  setAttribute: (name: string, value: string) => void;
  getAttribute: (name: string) => string | null;
  remove: () => void;
}

function createFakeDom(): {
  headChildren: StubNode[];
  rootStyleProps: Map<string, string>;
  rootDataset: Record<string, string>;
  bodyClasses: Set<string>;
  addHeadNode: (tagName: string, attrs?: Record<string, string>) => StubNode;
} {
  const headChildren: StubNode[] = [];
  const rootStyleProps = new Map<string, string>();
  const rootDataset: Record<string, string> = {};
  const bodyClasses = new Set<string>();

  const makeNode = (tagName: string, attrs: Record<string, string> = {}): StubNode => {
    const node: StubNode = {
      tagName: tagName.toUpperCase(),
      id: attrs.id ?? '',
      textContent: '',
      attributes: { ...attrs },
      setAttribute(name: string, value: string) {
        if (name === 'id') node.id = value;
        node.attributes[name] = value;
      },
      getAttribute(name: string) {
        return node.attributes[name] ?? null;
      },
      remove() {
        const idx = headChildren.indexOf(node);
        if (idx >= 0) headChildren.splice(idx, 1);
      },
    };
    return node;
  };

  const addHeadNode = (tagName: string, attrs: Record<string, string> = {}): StubNode => {
    const node = makeNode(tagName, attrs);
    headChildren.push(node);
    return node;
  };

  const head = {
    children: headChildren,
    appendChild(node: StubNode) {
      headChildren.push(node);
      return node;
    },
    insertBefore(node: StubNode, refNode: StubNode | null) {
      const idx = refNode ? headChildren.indexOf(refNode) : -1;
      if (idx >= 0) {
        headChildren.splice(idx, 0, node);
      } else {
        headChildren.push(node);
      }
      return node;
    },
    querySelector(selector: string) {
      if (selector === 'link[data-tlbx-mod-style]') {
        return (
          headChildren.find(
            (n) => n.tagName === 'LINK' && 'data-tlbx-mod-style' in n.attributes,
          ) ?? null
        );
      }
      return null;
    },
  };

  const documentElement = {
    dataset: rootDataset,
    style: {
      colorScheme: '',
      setProperty(name: string, value: string) {
        rootStyleProps.set(name, value);
      },
      getPropertyValue(name: string) {
        return rootStyleProps.get(name) ?? '';
      },
      removeProperty(name: string) {
        rootStyleProps.delete(name);
      },
    },
  };

  const body = {
    classList: {
      toggle(name: string, force?: boolean) {
        const enable = force ?? !bodyClasses.has(name);
        if (enable) bodyClasses.add(name);
        else bodyClasses.delete(name);
        return enable;
      },
      contains(name: string) {
        return bodyClasses.has(name);
      },
    },
  };

  vi.stubGlobal('document', {
    head,
    body,
    documentElement,
    createElement: (tag: string) => makeNode(tag),
    getElementById: (id: string) => headChildren.find((n) => n.id === id) ?? null,
    querySelector: () => null,
  });

  vi.stubGlobal('window', {
    matchMedia: () => ({
      matches: false,
      media: '',
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    }),
    dispatchEvent: vi.fn(),
  });

  return { headChildren, rootStyleProps, rootDataset, bodyClasses, addHeadNode };
}

function createBaseSettings(overrides: Partial<MidTermSettingsPublic> = {}): MidTermSettingsPublic {
  return {
    theme: 'dark',
    terminalColorScheme: 'auto',
    terminalColorSchemes: [],
    backgroundImageEnabled: true,
    backgroundImagePreset: 'alpine-dusk',
    hideBackgroundImageOnMobile: false,
    backgroundImageFileName: null,
    backgroundImageRevision: 0,
    backgroundKenBurnsEnabled: false,
    backgroundKenBurnsZoomPercent: 150,
    backgroundKenBurnsSpeedPxPerSecond: 12,
    uiTransparency: 65,
    terminalTransparency: 55,
    terminalCellBackgroundTransparency: 25,
    onboardingCompleted: false,
    ...overrides,
  } as MidTermSettingsPublic;
}

describe('recessive theme and background cascade', () => {
  let dom: ReturnType<typeof createFakeDom>;

  beforeEach(() => {
    dom = createFakeDom();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('defines dialog and agent chat text tokens for every UI theme including dim and light', () => {
    for (const themeName of ['dark', 'dim', 'light', 'solarizedDark', 'solarizedLight']) {
      const palette = CSS_THEMES[themeName];
      expect(palette).toBeDefined();
      expect(palette?.['--bg-dialog']).toBeTruthy();
      expect(palette?.['--bg-dialog-muted']).toBeTruthy();
      expect(palette?.['--bg-dialog-chrome']).toBeTruthy();
      expect(palette?.['--agent-chat-text-primary']).toBeTruthy();
    }
  });

  it('layers theme and background stylesheets before UI mod links with zero inline surface overrides', () => {
    const modLink = dom.addHeadNode('link', { 'data-tlbx-mod-style': 'sample-mod' });

    applyCssTheme('dim');
    applyBackgroundAppearance(createBaseSettings({ theme: 'dim' }));

    const themeStyle = dom.headChildren.find((n) => n.id === 'tlbx-theme-vars');
    const bgStyle = dom.headChildren.find((n) => n.id === 'tlbx-background-vars');

    expect(themeStyle).toBeDefined();
    expect(bgStyle).toBeDefined();
    expect(themeStyle?.textContent).toContain('@layer tlbx-theme');
    expect(bgStyle?.textContent).toContain('@layer tlbx-background');
    expect(dom.rootDataset.theme).toBe('dim');
    expect(dom.rootDataset.nativeColorScheme).toBe('dark');

    // Never clobber mods via inline style properties on <html>
    expect(dom.rootStyleProps.get('--bg-primary')).toBeUndefined();
    expect(dom.rootStyleProps.get('--bg-sidebar')).toBeUndefined();
    expect(dom.rootStyleProps.get('--app-background-image')).toBeUndefined();

    expect(dom.headChildren.indexOf(themeStyle as StubNode)).toBeLessThan(
      dom.headChildren.indexOf(bgStyle as StubNode),
    );
    expect(dom.headChildren.indexOf(bgStyle as StubNode)).toBeLessThan(
      dom.headChildren.indexOf(modLink),
    );
  });

  it('resolves built-in preset wallpaper URLs and omits surface overrides when opaque with no image', () => {
    const presetSettings = createBaseSettings({
      backgroundImageEnabled: true,
      backgroundImagePreset: 'morning-mist',
    });
    expect(resolveActiveBackgroundImageUrl(presetSettings)).toContain(
      '/img/backgrounds/morning-mist.webp',
    );

    applyBackgroundAppearance(
      createBaseSettings({
        backgroundImageEnabled: false,
        backgroundImagePreset: '',
        uiTransparency: 0,
        terminalTransparency: 0,
      }),
    );

    const bgStyle = dom.headChildren.find((n) => n.id === 'tlbx-background-vars');
    expect(bgStyle?.textContent).toContain('--app-background-image: none;');
    expect(bgStyle?.textContent).not.toContain('--bg-primary:');
    expect(dom.bodyClasses.has('has-app-background')).toBe(false);
  });
});
