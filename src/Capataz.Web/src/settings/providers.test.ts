import { describe, expect, it } from 'vitest';
import type { ConfigField, MachineCapabilities, UsageEntry } from '../types';
import {
  PROVIDERS, PROVIDER_LINKS, keyInfo, listedProviders, liveFields, modelLabel, pendingAwareGet, providerEnabled, providerOfPath,
  providerStatus, quotaUsed, quotaWindows, usageEntriesFor,
} from './providers';
import type { PendingChange, ProviderId } from './types';

const field = (path: string, over: Partial<ConfigField> = {}): ConfigField => ({
  path, type: 'string', origin: 'default', ...over,
});
const getter = (values: Record<string, unknown>) => (path: string) => values[path];
const caps = (over: Partial<MachineCapabilities> = {}): MachineCapabilities => ({
  ollamaUp: true, openCodeFound: true, openRouterKey: true, agyPath: '/bin/agy', dshPath: '/bin/dsh', notes: {}, ...over,
});
const keyField = (path: string, variable: string, state: 'definida' | 'ausente') =>
  field(path, { description: `Key variable. (variável ${variable}: ${state})` });

const status = (
  id: ProviderId,
  values: Record<string, unknown> = {},
  c: MachineCapabilities | null = caps(),
  fields: ConfigField[] = [],
) => providerStatus(id, getter(values), c, fields);

describe('PROVIDERS', () => {
  it('lists the providers once', () => {
    expect(PROVIDERS.map((p) => p.id).sort()).toEqual(
      ['anthropic', 'antigravity', 'cerebras', 'claude', 'codex', 'copilot', 'dsh', 'gemini', 'groq', 'nvidia', 'ollama', 'opencode', 'openrouter'],
    );
  });

  it('switches through the real keys and never through Providers.*', () => {
    const paths = Object.fromEntries(PROVIDERS.map((p) => [p.id, p.enabledPath]));
    expect(paths).toEqual({
      claude: 'Workers.claude.Enabled',
      codex: 'Workers.codex.Enabled',
      dsh: 'Workers.dsh.Enabled',
      anthropic: 'Anthropic.Enabled',
      gemini: 'Gemini.Enabled',
      openrouter: 'OpenRouter.Enabled',
      ollama: 'Ollama.Enabled',
      opencode: 'OpenCode.Enabled',
      copilot: 'Copilot.Enabled',
      antigravity: null,
      groq: 'OpenAiCompatible.groq.Enabled',
      cerebras: 'OpenAiCompatible.cerebras.Enabled',
      nvidia: 'OpenAiCompatible.nvidia.Enabled',
    });
    for (const p of PROVIDERS) {
      expect(p.enabledPath ?? '').not.toMatch(/^Providers\./);
      expect(p.modelPath ?? '').not.toMatch(/^Providers\./);
    }
  });

  it('reads usage only for the providers that report one', () => {
    expect(Object.fromEntries(PROVIDERS.map((p) => [p.id, p.usageId]))).toEqual({
      anthropic: 'anthropic', claude: 'claude', codex: 'codex', gemini: 'gemini', antigravity: 'agy', openrouter: 'openrouter',
      ollama: null, opencode: 'opencode', copilot: null, dsh: 'deepseek', groq: null, cerebras: null, nvidia: null,
    });
  });
});

describe('providerEnabled', () => {
  it('treats an absent or null worker override as on', () => {
    for (const id of ['claude', 'codex', 'dsh'] as const) {
      expect(providerEnabled(id, getter({}))).toBe(true);
      expect(providerEnabled(id, getter({ [`Workers.${id}.Enabled`]: null }))).toBe(true);
      expect(providerEnabled(id, getter({ [`Workers.${id}.Enabled`]: true }))).toBe(true);
      expect(providerEnabled(id, getter({ [`Workers.${id}.Enabled`]: false }))).toBe(false);
    }
  });

  it('treats the other switches as opt-in', () => {
    expect(providerEnabled('gemini', getter({}))).toBe(false);
    expect(providerEnabled('gemini', getter({ 'Gemini.Enabled': true }))).toBe(true);
    expect(providerEnabled('copilot', getter({ 'Copilot.Enabled': false }))).toBe(false);
  });
});

describe('providerStatus', () => {
  it('says Desligado for every provider with a switch, before anything else', () => {
    const fields = [keyField('Gemini.ApiKeyVariable', 'GEMINI_API_KEY', 'ausente')];
    for (const p of PROVIDERS) {
      if (!p.enabledPath) continue;
      const values = { [p.enabledPath]: false, 'Gemini.ApiKeyVariable': 'GEMINI_API_KEY' };
      expect(status(p.id, values, caps({ ollamaUp: false, openCodeFound: false, dshPath: null }), fields))
        .toEqual({ tone: 'off', text: 'Desligado' });
    }
  });

  it('names the missing key variable', () => {
    expect(status('gemini', { 'Gemini.Enabled': true, 'Gemini.ApiKeyVariable': 'GEMINI_API_KEY' }, caps(),
      [keyField('Gemini.ApiKeyVariable', 'GEMINI_API_KEY', 'ausente')]))
      .toEqual({ tone: 'warn', text: 'Falta a chave GEMINI_API_KEY' });
    expect(status('openrouter', { 'OpenRouter.Enabled': true, 'OpenRouter.ApiKeyVariable': 'OR_KEY' }, caps(),
      [keyField('OpenRouter.ApiKeyVariable', 'OR_KEY', 'ausente')]))
      .toEqual({ tone: 'warn', text: 'Falta a chave OR_KEY' });
  });

  it('reports the missing dsh key before the missing executable', () => {
    expect(status('dsh', { 'Dsh.ApiKeyVariable': 'DEEPSEEK_API_KEY' }, caps({ dshPath: null }),
      [keyField('Dsh.ApiKeyVariable', 'DEEPSEEK_API_KEY', 'ausente')]))
      .toEqual({ tone: 'warn', text: 'Falta a chave DEEPSEEK_API_KEY' });
  });

  it('says Pronto when the key is defined', () => {
    expect(status('gemini', { 'Gemini.Enabled': true, 'Gemini.ApiKeyVariable': 'G' }, caps(),
      [keyField('Gemini.ApiKeyVariable', 'G', 'definida')])).toEqual({ tone: 'ok', text: 'Pronto' });
    expect(status('openrouter', { 'OpenRouter.Enabled': true, 'OpenRouter.ApiKeyVariable': 'O' }, caps(),
      [keyField('OpenRouter.ApiKeyVariable', 'O', 'definida')])).toEqual({ tone: 'ok', text: 'Pronto' });
    expect(status('dsh', { 'Dsh.ApiKeyVariable': 'D' }, caps(),
      [keyField('Dsh.ApiKeyVariable', 'D', 'definida')])).toEqual({ tone: 'ok', text: 'Pronto' });
  });

  it('does not say Pronto when nothing is known about the key', () => {
    expect(status('gemini', { 'Gemini.Enabled': true })).toEqual({ tone: 'ok', text: 'Ligado' });
    expect(status('gemini', { 'Gemini.Enabled': true, 'Gemini.ApiKeyVariable': 'OUTRA' }, caps(),
      [keyField('Gemini.ApiKeyVariable', 'G', 'definida')])).toEqual({ tone: 'ok', text: 'Ligado' });
  });

  it('reports Ollama by whether it answers', () => {
    const on = { 'Ollama.Enabled': true };
    expect(status('ollama', on, caps({ ollamaUp: false }))).toEqual({ tone: 'warn', text: 'Não está respondendo' });
    expect(status('ollama', on)).toEqual({ tone: 'ok', text: 'Pronto' });
    expect(status('ollama', on, null)).toEqual({ tone: 'ok', text: 'Ligado' });
  });

  it('reports OpenCode by whether it was found', () => {
    const on = { 'OpenCode.Enabled': true };
    expect(status('opencode', on, caps({ openCodeFound: false }))).toEqual({ tone: 'warn', text: 'Não instalado' });
    expect(status('opencode', on)).toEqual({ tone: 'ok', text: 'Pronto' });
    expect(status('opencode', on, null)).toEqual({ tone: 'ok', text: 'Ligado' });
  });

  it('warns when OpenCode has no OpenRouter key and Claude/Codex are not installed', () => {
    const on = { 'OpenCode.Enabled': true };
    expect(status('opencode', on, caps({ openRouterKey: false })))
      .toEqual({ tone: 'warn', text: 'Falta a chave OPENROUTER_API_KEY' });
    expect(status('claude', {}, caps({ claudeFound: false }))).toEqual({ tone: 'warn', text: 'Não instalado' });
    expect(status('codex', {}, caps({ codexFound: false }))).toEqual({ tone: 'warn', text: 'Não instalado' });
    expect(status('claude', {}, caps({ claudeFound: true })).text).toBe('Pronto');
  });

  it('lists a bar per quota window', () => {
    const entry = { id: 'claude', windows: [{ label: '5 h', usedPercent: 41.6 }, { label: '7 d', usedPercent: 130 }] } as UsageEntry;
    expect(quotaWindows('claude', [entry])).toEqual([{ label: '5 h', percent: 42 }, { label: '7 d', percent: 100 }]);
    expect(quotaWindows(null, [entry])).toEqual([]);
  });

  it('reports dsh by whether it was found', () => {
    expect(status('dsh', {}, caps({ dshPath: null }))).toEqual({ tone: 'warn', text: 'Não instalado' });
    expect(status('dsh', {}, null)).toEqual({ tone: 'ok', text: 'Ligado' });
  });

  it('never says Pronto for Claude, Codex or Copilot', () => {
    expect(status('claude')).toEqual({ tone: 'ok', text: 'Ligado' });
    expect(status('codex')).toEqual({ tone: 'ok', text: 'Ligado' });
    expect(status('copilot', { 'Copilot.Enabled': true })).toEqual({ tone: 'ok', text: 'Ligado' });
  });

  describe('antigravity', () => {
    const fields = [
      field('Antigravity.Profiles.a.Enabled'), field('Antigravity.Profiles.a.Model'),
      field('Antigravity.Profiles.b.Enabled'), field('Antigravity.Profiles.c.Model'),
    ];
    const values = { 'Antigravity.Profiles.a.Enabled': true, 'Antigravity.Profiles.b.Enabled': false };

    it('says Não instalado without agy', () => {
      expect(status('antigravity', values, caps({ agyPath: null }), fields)).toEqual({ tone: 'warn', text: 'Não instalado' });
    });

    it('counts the active profiles, a profile without the flag being on', () => {
      expect(status('antigravity', values, caps(), fields)).toEqual({ tone: 'ok', text: '2 de 3 perfis ativos' });
      expect(status('antigravity', values, null, fields)).toEqual({ tone: 'ok', text: '2 de 3 perfis ativos' });
    });

    it('is off when no profile is active', () => {
      expect(status('antigravity', values, caps(), [field('Antigravity.Profiles.b.Enabled')]))
        .toEqual({ tone: 'off', text: '0 de 1 perfil ativo' });
      expect(status('antigravity', {}, caps(), [])).toEqual({ tone: 'off', text: '0 de 0 perfis ativos' });
    });
  });
});

describe('listedProviders', () => {
  const off = { 'Workers.claude.Enabled': false, 'Workers.codex.Enabled': false, 'Workers.dsh.Enabled': false };
  const list = (
    now: Record<string, unknown>, saved = now, pending: Record<string, PendingChange> = {}, fields: ConfigField[] = [],
  ) => [...listedProviders({ get: getter(now), fields }, { get: getter(saved), fields }, pending)].sort();

  it('lists only what is in use', () => {
    expect(list({})).toEqual(['claude', 'codex', 'dsh']);
    expect(list({ ...off, 'Gemini.Enabled': true })).toEqual(['gemini']);
  });

  it('lists a provider as soon as it is added, and keeps a switched off one until the save', () => {
    expect(list({ ...off, 'Ollama.Enabled': true }, off)).toEqual(['ollama']);
    expect(list(off, { ...off, 'Ollama.Enabled': true })).toEqual(['ollama']);
    expect(list(off)).toEqual([]);
  });

  it('keeps a provider with unsaved edits in sight', () => {
    expect(list(off, off, { 'Copilot.Model': { kind: 'set', value: 'x' } })).toEqual(['copilot']);
    expect(list(off, off, { 'Workers.codex': { kind: 'set', value: { Enabled: false } } })).toEqual(['codex']);
    expect(list(off, off, { 'Router.Order': { kind: 'set', value: [] } })).toEqual([]);
  });

  it('lists Antigravity while a profile is active', () => {
    const fields = [field('Antigravity.Profiles.a.Enabled')];
    expect(list(off, off, {}, fields)).toEqual(['antigravity']);
    expect(list({ ...off, 'Antigravity.Profiles.a.Enabled': false }, undefined, {}, fields)).toEqual([]);
  });
});

describe('providerOfPath', () => {
  it('finds the owner of a setting, a profile and a worker entry', () => {
    expect(providerOfPath('Gemini.Model')).toBe('gemini');
    expect(providerOfPath('Antigravity.Profiles.a')).toBe('antigravity');
    expect(providerOfPath('Workers.dsh.Enabled')).toBe('dsh');
    expect(providerOfPath('Workers.dsh-outro.Enabled')).toBeUndefined();
    expect(providerOfPath('Port')).toBeUndefined();
  });
});

describe('keyInfo', () => {
  it('is null for providers without a key variable', () => {
    expect(keyInfo('claude', getter({}), [])).toBeNull();
    expect(keyInfo('ollama', getter({}), [])).toBeNull();
  });

  it('gives the variable name and whether it is set', () => {
    const fields = [keyField('Gemini.ApiKeyVariable', 'G', 'definida')];
    expect(keyInfo('gemini', getter({ 'Gemini.ApiKeyVariable': 'G' }), fields)).toEqual({ variable: 'G', state: 'defined' });
  });

  it('is unknown while the variable name has an unsaved edit', () => {
    const fields = [keyField('Gemini.ApiKeyVariable', 'G', 'ausente')];
    expect(keyInfo('gemini', getter({ 'Gemini.ApiKeyVariable': 'H' }), fields)).toEqual({ variable: 'H', state: 'unknown' });
  });
});

describe('pending edits', () => {
  const read = getter({ 'Workers.dsh.Enabled': true, 'Gemini.Enabled': true });

  it('reads a leaf from a staged parent entry', () => {
    const pending: Record<string, PendingChange> = { 'Workers.dsh': { kind: 'set', value: { Enabled: false } } };
    expect(pendingAwareGet(read, pending)('Workers.dsh.Enabled')).toBe(false);
    expect(pendingAwareGet(read, pending)('Gemini.Enabled')).toBe(true);
  });

  it('reads nothing under a removed parent', () => {
    const pending: Record<string, PendingChange> = { 'Workers.dsh': { kind: 'remove' } };
    expect(pendingAwareGet(read, pending)('Workers.dsh.Enabled')).toBeUndefined();
  });

  it('leaves a pending leaf to the reader', () => {
    const pending: Record<string, PendingChange> = { 'Gemini.Enabled': { kind: 'set', value: false } };
    expect(pendingAwareGet(() => false, pending)('Gemini.Enabled')).toBe(false);
  });

  it('adds new Antigravity profiles and drops removed ones', () => {
    const fields = [field('Antigravity.Profiles.a.Enabled'), field('Antigravity.Profiles.b.Enabled'), field('Gemini.Model')];
    const pending: Record<string, PendingChange> = {
      'Antigravity.Profiles.a': { kind: 'set', value: null },
      'Antigravity.Profiles.b.Model': { kind: 'set', value: 'x' },
      'Antigravity.Profiles.novo': { kind: 'set', value: { Enabled: true } },
    };
    expect(liveFields(fields, pending).map((f) => f.path)).toEqual([
      'Antigravity.Profiles.b.Enabled', 'Gemini.Model', 'Antigravity.Profiles.novo.Enabled',
    ]);
    expect(liveFields(fields, { 'Antigravity.Profiles.b': { kind: 'remove' } }).map((f) => f.path))
      .toEqual(['Antigravity.Profiles.a.Enabled', 'Gemini.Model']);
  });
});

describe('list labels', () => {
  it('shows a model or the head of a model list', () => {
    expect(modelLabel('modelo-a')).toBe('modelo-a');
    expect(modelLabel('sonnet')).toBe('Sonnet');
    expect(modelLabel('opus')).toBe('Opus');
    expect(modelLabel('haiku')).toBe('Haiku');
    expect(modelLabel('gpt-6-luna')).toBe('gpt-6-luna');
    expect(modelLabel(['a'])).toBe('a');
    expect(modelLabel(['a', 'b', 'c'])).toBe('a e mais 2');
    expect(modelLabel([])).toBe('');
    expect(modelLabel(null)).toBe('');
  });

  it('shows the tightest quota window, when there is one', () => {
    const entry = (id: string, percents: number[]): UsageEntry => ({
      id, name: id, short: id, mark: 'letter', kind: 'subscription', active: true, checking: false, blocked: false,
      windows: percents.map((usedPercent) => ({ label: 'Semana', usedPercent, ring: true })), breakdown: [], workers: [], statsOnly: false,
    });
    expect(quotaUsed([])).toBeNull();
    expect(quotaUsed([entry('claude', [])])).toBeNull();
    expect(quotaUsed([entry('claude', [12.4, 61.6])])).toBe(62);
    expect(quotaUsed([entry('agy-a', [20]), entry('agy-b', [130])])).toBe(100);
  });

  it('matches a provider to its usage entries', () => {
    const entry = (id: string, statsOnly = false): UsageEntry => ({
      id, name: id, short: id, mark: 'letter', kind: 'api', active: true, checking: false, blocked: false,
      windows: [], breakdown: [], workers: [], statsOnly,
    });
    const all = [entry('claude'), entry('agy'), entry('agy-gemini'), entry('deepseek'), entry('money-deepseek', true)];
    expect(usageEntriesFor('agy', all).map((e) => e.id)).toEqual(['agy', 'agy-gemini']);
    expect(usageEntriesFor('deepseek', all).map((e) => e.id)).toEqual(['deepseek']);
    expect(usageEntriesFor(null, all)).toEqual([]);
  });
});

describe('PROVIDER_LINKS', () => {
  it('gives every provider a page to get started: its key or its install', () => {
    for (const p of PROVIDERS) {
      const links = PROVIDER_LINKS[p.id];
      expect(links.key ?? links.install, p.id).toMatch(/^https:\/\//);
    }
  });

  it('lets the providers that read a key take it on the screen', () => {
    for (const p of PROVIDERS) {
      const links = PROVIDER_LINKS[p.id];
      if (links.key) expect(links.keyTarget, p.id).toBeDefined();
    }
  });
});

describe('OpenAI-compatible presets', () => {
  it('are providers of their own, with the key read from their variable', () => {
    expect(providerOfPath('OpenAiCompatible.groq.Models')).toBe('groq');
    expect(providerOfPath('OpenAiCompatible.cerebras.ApiKeyVariable')).toBe('cerebras');
    expect(providerOfPath('OpenAiCompatible.nvidia.Models')).toBe('nvidia');
    const fields = [keyField('OpenAiCompatible.groq.ApiKeyVariable', 'GROQ_API_KEY', 'ausente')];
    const get = getter({ 'OpenAiCompatible.groq.Enabled': true, 'OpenAiCompatible.groq.ApiKeyVariable': 'GROQ_API_KEY' });
    expect(providerStatus('groq', get, caps(), fields)).toEqual({ tone: 'warn', text: expect.stringContaining('GROQ_API_KEY') });
  });
});
