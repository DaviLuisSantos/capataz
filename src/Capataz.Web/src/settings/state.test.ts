import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ConfigField, ConfigView } from '../types';
import { settingsCategory } from './route';
import {
  apply, applyNow, baseDiff, caps, discard, editorContext, fieldErrors, filterMode, forbidden, items, load, message,
  pending, pendingCount, promote, prune, query, readOnly, readPath, revert, saveAndApply, saveOnly, setPath, view,
} from './state';

const field = (path: string, over: Partial<ConfigField> = {}): ConfigField => ({
  path, type: 'string', origin: 'default', ...over,
});
const makeView = (pendingRestart: boolean, port: Partial<ConfigField> = {}): ConfigView => ({
  fields: [
    field('Port', { type: 'int', origin: 'base', effective: 5317, base: 5317, ...port }),
    field('Profile', { origin: 'base', effective: 'auto', base: 'auto' }),
    field('GitSync', { type: 'bool', origin: 'machine', effective: true, machine: true, base: false }),
    field('Gemini.ApiKey', { secret: true }),
  ],
  baseOrigin: 'repo', baseDirty: false, pendingRestart,
});

type Reply = { status?: number; body?: unknown } | 'network';
const calls: Array<{ method: string; path: string; body: unknown }> = [];
let routes: Record<string, Reply[]> = {};
/** Queues the answers of one "METHOD /path"; the last one repeats. */
const on = (key: string, ...replies: Reply[]) => { routes[key] = replies; };
const count = (key: string) => calls.filter((c) => `${c.method} ${c.path}` === key).length;

beforeEach(() => {
  discard();
  calls.length = 0;
  routes = {};
  view.value = makeView(false);
  caps.value = null;
  query.value = '';
  filterMode.value = 'all';
  forbidden.value = false;
  message.value = null;
  baseDiff.value = null;
  apply.value = { phase: 'idle', runningJobs: 0 };
  settingsCategory.value = 'geral';
  vi.useFakeTimers();
  vi.stubGlobal('fetch', vi.fn(async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    calls.push({ method, path, body: init?.body ? JSON.parse(String(init.body)) : undefined });
    const queue = routes[`${method} ${path}`];
    if (!queue) throw new Error(`unexpected ${method} ${path}`);
    const reply = queue.length > 1 ? queue.shift()! : queue[0];
    if (reply === 'network') throw new TypeError('Failed to fetch');
    return new Response(JSON.stringify(reply.body ?? {}), { status: reply.status ?? 200 });
  }));
});

afterEach(() => {
  // Ends any polling cycle left running by the test.
  vi.clearAllTimers();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('pending edits', () => {
  it('records a value that differs from the current one', () => {
    setPath('Profile', 'multi');
    expect(pending.value).toEqual({ Profile: { kind: 'set', value: 'multi' } });
    expect(pendingCount.value).toBe(1);
    expect(readPath('profile')).toBe('multi');
  });

  it('drops the pending entry when the value is back to the current one', () => {
    setPath('Profile', 'multi');
    setPath('profile', 'auto');
    expect(pending.value).toEqual({});
  });

  it('compares with the saved value while a restart is pending', () => {
    view.value = makeView(true, { origin: 'machine', machine: 6000 });
    setPath('Port', 6000);
    expect(pending.value).toEqual({});
    setPath('Port', 5317);
    expect(pending.value).toEqual({ Port: { kind: 'set', value: 5317 } });
  });

  it('keeps a secret pending even if it equals the masked value', () => {
    setPath('Gemini.ApiKey', null);
    expect(pending.value['Gemini.ApiKey']).toEqual({ kind: 'set', value: null });
  });

  it('clears the error of the edited field', () => {
    fieldErrors.value = { Profile: 'ruim', Port: 'ruim' };
    setPath('Profile', 'multi');
    expect(fieldErrors.value).toEqual({ Port: 'ruim' });
  });

  it('reverts to a removal when there is a machine value, else drops the edit', () => {
    revert(view.value!.fields[2]);
    expect(pending.value).toEqual({ GitSync: { kind: 'remove' } });
    expect(readPath('GitSync')).toBe(false);
    setPath('Profile', 'multi');
    revert(view.value!.fields[1]);
    expect(pending.value).toEqual({ GitSync: { kind: 'remove' } });
  });

  it('discards edits and field errors', () => {
    setPath('Profile', 'multi');
    fieldErrors.value = { Profile: 'ruim' };
    discard();
    expect(pending.value).toEqual({});
    expect(fieldErrors.value).toEqual({});
  });

  it('registers beforeunload only while there are edits', () => {
    const add = vi.mocked(window.addEventListener);
    const remove = vi.mocked(window.removeEventListener);
    add.mockClear();
    remove.mockClear();
    setPath('Profile', 'multi');
    setPath('Port', 6000);
    expect(add.mock.calls.filter((c) => c[0] === 'beforeunload')).toHaveLength(1);
    expect(remove.mock.calls.filter((c) => c[0] === 'beforeunload')).toHaveLength(0);
    discard();
    expect(remove.mock.calls.filter((c) => c[0] === 'beforeunload')).toHaveLength(1);
  });
});

describe('editorContext', () => {
  it('exposes the state and edits it', () => {
    const ctx = editorContext();
    expect(ctx.fields).toBe(view.value!.fields);
    expect(ctx.restartPending).toBe(false);
    ctx.onSet('McpServers.a.Url', 'http://x');
    ctx.onSet('McpServers.a.Type', 'http');
    ctx.onSet('McpServers.ab.Type', 'http');
    ctx.onRemovePending('mcpservers.a');
    expect(Object.keys(pending.value)).toEqual(['McpServers.ab.Type']);
  });

  it('deletes a path together with the edits under it', () => {
    const ctx = editorContext();
    ctx.onSet('McpServers.a.Url', 'http://x');
    ctx.onDeletePath('McpServers.a');
    expect(pending.value).toEqual({ 'McpServers.a': { kind: 'remove' } });
  });
});

describe('items and readOnly', () => {
  it('orders the fields as the meta files do, with uncurated fields last', () => {
    view.value = {
      ...makeView(false),
      fields: [field('Zzz.Unknown'), field('GitSync'), field('Aaa.Unknown'), field('Port'), field('Profile')],
    };
    expect(items.value.map((i) => i.f.path)).toEqual(['Profile', 'Port', 'GitSync', 'Zzz.Unknown', 'Aaa.Unknown']);
  });

  it('is read-only when forbidden or while saving or restarting', () => {
    expect(readOnly.value).toBe(false);
    forbidden.value = true;
    expect(readOnly.value).toBe(true);
    forbidden.value = false;
    apply.value = { phase: 'restarting', runningJobs: 0 };
    expect(readOnly.value).toBe(true);
    apply.value = { phase: 'waiting', runningJobs: 1 };
    expect(readOnly.value).toBe(false);
  });
});

describe('load', () => {
  it('reads the config and the capabilities', async () => {
    view.value = null;
    on('GET /config', { body: makeView(true) });
    on('GET /config/capabilities', { body: { ollamaUp: true } });
    await load();
    expect(view.value).toEqual(makeView(true));
    expect(caps.value).toEqual({ ollamaUp: true });
  });

  it('reports a failed read', async () => {
    on('GET /config', { status: 500, body: { detail: 'quebrou' } });
    on('GET /config/capabilities', 'network');
    await load();
    expect(message.value).toEqual({ tone: 'error', text: 'Não consegui ler a configuração: quebrou' });
    expect(caps.value).toBeNull();
  });
});

describe('saveOnly', () => {
  it('sends the patch and clears the saved edits', async () => {
    on('PUT /config/machine', { body: makeView(true) });
    setPath('Profile', 'multi');
    revert(view.value!.fields[2]);
    expect(await saveOnly()).toBe(true);
    expect(calls[0].body).toEqual({ set: { Profile: 'multi' }, remove: ['GitSync'] });
    expect(pending.value).toEqual({});
    expect(view.value!.pendingRestart).toBe(true);
    expect(message.value?.tone).toBe('ok');
  });

  it('on 400 fills the field errors, opens the category of the first one and clears the search', async () => {
    on('PUT /config/machine', { status: 400, body: { errors: { 'repair.maxattempts': ['fora da faixa'], Port: ['ocupada'] } } });
    view.value = { ...makeView(false), fields: [...makeView(false).fields, field('Repair.MaxAttempts', { type: 'int' })] };
    query.value = 'porta';
    setPath('Port', 6000);
    expect(await saveOnly()).toBe(false);
    expect(fieldErrors.value).toEqual({ 'Repair.MaxAttempts': 'fora da faixa', Port: 'ocupada' });
    expect(settingsCategory.value).toBe('reparo');
    expect(query.value).toBe('');
    expect(message.value?.tone).toBe('error');
    expect(pendingCount.value).toBe(1);
  });

  it('on 403 turns on forbidden', async () => {
    on('PUT /config/machine', { status: 403 });
    setPath('Profile', 'multi');
    expect(await saveOnly()).toBe(false);
    expect(forbidden.value).toBe(true);
    expect(message.value?.tone).toBe('error');
    expect(pendingCount.value).toBe(1);
  });
});

describe('promote and prune', () => {
  it('writes the machine value to the base, keeps the diff and removes the exception', async () => {
    on('PUT /config/base', { body: { ...makeView(true), diff: '+ GitSync' } });
    on('PUT /config/machine', { body: makeView(true) });
    await promote(view.value!.fields[2]);
    expect(calls.map((c) => c.body)).toEqual([
      { set: { GitSync: true }, remove: [] },
      { set: {}, remove: ['GitSync'] },
    ]);
    expect(baseDiff.value).toBe('+ GitSync');
    expect(message.value).toEqual({ tone: 'ok', text: 'GitSync promovido pra base.' });
  });

  it('prunes, reloads and lists what left the machine file', async () => {
    on('POST /config/machine/prune', { body: { removed: ['Port'] } });
    on('GET /config', { body: makeView(false) });
    on('GET /config/capabilities', { body: {} });
    await prune();
    expect(count('GET /config')).toBe(1);
    expect(message.value).toEqual({ tone: 'ok', text: 'Saíram da máquina: Port.' });
  });
});

describe('saveAndApply', () => {
  const APPLY = 'POST /config/apply?whenIdle=true';

  it('saves, asks for the restart and polls every second until the new server answers', async () => {
    on('PUT /config/machine', { body: makeView(true) });
    on(APPLY, { body: { status: 'restarting', runningJobs: 0 } });
    on('GET /config', 'network', { body: makeView(true) }, { body: makeView(false) });
    setPath('Profile', 'multi');
    await saveAndApply();
    expect(calls.map((c) => `${c.method} ${c.path}`)).toEqual(['PUT /config/machine', APPLY]);
    expect(apply.value.phase).toBe('restarting');

    await vi.advanceTimersByTimeAsync(1000); // network failure is tolerated
    expect(apply.value.phase).toBe('restarting');
    await vi.advanceTimersByTimeAsync(1000); // the old server still answers
    expect(apply.value.phase).toBe('restarting');
    await vi.advanceTimersByTimeAsync(1000);
    expect(apply.value.phase).toBe('idle');
    expect(view.value!.pendingRestart).toBe(false);
    expect(message.value?.tone).toBe('ok');

    await vi.advanceTimersByTimeAsync(120_000);
    expect(count('GET /config')).toBe(3);
    expect(apply.value.phase).toBe('idle');
  });

  it('is in the saving phase while the save is in flight and goes back to idle if it fails', async () => {
    on('PUT /config/machine', { status: 400, body: { errors: { Profile: ['inválido'] } } });
    setPath('Profile', 'multi');
    const done = saveAndApply();
    expect(apply.value.phase).toBe('saving');
    await done;
    expect(apply.value.phase).toBe('idle');
    expect(count(APPLY)).toBe(0);
  });

  it('waits for running jobs, polls every 5 seconds and finishes', async () => {
    on('PUT /config/machine', { body: makeView(true) });
    on(APPLY, { body: { status: 'waiting', runningJobs: 2 } });
    on('GET /config', { body: makeView(true) }, 'network', { body: makeView(false) });
    setPath('Profile', 'multi');
    await saveAndApply();
    expect(apply.value).toEqual({ phase: 'waiting', runningJobs: 2 });

    await vi.advanceTimersByTimeAsync(4999);
    expect(count('GET /config')).toBe(0);
    await vi.advanceTimersByTimeAsync(1);
    expect(count('GET /config')).toBe(1);
    await vi.advanceTimersByTimeAsync(5000);
    expect(apply.value.phase).toBe('waiting');
    await vi.advanceTimersByTimeAsync(5000);
    expect(apply.value.phase).toBe('idle');
  });

  it('does not time out while waiting for jobs', async () => {
    on(APPLY, { body: { status: 'waiting', runningJobs: 1 } });
    on('GET /config', { body: makeView(true) });
    view.value = makeView(true);
    await applyNow(false);
    await vi.advanceTimersByTimeAsync(600_000);
    expect(apply.value.phase).toBe('waiting');
  });

  it('fails on 409 with the message of the server, with the edits already saved', async () => {
    on('PUT /config/machine', { body: makeView(true) });
    on(APPLY, { status: 409, body: { detail: 'base.json inválido' } });
    setPath('Profile', 'multi');
    await saveAndApply();
    expect(apply.value.phase).toBe('failed');
    expect(message.value).toEqual({ tone: 'error', text: 'base.json inválido' });
    expect(pending.value).toEqual({});
    await vi.advanceTimersByTimeAsync(10_000);
    expect(count('GET /config')).toBe(0);
  });

  it('fails on a 500 launch_failed with a readable message', async () => {
    on(APPLY, { status: 500, body: { status: 'launch_failed', runningJobs: 0 } });
    view.value = makeView(true);
    await applyNow(false);
    expect(apply.value.phase).toBe('failed');
    expect(message.value).toEqual({ tone: 'error', text: 'Não foi possível iniciar o novo servidor; o atual continua rodando.' });
  });

  it('fails when the restart gets no answer for 60 seconds, and stops polling', async () => {
    on('PUT /config/machine', { body: makeView(true) });
    on(APPLY, { body: { status: 'restarting', runningJobs: 0 } });
    on('GET /config', 'network');
    setPath('Profile', 'multi');
    await saveAndApply();
    await vi.advanceTimersByTimeAsync(59_999);
    expect(apply.value.phase).toBe('restarting');
    await vi.advanceTimersByTimeAsync(1);
    expect(apply.value.phase).toBe('failed');
    expect(message.value?.tone).toBe('error');
    const polled = count('GET /config');
    await vi.advanceTimersByTimeAsync(30_000);
    expect(count('GET /config')).toBe(polled);
  });

  it('does not poll when the port changes and gives the new address instead', async () => {
    on('PUT /config/machine', { body: makeView(true, { origin: 'machine', machine: 6000 }) });
    on(APPLY, { body: { status: 'restarting', runningJobs: 0 } });
    setPath('Port', 6000);
    await saveAndApply();
    expect(apply.value).toEqual({ phase: 'restarting', runningJobs: 0, newUrl: 'http://localhost:6000/#/config/geral' });
    await vi.advanceTimersByTimeAsync(120_000);
    expect(count('GET /config')).toBe(0);
    expect(apply.value.phase).toBe('restarting');
  });
});

describe('applyNow', () => {
  it('forces the restart and replaces the waiting cycle with a single new one', async () => {
    view.value = makeView(true);
    on('POST /config/apply?whenIdle=true', { body: { status: 'waiting', runningJobs: 1 } });
    on('POST /config/apply?whenIdle=false', { body: { status: 'restarting', runningJobs: 1 } });
    on('GET /config', { body: makeView(true) });
    await applyNow(false);
    await applyNow(true);
    expect(apply.value.phase).toBe('restarting');
    await vi.advanceTimersByTimeAsync(10_000);
    expect(count('GET /config')).toBe(10);
  });

  it('ignores the answer of a poll that belongs to a replaced cycle', async () => {
    view.value = makeView(true);
    on('POST /config/apply?whenIdle=true', { body: { status: 'waiting', runningJobs: 1 } });
    on('POST /config/apply?whenIdle=false', { status: 409, body: { detail: 'não' } });
    let release!: () => void;
    const gate = new Promise<void>((r) => { release = r; });
    const base = vi.mocked(fetch).getMockImplementation()!;
    vi.mocked(fetch).mockImplementation(async (input, init) => {
      if (input === '/config') { await gate; return new Response(JSON.stringify(makeView(false))); }
      return base(input, init);
    });
    await applyNow(false);
    await vi.advanceTimersByTimeAsync(5000);
    await applyNow(true);
    release();
    await vi.advanceTimersByTimeAsync(10_000);
    expect(apply.value.phase).toBe('failed');
    expect(view.value!.pendingRestart).toBe(true);
  });
});
