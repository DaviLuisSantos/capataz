// Pure parts of the store: frame batching, merging of history, preferences. Only the appearance tests import the store, over stubbed globals.
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  RAW_MAX, applyPending, appendLive, appendTail, clearLive, emptyPending, isCheckEvent, jobKey, mergeCalls, mergeEvents, mergeMarks,
  parseDetail, parseView, startsRun, upsertCalls,
} from './activity';
import type { ActivityState } from './activity';
import type { JobEvent, LogLine, ToolCall } from './types';

const call = (id: string, seq: number, over: Partial<ToolCall> = {}): ToolCall => ({
  id, seq, taskId: 't1', subtaskId: 's1', source: 'worker', kind: 'read', tool: 'Read', target: 'src/A.cs', state: 'running',
  at: '2026-01-01T10:00:00Z', ...over,
});
const line = (n: number, at = '2026-01-01T10:00:00Z'): LogLine => ({ key: 'e' + n, at, subtaskId: null, tag: 'job', tone: 'info', text: 't' + n });
const state = (): ActivityState => ({ raw: [], live: {}, calls: {} });

describe('appendTail / appendLive / clearLive', () => {
  it('keeps the last lines and returns the same list when there is nothing to add', () => {
    const a = [1, 2, 3];
    expect(appendTail(a, [], 5)).toBe(a);
    expect(appendTail(a, [4, 5, 6], 4)).toEqual([3, 4, 5, 6].slice(-4));
  });

  it('keeps the last 200 live lines per key, each key apart', () => {
    const many = Array.from({ length: 250 }, (_, i) => 'l' + i);
    const live = appendLive({}, { s1: many, job: ['x'] });
    expect(live.s1).toHaveLength(200);
    expect(live.s1[0]).toBe('l50');
    expect(live.job).toEqual(['x']);
    expect(appendLive(live, {})).toBe(live);
  });

  it('clears one key and leaves the others', () => {
    const live = { s1: ['a'], job: ['b'] };
    expect(clearLive(live, 's1')).toEqual({ job: ['b'] });
    expect(clearLive(live, 'nope')).toBe(live);
  });
});

describe('applyPending', () => {
  it('returns the same state when nothing is pending', () => {
    const d = state();
    expect(applyPending(d, emptyPending())).toBe(d);
  });

  it('applies raw, live and calls in one step; the raw console keeps 2000 lines', () => {
    const p = emptyPending();
    for (let i = 0; i < RAW_MAX + 10; i++) p.raw.push(line(i));
    p.live[jobKey('s1')] = ['ok'];
    p.calls.push(call('t1:1:a', 1));
    const d = applyPending(state(), p);
    expect(d.raw).toHaveLength(RAW_MAX);
    expect(d.live.s1).toEqual(['ok']);
    expect(d.calls.s1).toHaveLength(1);
  });
});

describe('mergeCalls (SSE and HTTP show the same action once)', () => {
  it('groups by subtask, with the job key for a request-level action', () => {
    const m = mergeCalls({}, [call('a', 1), call('b', 2, { subtaskId: null }), call('c', 3, { subtaskId: 's2' })]);
    expect(Object.keys(m).sort()).toEqual(['job', 's1', 's2']);
  });

  it('keeps one entry per id and the highest seq, whatever the order of arrival', () => {
    const viaSse = mergeCalls({}, [call('a', 1), call('a', 3, { state: 'ok' })]);
    const viaHttp = mergeCalls(viaSse, [call('a', 2, { state: 'running' }), call('a', 3, { state: 'ok' })]);
    expect(viaHttp.s1).toHaveLength(1);
    expect(viaHttp.s1[0].state).toBe('ok');
    expect(viaHttp.s1[0].seq).toBe(3);
    expect(viaHttp).toBe(viaSse);
  });

  it('returns the same map and the same list when nothing changed', () => {
    const first = mergeCalls({}, [call('a', 1)]);
    expect(mergeCalls(first, [call('a', 1)])).toBe(first);
    const list = first.s1;
    expect(upsertCalls(list, [call('a', 1)])).toBe(list);
  });

  it('only replaces the keys that changed', () => {
    const base = mergeCalls({}, [call('a', 1), call('c', 1, { subtaskId: 's2' })]);
    const next = mergeCalls(base, [call('a', 2, { state: 'ok' })]);
    expect(next).not.toBe(base);
    expect(next.s2).toBe(base.s2);
  });
});

describe('mergeEvents / mergeMarks', () => {
  const ev = (id: number): JobEvent => ({ id, type: 'job.created', at: '2026-01-01T10:00:00Z', subtaskId: null, payload: {} });

  it('merges durable events by id, in order', () => {
    const a = [ev(1), ev(3)];
    const m = mergeEvents(a, [ev(2), ev(3)]);
    expect(m.map((e) => e.id)).toEqual([1, 2, 3]);
    expect(mergeEvents(m, [ev(1)])).toBe(m);
  });

  it('merges marks by key, in order of time, without repeats', () => {
    const a = [line(3, '2026-01-01T10:00:03Z')];
    const m = mergeMarks(a, [line(1, '2026-01-01T10:00:01Z'), line(3, '2026-01-01T10:00:03Z')]);
    expect(m.map((l) => l.key)).toEqual(['e1', 'e3']);
    expect(mergeMarks(m, [line(1)])).toBe(m);
  });
});

describe('event classes and preferences', () => {
  it('a new run starts with verify.started and job.verify.started only', () => {
    expect(startsRun('verify.started')).toBe(true);
    expect(startsRun('job.verify.started')).toBe(true);
    expect(startsRun('verify.finished')).toBe(false);
    expect(startsRun('worker.started')).toBe(false);
  });

  it('test and dependency events are cards, not marks', () => {
    for (const t of ['verify.started', 'verify.finished', 'job.verify.started', 'job.verify.finished', 'dependencies.synced'])
      expect(isCheckEvent(t)).toBe(true);
    expect(isCheckEvent('task.failed')).toBe(false);
  });

  it('reads the saved preferences and falls back to the defaults', () => {
    expect(parseDetail(null)).toBe('auto');
    expect(parseDetail('summary')).toBe('summary');
    expect(parseDetail('detailed')).toBe('detailed');
    expect(parseDetail('x')).toBe('auto');
    expect(parseView(null)).toBe('activity');
    expect(parseView('console')).toBe('console');
  });
});

describe('appearance', () => {
  async function load(saved: Record<string, string>) {
    const storage = new Map(Object.entries(saved));
    const props = new Map<string, string>();
    const style = { colorScheme: '', setProperty: (k: string, v: string) => { props.set(k, v); } };
    const posted: any[] = [];
    const noop = () => {};
    vi.resetModules();
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => storage.get(k) ?? null,
      setItem: (k: string, v: string) => { storage.set(k, v); },
      removeItem: (k: string) => { storage.delete(k); },
    });
    vi.stubGlobal('document', { hidden: false, getElementById: () => null, documentElement: { dataset: {}, style }, addEventListener: noop });
    vi.stubGlobal('location', { hash: '' });
    vi.stubGlobal('history', { replaceState: noop, pushState: noop });
    vi.stubGlobal('window', {
      addEventListener: noop, setTimeout, clearTimeout, focus: noop,
      chrome: { webview: { postMessage: (m: any) => { posted.push(m); } } },
    });
    return { store: await import('./store'), storage, props, style, posted };
  }

  afterEach(() => { vi.unstubAllGlobals(); });

  it('migrates the old theme and applies it on import, without writing the old key', async () => {
    const { store, storage, props, style } = await load({ 'capataz.theme': 'light' });
    expect(store.appearance.value.theme).toBe('cal');
    expect(store.themeIsLight.value).toBe(true);
    expect(style.colorScheme).toBe('light');
    expect(props.get('--g1')).toBe('#ffffff');
    expect(storage.get('capataz.theme')).toBe('light');
    expect(JSON.parse(storage.get('capataz.appearance')!).theme).toBe('cal');
  });

  it('toggles between prumo and cal and tells the desktop', async () => {
    const { store, props, style, posted } = await load({});
    expect(store.appearance.value.theme).toBe('prumo');
    expect(posted.at(-1)).toMatchObject({ type: 'theme', value: 'prumo', background: '#15181b', dark: true });
    store.toggleLightDark();
    expect(store.appearance.value.theme).toBe('cal');
    expect(posted.at(-1)).toMatchObject({ type: 'theme', value: 'light', background: '#ffffff', dark: false });
    expect(style.colorScheme).toBe('light');
    for (const k of ['background', 'foreground', 'accent', 'caption']) expect(posted.at(-1)[k]).toMatch(/^#[0-9a-f]{6}$/);
    store.toggleLightDark();
    expect(props.get('--g1')).toBe('#15181b');
  });

  it('keeps a patch valid: size is clamped and a custom theme without colors falls back', async () => {
    const { store, props } = await load({});
    store.setAppearance({ size: 40 });
    expect(store.appearance.value.size).toBe(18);
    store.setAppearance({ theme: 'meu' });
    expect(store.appearance.value.theme).toBe('prumo');
    store.setAppearance({ compact: true });
    expect(props.get('--py')).toBe('3px');
  });
});
