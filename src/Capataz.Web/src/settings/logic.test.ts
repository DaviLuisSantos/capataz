import { describe, expect, it } from 'vitest';
import type { ConfigField, ConfigView } from '../types';
import {
  buildPatch, currentOf, dependencyMet, fallbackOf, groupFields, isLocked, isModified, isSameValue, isSecretField,
  nextPort, parseFieldErrors, searchFields, valueOf,
} from './logic';
import type { FieldItem, PendingChange, SettingMeta } from './types';

const field = (path: string, over: Partial<ConfigField> = {}): ConfigField => ({
  path, type: 'string', origin: 'default', ...over,
});
const item = (path: string, meta: Partial<SettingMeta> = {}, over: Partial<ConfigField> = {}): FieldItem => ({
  f: field(path, over),
  meta: { category: 'geral', group: 'G', label: path, tier: 'essential', control: 'text', ...meta },
});
const group = (items: FieldItem[], opts: {
  values?: Record<string, unknown>; pending?: Record<string, PendingChange>; errors?: Record<string, string>;
} = {}) => groupFields(items, {
  get: (p) => opts.values?.[p], pending: opts.pending ?? {}, errors: opts.errors ?? {},
});
const paths = (list: FieldItem[]) => list.map((i) => i.f.path);

describe('field helpers', () => {
  it('compares values structurally and treats null as undefined', () => {
    expect(isSameValue(['a'], ['a'])).toBe(true);
    expect(isSameValue(null, undefined)).toBe(true);
    expect(isSameValue(1, '1')).toBe(false);
  });

  it('detects secrets by flag or by ApiKey suffix', () => {
    expect(isSecretField(field('X', { secret: true }))).toBe(true);
    expect(isSecretField(field('Gemini.ApiKey'))).toBe(true);
    expect(isSecretField(field('Gemini.ApiKeyVariable'))).toBe(false);
  });

  it('classifies modified and locked origins', () => {
    for (const origin of ['machine', 'env', 'cli'] as const) expect(isModified(field('X', { origin }))).toBe(true);
    for (const origin of ['default', 'base', 'detected'] as const) expect(isModified(field('X', { origin }))).toBe(false);
    expect(isLocked(field('X', { origin: 'env' }))).toBe(true);
    expect(isLocked(field('X', { origin: 'cli' }))).toBe(true);
    expect(isLocked(field('X', { origin: 'machine' }))).toBe(false);
  });

  it('falls back to detected, then base, then default', () => {
    expect(fallbackOf(field('X', { detected: 1, base: 2, default: 3 }))).toBe(1);
    expect(fallbackOf(field('X', { base: 2, default: 3 }))).toBe(2);
    expect(fallbackOf(field('X', { default: 3 }))).toBe(3);
  });
});

describe('currentOf / valueOf', () => {
  const f = field('X', { origin: 'machine', effective: 1, machine: 2, base: 3 });

  it('uses the effective value while no restart is pending', () => {
    expect(currentOf(f, false)).toBe(1);
    expect(valueOf(f, undefined, false)).toBe(1);
  });

  it('uses the saved value while a restart is pending', () => {
    expect(currentOf(f, true)).toBe(2);
    expect(valueOf(f, undefined, true)).toBe(2);
    expect(valueOf(field('X', { origin: 'base', effective: 1, base: 3 }), undefined, true)).toBe(3);
  });

  it('keeps env and cli values even with a restart pending', () => {
    expect(valueOf(field('X', { origin: 'env', effective: 1, machine: 2 }), undefined, true)).toBe(1);
    expect(valueOf(field('X', { origin: 'cli', effective: 1, machine: 2 }), undefined, true)).toBe(1);
  });

  it('prefers the pending change', () => {
    expect(valueOf(f, { kind: 'set', value: 9 }, true)).toBe(9);
    expect(valueOf(f, { kind: 'set', value: false }, false)).toBe(false);
    expect(valueOf(f, { kind: 'remove' }, true)).toBe(3);
  });
});

describe('dependencyMet', () => {
  const get = (p: string) => ({ 'A.On': true, 'A.Off': false, 'A.Mode': 'fast' }[p]);
  const meta = (dependsOn?: SettingMeta['dependsOn']) => item('X', { dependsOn }).meta;

  it('is met without a dependency', () => {
    expect(dependencyMet(meta(), get)).toBe(true);
  });

  it('defaults equals to true', () => {
    expect(dependencyMet(meta({ path: 'A.On' }), get)).toBe(true);
    expect(dependencyMet(meta({ path: 'A.Off' }), get)).toBe(false);
  });

  it('compares with an explicit value', () => {
    expect(dependencyMet(meta({ path: 'A.Mode', equals: 'fast' }), get)).toBe(true);
    expect(dependencyMet(meta({ path: 'A.Mode', equals: 'slow' }), get)).toBe(false);
    expect(dependencyMet(meta({ path: 'A.Off', equals: false }), get)).toBe(true);
  });
});

describe('groupFields', () => {
  it('groups by name and splits essential from the rest, keeping the input order', () => {
    const out = group([
      item('A', { group: 'Um' }),
      item('B', { group: 'Dois', tier: 'advanced' }),
      item('C', { group: 'Um', tier: 'expert' }),
      item('D', { group: 'Um' }),
      item('E', { group: 'Um', tier: 'advanced' }),
    ]);
    expect(out.map((g) => g.name)).toEqual(['Um', 'Dois']);
    expect(paths(out[0].essential)).toEqual(['A', 'D']);
    expect(paths(out[0].more)).toEqual(['C', 'E']);
    expect(paths(out[1].essential)).toEqual([]);
    expect(paths(out[1].more)).toEqual(['B']);
  });

  it('leaves out structured editors and provider fields', () => {
    expect(group([
      item('A', { structuredEditor: 'notifiers' }),
      item('B', { provider: 'claude' }),
    ])).toEqual([]);
  });

  it('hides legacy fields unless modified or pending', () => {
    const items = [
      item('Old', { legacy: true }),
      item('OldMachine', { legacy: true }, { origin: 'machine' }),
      item('OldPending', { legacy: true }),
    ];
    const out = group(items, { pending: { OldPending: { kind: 'set', value: 1 } } });
    expect(paths(out[0].essential)).toEqual(['OldMachine', 'OldPending']);
  });

  it('hides fields whose dependency is not met', () => {
    const items = [item('On'), item('Child', { dependsOn: { path: 'On' } })];
    expect(paths(group(items, { values: { On: false } })[0].essential)).toEqual(['On']);
    expect(paths(group(items, { values: { On: true } })[0].essential)).toEqual(['On', 'Child']);
  });

  it('keeps a field with an unmet dependency while it is pending or has an error', () => {
    const items = [item('Child', { dependsOn: { path: 'On' } })];
    expect(paths(group(items, { pending: { Child: { kind: 'remove' } } })[0].essential)).toEqual(['Child']);
    expect(paths(group(items, { errors: { Child: 'ruim' } })[0].essential)).toEqual(['Child']);
  });

  it('raises a pending field from more to essential, in its original position', () => {
    const items = [item('A'), item('B', { tier: 'advanced' }), item('C'), item('D', { tier: 'expert' })];
    const out = group(items, { pending: { B: { kind: 'set', value: 1 } } });
    expect(paths(out[0].essential)).toEqual(['A', 'B', 'C']);
    expect(paths(out[0].more)).toEqual(['D']);
  });

  it('raises a field with an error from more to essential', () => {
    const items = [item('A', { tier: 'advanced' }), item('B', { tier: 'expert' })];
    const out = group(items, { errors: { B: 'valor inválido' } });
    expect(paths(out[0].essential)).toEqual(['B']);
    expect(paths(out[0].more)).toEqual(['A']);
  });
});

describe('searchFields', () => {
  const items = [
    item('Port', { label: 'Porta local', description: 'Onde a API escuta.', group: 'Rede' }),
    item('Repair.MaxAttempts', { category: 'reparo', label: 'Máximo de tentativas', group: 'Correção' }),
    item('Providers.Foo', { category: 'sistema', label: 'Catálogo de provedores (sem efeito)', group: 'Catálogo', legacy: true }),
    item('Gemini.Model', { category: 'provedores', label: 'Modelo principal', group: 'Google Gemini', provider: 'gemini' }),
  ];
  const find = (q: string) => paths(searchFields(items, q));

  it('ignores accents and case, both ways', () => {
    expect(find('maximo')).toEqual(['Repair.MaxAttempts']);
    expect(find('MÁXIMO')).toEqual(['Repair.MaxAttempts']);
    expect(find('correcao')).toEqual(['Repair.MaxAttempts']);
  });

  it('searches label, description, group, category and key', () => {
    expect(find('local')).toEqual(['Port']);
    expect(find('escuta')).toEqual(['Port']);
    expect(find('rede')).toEqual(['Port']);
    expect(find('reparo')).toEqual(['Repair.MaxAttempts']);
    expect(find('maxattempts')).toEqual(['Repair.MaxAttempts']);
  });

  it('requires every word to match', () => {
    expect(find('modelo gemini')).toEqual(['Gemini.Model']);
    expect(find('modelo porta')).toEqual([]);
  });

  it('includes legacy, provider fields and Providers.*', () => {
    expect(find('providers.foo')).toEqual(['Providers.Foo']);
    expect(find('principal')).toEqual(['Gemini.Model']);
  });

  it('returns everything for a blank query', () => {
    expect(find('   ')).toEqual(paths(items));
  });
});

describe('buildPatch', () => {
  it('splits sets and removals', () => {
    expect(buildPatch({
      Port: { kind: 'set', value: 6000 },
      'Ollama.Enabled': { kind: 'set', value: false },
      Profile: { kind: 'remove' },
    })).toEqual({ set: { Port: 6000, 'Ollama.Enabled': false }, remove: ['Profile'] });
  });

  it('is empty without pending changes', () => {
    expect(buildPatch({})).toEqual({ set: {}, remove: [] });
  });
});

describe('parseFieldErrors', () => {
  it('joins the messages of each field', () => {
    expect(parseFieldErrors(JSON.stringify({ errors: { Port: ['fora da faixa', 'ocupada'], Profile: 'inválido' } })))
      .toEqual({ Port: 'fora da faixa; ocupada', Profile: 'inválido' });
  });

  it('returns nothing for a body without field errors', () => {
    expect(parseFieldErrors('not json')).toEqual({});
    expect(parseFieldErrors('null')).toEqual({});
    expect(parseFieldErrors(JSON.stringify({ title: 'x' }))).toEqual({});
  });
});

describe('nextPort', () => {
  const view = (over: Partial<ConfigField>, pendingRestart = true): ConfigView => ({
    fields: [field('Port', { type: 'int', ...over })], baseOrigin: 'repo', baseDirty: false, pendingRestart,
  });

  it('returns the saved port when it differs from the running one', () => {
    expect(nextPort(view({ origin: 'machine', effective: 5317, machine: 6000 }), 5317)).toBe(6000);
  });

  it('returns the fallback when the machine value was removed', () => {
    expect(nextPort(view({ origin: 'machine', effective: 6000, base: 5317 }), 6000)).toBe(5317);
  });

  it('returns null when the port stays the same', () => {
    expect(nextPort(view({ origin: 'machine', effective: 5317, machine: 5317 }), 5317)).toBeNull();
  });

  it('returns null without a pending restart', () => {
    expect(nextPort(view({ origin: 'machine', effective: 5317, machine: 6000 }, false), 5317)).toBeNull();
  });

  it('returns null when env or cli decide the port', () => {
    expect(nextPort(view({ origin: 'cli', effective: 5317, machine: 6000 }), 5317)).toBeNull();
    expect(nextPort(view({ origin: 'env', effective: 5317, machine: 6000 }), 5317)).toBeNull();
  });

  it('returns null without a usable Port field', () => {
    expect(nextPort({ fields: [], baseOrigin: 'repo', baseDirty: false, pendingRestart: true }, 5317)).toBeNull();
    expect(nextPort(view({}), 5317)).toBeNull();
  });
});
