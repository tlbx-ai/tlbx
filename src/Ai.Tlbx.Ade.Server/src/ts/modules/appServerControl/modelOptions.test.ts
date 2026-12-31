import { describe, expect, it } from 'vitest';
import { getAppServerControlEffortOptions, getAppServerControlModelOptions } from './modelOptions';

describe('native model effort capabilities', () => {
  const models = [
    {
      value: 'opus',
      label: 'Opus',
      isDefault: true,
      effortOptions: [{ value: 'high', label: 'High' }],
    },
    { value: 'haiku', label: 'Haiku', effortOptions: [] },
  ];
  it('uses the selected model rather than the previous model effort catalogue', () => {
    expect(
      getAppServerControlEffortOptions({
        model: 'haiku',
        modelOptions: models,
        currentValues: ['high'],
        catalogOptions: [{ value: 'high', label: 'High' }],
      }),
    ).toEqual([{ value: '', label: 'Default' }]);
    expect(
      getAppServerControlEffortOptions({ model: null, modelOptions: models }).map(
        (option) => option.value,
      ),
    ).toEqual(['', 'high']);
  });
  it('retains the session catalogue when no per-model capability was supplied', () => {
    expect(
      getAppServerControlEffortOptions({
        model: 'custom',
        modelOptions: models,
        catalogOptions: [{ value: 'low', label: 'Low' }],
      }).map((option) => option.value),
    ).toEqual(['', 'low']);
  });
  it('includes grok-5 and current grok-4.7 models in Grok presets', () => {
    const values = getAppServerControlModelOptions({ provider: 'grok' }).map((o) => o.value);
    expect(values).toContain('grok-5');
    expect(values).toContain('grok-4.7');
    expect(values).toContain('grok-4.7-build-fast');
  });
});
