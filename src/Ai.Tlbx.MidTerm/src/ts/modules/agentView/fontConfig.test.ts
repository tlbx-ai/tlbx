import { describe, expect, it } from 'vitest';
import { getBundledTerminalFontFamilies } from '../terminal/fontConfig';
import {
  buildAgentCodeFontStack,
  buildAgentMessageFontStack,
  DEFAULT_AGENT_CODE_FONT_FAMILY,
  getAgentCodeFontFamilies,
  normalizeAgentCodeFontFamily,
  normalizeAgentMessageFontFamily,
} from './fontConfig';

describe('agentView fontConfig', () => {
  it('includes OpenMono in bundled terminal, message, and code font families', () => {
    expect(getBundledTerminalFontFamilies()).toContain('OpenMono');
    expect(getAgentCodeFontFamilies()).toContain('OpenMono');
    expect(normalizeAgentMessageFontFamily('openmono')).toBe('OpenMono');
    expect(buildAgentMessageFontStack('OpenMono')).toContain("'OpenMono',");
  });

  it('normalizes agentCodeFontFamily and resolves terminal fallback vs explicit font stack', () => {
    expect(normalizeAgentCodeFontFamily(undefined)).toBe(DEFAULT_AGENT_CODE_FONT_FAMILY);
    expect(normalizeAgentCodeFontFamily('unknown-font')).toBe(DEFAULT_AGENT_CODE_FONT_FAMILY);
    expect(normalizeAgentCodeFontFamily('openmono')).toBe('OpenMono');
    expect(buildAgentCodeFontStack('terminal')).toBeNull();
    expect(buildAgentCodeFontStack('OpenMono')).toContain("'OpenMono',");
  });
});
