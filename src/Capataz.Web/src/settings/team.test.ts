import { describe, expect, it } from 'vitest';
import type { ConfigField } from '../types';
import { chooseEffort, chooseModel, teamRows, type TeamContext } from './team';

const f = (path: string, over: Partial<ConfigField> = {}): ConfigField => ({ path, type: 'string', origin: 'default', ...over });
const TIER_MODEL = ['trivial', 'simple', 'moderate', 'complex'].map((t) => `Lead.ByComplexity.${t}.Model`);
const TIER_EFFORT = ['trivial', 'simple', 'moderate', 'complex'].map((t) => `Lead.ByComplexity.${t}.Effort`);

function ctx(values: Record<string, unknown>, fields: ConfigField[] = []): TeamContext {
  const all = [
    f('Profile'), f('Lead.Provider', { choices: ['claude', 'codex'] }), f('Lead.Fallback'), f('Lead.Model'), f('Lead.Effort'),
    ...TIER_MODEL.map((p) => f(p, { default: 'sonnet' })), ...TIER_EFFORT.map((p) => f(p, { default: 'low' })),
    f('Router.Order.default', { type: 'list' }), f('Router.Order.simple', { type: 'list' }),
    f('Repair.Rung1Worker', { choices: ['codex', 'claude', 'gemini'] }), f('Repair.Rung1Attempts', { default: 1 }),
    f('Repair.ClaudeRung1Model'), f('Repair.ClaudeRung1Effort'), f('Repair.ClaudeRung2Model'), f('ClaudeWorker.Model'),
    f('Workers.codex.Enabled'), f('Gemini.Enabled'), ...fields,
  ];
  const lookup = new Map(Object.entries(values).map(([k, v]) => [k.toLowerCase(), v]));
  return {
    fields: all, caps: null,
    get: (p) => (lookup.has(p.toLowerCase()) ? lookup.get(p.toLowerCase()) : all.find((x) => x.path === p)?.default),
  };
}
const row = (c: TeamContext, role: string) => teamRows(c).find((r) => r.role === role)!;

describe('team', () => {
  it('Claude automatic <-> fixed writes and reverts the five fields', () => {
    const c = ctx({ 'Lead.Provider': 'claude' });
    expect(row(c, 'plan').choice).toBe('claude:auto');
    const fixed = chooseModel(c, 'plan', 'claude:opus');
    expect(fixed.map((e) => e.path).sort()).toEqual([...TIER_MODEL, 'Lead.Model'].sort());
    expect(fixed.every((e) => 'value' in e && e.value === 'opus')).toBe(true);
    const v = Object.fromEntries([...TIER_MODEL].map((p) => [p, 'opus']));
    expect(row(ctx(v), 'plan').choice).toBe('claude:opus');
    const back = chooseModel(ctx(v), 'plan', 'claude:auto');
    expect(back).toHaveLength(5);
    expect(back.every((e) => 'revert' in e)).toBe(true);
    expect(chooseEffort(c, 'plan', 'high').map((e) => e.path)).toContain('Lead.Effort');
  });

  it('choosing the runner keeps simple and ignores unavailable and Claude', () => {
    const c = ctx({
      'Router.Order.default': ['gemini', 'codex', 'claude'], 'Router.Order.simple': ['opencode'], 'Gemini.Enabled': false,
    });
    const r = row(c, 'run');
    expect(r.choices.map((x) => x.value)).toEqual(['codex']);
    expect(r.choice).toBe('codex');
    expect(r.reserve).toBe('Claude');
    expect(chooseModel(c, 'run', 'gemini')).toEqual([]);
    expect(chooseModel(c, 'run', 'claude')).toEqual([]);
    expect(chooseModel(c, 'run', 'codex')).toEqual([{ path: 'Router.Order.default', value: ['codex', 'gemini', 'claude'] }]);

    const two = ctx({
      'Router.Order.default': ['codex', 'gemini', 'claude'], 'Router.Order.simple': ['opencode'], 'Gemini.Enabled': true,
    });
    expect(row(two, 'run').choices.map((x) => x.value)).toEqual(['codex', 'gemini']);
    expect(chooseModel(two, 'run', 'gemini')).toEqual([{ path: 'Router.Order.default', value: ['gemini', 'codex', 'claude'] }]);
    expect(two.get('Router.Order.simple')).toEqual(['opencode']);
  });

  it('offers the Anthropic API where it can be chosen, and never leaves it behind as a reserve', () => {
    const own = [
      f('Anthropic.Enabled', { type: 'bool' }), f('Anthropic.Model', { default: 'claude-opus-5-6' }),
      f('Anthropic.ApiKeyVariable', { default: 'CAPATAZ_ANTHROPIC_API_KEY', description: '(variável CAPATAZ_ANTHROPIC_API_KEY: definida)' }),
    ];
    const off = ctx({ 'Router.Order.default': ['codex', 'claude'] }, own);
    expect(row(off, 'run').choices.map((x) => x.value)).toEqual(['codex']);
    const on = ctx({ 'Router.Order.default': ['codex', 'claude'], 'Anthropic.Enabled': true }, own);
    expect(row(on, 'run').choices.map((x) => x.value)).toContain('anthropic');
    expect(row(on, 'texts').choices.map((x) => x.value)).toContain('anthropic');
    expect(chooseModel(on, 'run', 'anthropic')).toEqual([{ path: 'Router.Order.default', value: ['anthropic', 'codex', 'claude'] }]);
    const chosen = ctx({ 'Router.Order.default': ['anthropic', 'codex', 'claude'], 'Anthropic.Enabled': true }, own);
    expect(chooseModel(chosen, 'run', 'codex')).toEqual([{ path: 'Router.Order.default', value: ['codex', 'claude'] }]);
  });

  it('repair switches between the normal and the Claude-only profile', () => {
    const normal = ctx({ Profile: 'auto', 'Workers.codex.Enabled': true });
    expect(row(normal, 'repair').choices.map((x) => x.value)).toEqual(['same', 'codex']);
    expect(chooseModel(normal, 'repair', 'codex')).toEqual([{ path: 'Repair.Rung1Worker', value: 'codex' }]);
    const only = ctx({ Profile: 'claude-only', 'Repair.ClaudeRung1Model': 'sonnet', 'Repair.ClaudeRung2Model': 'opus' });
    const r = row(only, 'repair');
    expect(r.choices.map((x) => x.value)).toEqual(['sonnet', 'opus']);
    expect(r.reserve).toBe('Claude · Opus');
    expect(chooseModel(only, 'repair', 'opus')).toEqual([{ path: 'Repair.ClaudeRung1Model', value: 'opus' }]);
  });

  it('offers Groq and Cerebras to route and to titles and memory, first in the list when chosen', () => {
    const compat = (name: string) => [
      f(`OpenAiCompatible.${name}.Enabled`, { type: 'bool' }),
      f(`OpenAiCompatible.${name}.ApiKeyVariable`, { description: `(variável ${name.toUpperCase()}_API_KEY: definida)` }),
    ];
    const fields = [
      f('Router.Providers', { type: 'list' }), f('Router.Provider'), f('Router.Fallback'),
      f('Memory.Providers', { type: 'list' }), f('Memory.UseOpenRouter'), f('Memory.UseOllama'),
      ...compat('groq'), ...compat('cerebras'), ...compat('nvidia'),
    ];
    const c = ctx({
      'Router.Provider': 'gemini', 'Router.Fallback': 'openrouter', 'Gemini.Enabled': true, 'OpenRouter.Enabled': true,
      'OpenAiCompatible.groq.Enabled': true, 'OpenAiCompatible.groq.ApiKeyVariable': 'GROQ_API_KEY',
      'OpenAiCompatible.cerebras.Enabled': false,
      'OpenAiCompatible.nvidia.Enabled': true, 'OpenAiCompatible.nvidia.ApiKeyVariable': 'NVIDIA_API_KEY',
    }, fields);

    const route = row(c, 'route');
    expect(route.choice).toBe('gemini');
    expect(route.choices.map((x) => x.value)).toContain('groq');
    expect(route.choices.map((x) => x.value)).toContain('nvidia');
    expect(route.choices.map((x) => x.value)).not.toContain('cerebras');
    expect(chooseModel(c, 'route', 'groq')).toEqual([{ path: 'Router.Providers', value: ['groq', 'gemini', 'openrouter'] }]);

    const texts = row(c, 'texts');
    expect(texts.choice).toBe('off');
    expect(chooseModel(c, 'texts', 'groq')).toEqual([{ path: 'Memory.Providers', value: ['groq'] }]);
    expect(chooseModel(c, 'texts', 'cerebras')).toEqual([]);
  });
});
