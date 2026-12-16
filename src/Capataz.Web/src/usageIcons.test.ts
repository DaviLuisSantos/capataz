import { beforeEach, describe, expect, it } from 'vitest';
import type { UsageEntry, WorkerInfo } from './types';
import {
  hasReading, iconPrefs, iconStates, isSpent, looseWorkers, moveIcon, orderEntries, parseIconPrefs,
  pausedWorkers, resetIcons, setIconMode, type IconMode, type IconPrefs,
} from './usageIcons';

const now = Date.parse('2026-12-16T12:00:00Z');
const later = '2026-12-16T13:00:00Z';
const before = '2026-12-16T11:00:00Z';

const entry = (id: string, over: Partial<UsageEntry> = {}): UsageEntry => ({
  id, name: id, short: id, mark: 'letter', kind: 'custom', active: true, checking: false, blocked: false,
  windows: [], breakdown: [], workers: [], statsOnly: false, ...over,
});
const win = (usedPercent: number, ring = true) => ({ label: 'Semana', usedPercent, ring });
const worker = (name: string, circuitOpenUntil: string | null = null): WorkerInfo => ({
  name, description: '', billing: 'subscription', costRank: 0, direct: false, needsPlan: false,
  answersInPlace: false, circuitOpenUntil,
});
const prefs = (modes: Record<string, IconMode> = {}, order: string[] = []): IconPrefs => ({ order, modes });
const one = (e: UsageEntry, mode: IconMode, workers: WorkerInfo[] = []) =>
  iconStates([e], prefs(mode === 'auto' ? {} : { [e.id]: mode }), workers, now)[0];

describe('parseIconPrefs', () => {
  it.each([null, '', '{', 'null', '[]', '3'])('invalid input %s', (raw) => {
    expect(parseIconPrefs(raw)).toEqual({ order: [], modes: {} });
  });

  it('drops unknown modes and non-string ids', () => {
    expect(parseIconPrefs(JSON.stringify({ order: ['a', 3, 'b'], modes: { a: 'never', b: 'sometimes', c: 'always' } })))
      .toEqual({ order: ['a', 'b'], modes: { a: 'never', c: 'always' } });
    expect(parseIconPrefs(JSON.stringify({ order: 'a', modes: [] }))).toEqual({ order: [], modes: {} });
  });
});

describe('saved preferences', () => {
  beforeEach(() => resetIcons());

  it('sets a mode and removes the key on auto', () => {
    setIconMode('claude', 'never');
    expect(iconPrefs.value.modes).toEqual({ claude: 'never' });
    setIconMode('claude', 'auto');
    expect(iconPrefs.value.modes).toEqual({});
  });

  it('moves and saves the whole order', () => {
    moveIcon('b', -1, ['a', 'b', 'c']);
    expect(iconPrefs.value.order).toEqual(['b', 'a', 'c']);
    moveIcon('a', 1, ['b', 'a', 'c']);
    expect(iconPrefs.value.order).toEqual(['b', 'c', 'a']);
  });

  it('does nothing at the start, at the end or for an unknown id', () => {
    const initial = iconPrefs.value;
    moveIcon('a', -1, ['a', 'b']);
    moveIcon('b', 1, ['a', 'b']);
    moveIcon('x', 1, ['a', 'b']);
    expect(iconPrefs.value).toBe(initial);
  });

  it('resets order and modes', () => {
    setIconMode('a', 'always');
    moveIcon('a', 1, ['a', 'b']);
    resetIcons();
    expect(iconPrefs.value).toEqual({ order: [], modes: {} });
  });
});

describe('orderEntries', () => {
  const ids = (order: string[]) => orderEntries(['a', 'b', 'c', 'd'].map((id) => entry(id)), prefs({}, order)).map((e) => e.id);

  it('puts new entries at the end, in server order', () => {
    expect(ids(['c', 'a'])).toEqual(['c', 'a', 'b', 'd']);
  });

  it('ignores ids that no longer exist', () => {
    expect(ids(['gone', 'd', 'old', 'b'])).toEqual(['d', 'b', 'a', 'c']);
  });
});

describe('readings and pauses', () => {
  it('hasReading needs a window or a balance', () => {
    expect(hasReading(entry('a'))).toBe(false);
    expect(hasReading(entry('a', { balance: null }))).toBe(false);
    expect(hasReading(entry('a', { windows: [win(10)] }))).toBe(true);
    expect(hasReading(entry('a', { balance: { label: 'Saldo', amount: 0, currency: 'USD' } }))).toBe(true);
  });

  it('isSpent is blocked or a ring window at 100%', () => {
    expect(isSpent(entry('a', { blocked: true }))).toBe(true);
    expect(isSpent(entry('a', { windows: [win(100)] }))).toBe(true);
    expect(isSpent(entry('a', { windows: [win(100, false)] }))).toBe(false);
    expect(isSpent(entry('a', { windows: [win(99)] }))).toBe(false);
  });

  it('pausedWorkers keeps only circuits open in the future', () => {
    expect(pausedWorkers([worker('a', later), worker('b', before), worker('c')], now).map((w) => w.name)).toEqual(['a']);
  });
});

describe('iconStates', () => {
  const read = { windows: [win(40)] };
  const spent = { windows: [win(100)] };

  it.each<[IconMode, boolean, boolean]>([
    ['auto', true, true], ['auto', false, false],
    ['always', true, true], ['always', false, true],
    ['never', true, false], ['never', false, false],
  ])('mode %s with reading=%s is visible=%s', (mode, reading, visible) => {
    expect(one(entry('a', reading ? read : {}), mode)).toMatchObject({ mode, visible, forced: false, stopped: false });
  });

  it('auto hides an inactive entry', () => {
    expect(one(entry('a', { ...read, active: false }), 'auto').visible).toBe(false);
  });

  it('does not bring back a disabled provider at 100%', () => {
    expect(one(entry('a', { ...spent, active: false }), 'auto')).toMatchObject({ stopped: true, visible: false, forced: false });
    expect(one(entry('a', { ...spent, active: false }), 'never')).toMatchObject({ visible: false, forced: false });
  });

  it('brings back a hidden stopped entry with forced', () => {
    expect(one(entry('a', spent), 'never')).toMatchObject({ visible: true, forced: true });
    expect(one(entry('a', { workers: ['x'] }), 'auto', [worker('x', later)])).toMatchObject({ visible: true, forced: true });
    expect(one(entry('a', spent), 'always')).toMatchObject({ visible: true, forced: false });
  });

  it('is not stopped with one of two workers paused', () => {
    const state = one(entry('a', { ...read, workers: ['x', 'y'] }), 'auto', [worker('x', later), worker('y')]);
    expect(state.stopped).toBe(false);
    expect(state.pausedWorkers.map((w) => w.name)).toEqual(['x']);
  });

  it('is stopped with all workers paused, but not with none listed', () => {
    const workers = [worker('x', later), worker('y', later)];
    expect(one(entry('a', { ...read, workers: ['x', 'y'] }), 'auto', workers).stopped).toBe(true);
    expect(one(entry('a', read), 'auto', workers).stopped).toBe(false);
  });

  it('leaves statsOnly out and comes ordered', () => {
    const list = [entry('a'), entry('money-x', { statsOnly: true }), entry('b')];
    expect(iconStates(list, prefs({}, ['b', 'a']), [], now).map((s) => s.entry.id)).toEqual(['b', 'a']);
  });
});

describe('looseWorkers', () => {
  it('returns paused workers without an icon entry', () => {
    const list = [entry('a', { workers: ['x'] }), entry('s', { workers: ['z'], statsOnly: true })];
    const workers = [worker('x', later), worker('y', later), worker('z', later), worker('w')];
    expect(looseWorkers(list, workers, now).map((w) => w.name)).toEqual(['y', 'z']);
  });
});
