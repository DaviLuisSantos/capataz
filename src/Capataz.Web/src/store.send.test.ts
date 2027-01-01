// Sending a prompt: queue, draft, continuation and new sessions. The store needs a browser, so its globals are simulated.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

type Store = typeof import('./store');
interface Call { method: string; url: string; body: any }

const job = (id: string, over: Record<string, unknown> = {}): any => ({
  id, status: 'running', isTerminal: false, prompt: 'p-' + id, repoPath: 'C:\\repo', createdAt: '2026-01-01T10:00:0' + id.replace(/\D/g, '') + 'Z',
  question: true, ...over,
});
const done = (id: string, over: Record<string, unknown> = {}) => job(id, { status: 'completed', isTerminal: true, ...over });

let calls: Call[];
let listing: any[];
let details: Record<string, any>;
let onPost: (body: any) => any;
let onSync: () => void;
let project: Record<string, unknown>;
let pending: number | 'error';
let storage: Record<string, string>;

const json = (v: unknown, status = 200) => new Response(JSON.stringify(v), { status, headers: { 'Content-Type': 'application/json' } });

function fakeFetch(input: string, init?: RequestInit): Promise<Response> {
  const method = init?.method ?? 'GET';
  const body = init?.body ? JSON.parse(String(init.body)) : undefined;
  calls.push({ method, url: input, body });
  if (method === 'POST' && input === '/jobs') {
    try { return Promise.resolve(json(onPost(body))); } catch (e) { return Promise.resolve(json({ detail: (e as Error).message }, 400)); }
  }
  if (input === '/ui/local-git' && !body.prompt.startsWith('comit')) return Promise.resolve(json({ matched: false }));
  if (input.startsWith('/jobs?')) return Promise.resolve(json(listing));
  if (input.endsWith('/sync-base')) { onSync(); return Promise.resolve(json({ status: 'started' }, 202)); }
  const m = /^\/jobs\/([^/?]+)$/.exec(input);
  if (m && details[m[1]]) return Promise.resolve(json(details[m[1]]));
  if (input.startsWith('/ui/project?')) return Promise.resolve(json({ path: 'C:\\repo', isRepo: true, ...project }));
  if (input.startsWith('/ui/pending?')) return Promise.resolve(pending === 'error' ? json({}, 500) : json({ count: pending }));
  return Promise.resolve(json({ title: 'not found' }, 404));
}

async function boot(): Promise<Store> {
  vi.resetModules();
  const noop = () => undefined;
  vi.stubGlobal('localStorage', {
    getItem: (k: string) => storage[k] ?? null, setItem: (k: string, v: string) => { storage[k] = v; }, removeItem: noop,
  });
  vi.stubGlobal('document', { hidden: false, getElementById: () => null, documentElement: { dataset: {} }, addEventListener: noop });
  vi.stubGlobal('location', { hash: '' });
  vi.stubGlobal('history', { replaceState: noop, pushState: noop });
  vi.stubGlobal('window', { addEventListener: noop, setTimeout, clearTimeout, focus: noop });
  vi.stubGlobal('fetch', fakeFetch);
  return import('./store');
}

/** Loads the job list while `id` runs, so the store knows it was not terminal. */
async function startRunning(s: Store, id: string, extra: any[] = []) {
  listing = [job(id), ...extra];
  details[id] = job(id);
  await s.refreshJobs();
  await s.refreshJob(id);
}

const posts = () => calls.filter((c) => c.method === 'POST' && c.url === '/jobs');
/** The body of the nth POST /jobs without `origin` and the key, which every request carries and other tests check. */
const sent = (n: number) => { const { origin: _, idempotencyKey: _key, ...body } = posts()[n].body; return body; };
const queued = (text: string, over: Record<string, unknown> = {}) => ({ text, mode: 'auto' as const, ...over });

beforeEach(() => {
  calls = []; listing = []; details = {}; project = {}; pending = 0; storage = {};
  onPost = (b) => job('n' + (posts().length), { prompt: b.prompt, continuesFrom: b.continuesFrom ?? null });
});
afterEach(() => { vi.unstubAllGlobals(); });

describe('the version shown', () => {
  it('receives the next message, and a search opens the version of the answer found', async () => {
    const s = await boot();
    listing = [done('a1'), done('a2', { continuesFrom: 'a1' }), done('a3', { continuesFrom: 'a1' })];
    onPost = () => done('a4', { continuesFrom: 'a2' });
    await s.refreshJobs();
    expect(s.threadLeaf('a1')?.id).toBe('a3');

    await s.openJobSession('a2', ['termo']);
    expect(s.threadLeaf('a1')?.id).toBe('a2');
    expect(s.revealed.value).toEqual({ k: 'a1', id: 'a2', words: ['termo'] });

    listing = [...listing, done('a4', { continuesFrom: 'a2' })];
    await s.sendPrompt('a1', 'e agora', 'read');
    expect(calls.find((c) => c.method === 'POST' && c.url === '/jobs')!.body.continuesFrom).toBe('a2');
    expect(s.shownThread('a1')!.jobs.map((j) => j.id)).toEqual(['a1', 'a2', 'a4']);

    // Branching: the message goes to the request picked, whatever came after it.
    s.setThreadPoint('a1', { id: 'a1', cut: true });
    await s.sendPrompt('a1', 'outro rumo', 'read');
    expect(calls.filter((c) => c.method === 'POST' && c.url === '/jobs').at(-1)!.body.continuesFrom).toBe('a1');
  });
});

describe('restoreLayout', () => {
  it('keeps the project of the address on screen when there is no session to restore', async () => {
    const s = await boot();
    s.workspaceHubId.value = 'w1';
    await s.restoreLayout();
    expect(s.workspaceHubId.value).toBe('w1');
  });
});

describe('syncJobBase', () => {
  it('reports a base with nothing new as up to date, also twice in a row', async () => {
    const s = await boot();
    details['1'] = done('1', { lastEventId: 5 });
    onSync = () => {
      const { lastEventId } = details['1'];
      details['1'] = done('1', { lastEventId: lastEventId + 2, lastSync: { baseRef: 'HEAD', repaired: false, verified: false, reason: 'already_up_to_date' } });
    };
    await s.refreshJob('1');
    vi.useFakeTimers();
    try {
      for (let i = 0; i < 2; i++) {
        const sync = s.syncJobBase('1');
        await vi.advanceTimersByTimeAsync(700);
        const res = await Promise.race([sync, 'still waiting']);
        expect(res).toMatchObject({ status: 'already_up_to_date' });
      }
    } finally { vi.useRealTimers(); }
  });
});

describe('newSession', () => {
  it('gives a workspace draft no folder of another project and reads its default mode', async () => {
    const s = await boot();
    s.activeProject.value = 'C:\\other';
    (await import('./workspaces')).workspaces.value = [{ workspace: { id: 'w1', defaultMode: 'chat' }, activeThreads: 0, contextItemCount: 0 } as any];
    s.newSession(null, { workspaceId: 'w1' });
    const draft = Object.values(s.drafts.value).at(-1)!;
    expect(draft.projectPath).toBeNull();
    expect(draft.defaultMode).toBe('chat');
    s.newSession(null);
    expect(Object.values(s.drafts.value).at(-1)!.projectPath).toBe('C:\\other');
  });
});

describe('queue', () => {
  it('flushes after the detail arrives when the list shows the end first', async () => {
    const s = await boot();
    await startRunning(s, '1');
    s.queuePrompt('1', queued('next'));
    listing = [done('1')];
    // The list says terminal while the detail we hold is still running.
    s.jobs.value = [];
    await s.refreshJobs();
    await vi.waitFor(() => expect(posts()).toHaveLength(0));
    expect(s.queuedPrompts.value['1']).toHaveLength(1);
    details['1'] = done('1');
    await s.refreshJobs();
    await vi.waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0].body).toMatchObject({ prompt: 'next', continuesFrom: '1' });
  });

  it('sends one message at a time, in order', async () => {
    const s = await boot();
    await startRunning(s, '1');
    s.queuePrompt('1', queued('first'));
    s.queuePrompt('1', queued('second'));
    details['1'] = done('1');
    listing = [done('1')];
    onPost = (b) => { listing = [done('1'), job('2', { continuesFrom: '1', prompt: b.prompt })]; return listing[1]; };
    await s.refreshJobs();
    await vi.waitFor(() => expect(posts()).toHaveLength(1));
    await vi.waitFor(() => expect(s.autoSending.value['1']).toBeUndefined());
    expect(posts()[0].body.prompt).toBe('first');
    expect(s.queuedPrompts.value['1'].map((q) => q.text)).toEqual(['second']);
    // The first one ends: the second goes, continuing from it.
    details['2'] = done('2', { continuesFrom: '1' });
    listing = [done('1'), done('2', { continuesFrom: '1' })];
    onPost = (b) => { listing = [...listing, job('3', { continuesFrom: '2', prompt: b.prompt })]; return listing[2]; };
    await s.refreshJobs();
    await s.refreshJob('2');
    await vi.waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1].body).toMatchObject({ prompt: 'second', continuesFrom: '2' });
    expect(s.queuedPrompts.value['1']).toBeUndefined();
  });

  it('sends the next message when the one just sent ends before the send finishes', async () => {
    const s = await boot();
    await startRunning(s, '1');
    s.queuePrompt('1', queued('first'));
    s.queuePrompt('1', queued('second'));
    details['1'] = done('1');
    listing = [done('1')];
    onPost = (b) => {
      const first = b.prompt === 'first';
      listing = [...listing, first ? done('2', { continuesFrom: '1' }) : job('3', { continuesFrom: '2' })];
      return first ? job('2', { continuesFrom: '1' }) : listing.at(-1);
    };
    details['2'] = done('2', { continuesFrom: '1' });
    await s.refreshJobs();
    await vi.waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1].body).toMatchObject({ prompt: 'second', continuesFrom: '2' });
  });

  it('migrates the old single-message format into a list', async () => {
    storage['capataz.queued'] = JSON.stringify({ a: { text: 'old', mode: 'auto' }, b: [{ text: 'x', mode: 'auto' }, { text: 'y', mode: 'auto' }] });
    const s = await boot();
    expect(s.queuedPrompts.value.a).toEqual([{ text: 'old', mode: 'auto' }]);
    expect(s.queuedPrompts.value.b).toHaveLength(2);
  });

  it('manages the list: append, remove one, clear', async () => {
    const s = await boot();
    s.queuePrompt('k', queued('a')); s.queuePrompt('k', queued('b')); s.queuePrompt('k', queued('c'));
    s.removeQueuedPrompt('k', 1);
    expect(s.queuedPrompts.value.k.map((q) => q.text)).toEqual(['a', 'c']);
    s.clearQueuedPrompts('k');
    expect(s.queuedPrompts.value.k).toBeUndefined();
  });

  it('returns the whole queue to the draft, after the text already there, when a send fails', async () => {
    const s = await boot();
    await startRunning(s, '1');
    s.setDraftText('1', 'typed');
    s.queuePrompt('1', queued('first'));
    s.queuePrompt('1', queued('second'));
    details['1'] = done('1');
    listing = [done('1')];
    onPost = () => { throw new Error('servidor recusou'); };
    await s.refreshJobs();
    await vi.waitFor(() => expect(s.getDraftText('1')).toBe('typed\n\nfirst\n\nsecond'));
    expect(s.queuedPrompts.value['1']).toBeUndefined();
    expect(s.paneErrors.value['1']).toBe('servidor recusou');
    expect(s.autoSending.value['1']).toBeUndefined();
  });

  it('returns every message to the draft when the previous request did not conclude', async () => {
    const s = await boot();
    await startRunning(s, '1');
    s.queuePrompt('1', queued('first'));
    s.queuePrompt('1', queued('second'));
    details['1'] = job('1', { status: 'failed', isTerminal: true, question: false });
    listing = [details['1']];
    await s.refreshJobs();
    await vi.waitFor(() => expect(s.getDraftText('1')).toBe('first\n\nsecond'));
    expect(posts()).toHaveLength(0);
    expect(s.queuedPrompts.value['1']).toBeUndefined();
  });
});

describe('draft', () => {
  it('is cleared after the send only when it did not change meanwhile', async () => {
    const s = await boot();
    s.setDraftText('draft:x', 'hello');
    s.drafts.value = { 'draft:x': { projectPath: 'C:\\repo' } };
    await s.sendPrompt('draft:x', 'hello');
    expect(s.getDraftText('n1')).toBe('');

    s.setDraftText('draft:y', 'one');
    s.drafts.value = { ...s.drafts.value, 'draft:y': { projectPath: 'C:\\repo' } };
    onPost = (b) => { s.setDraftText('draft:y', 'typed meanwhile'); return job('n9', { prompt: b.prompt }); };
    await s.sendPrompt('draft:y', 'one');
    expect(s.getDraftText('n9')).toBe('typed meanwhile');
  });

  it('is kept when keepDraft is true', async () => {
    const s = await boot();
    s.setDraftText('draft:x', 'keep me');
    s.drafts.value = { 'draft:x': { projectPath: 'C:\\repo' } };
    await s.sendPrompt('draft:x', 'sent', 'auto', undefined, undefined, undefined, undefined, true);
    expect(s.getDraftText('n1')).toBe('keep me');
  });
});

describe('continuation', () => {
  it('continues a failed or cancelled request and sends the current test and build commands', async () => {
    const s = await boot();
    project = { testCommand: 'npm test', buildCommand: 'npm run build' };
    for (const status of ['failed', 'cancelled'] as const) {
      const failed = job('1', { status, isTerminal: true, question: false });
      expect(s.canContinue(failed)).toBe(true);
      s.jobs.value = [failed];
      s.extra.value = {};
      await s.sendPrompt('1', 'fix it');
      const body = posts().at(-1)!.body;
      expect(body).toMatchObject({ continuesFrom: '1', testCommand: 'npm test', buildCommand: 'npm run build' });
      expect(body.repoPath).toBeUndefined();
    }
  });

  it('does not send the commands in read mode', async () => {
    const s = await boot();
    project = { testCommand: 'npm test' };
    s.jobs.value = [job('1', { status: 'failed', isTerminal: true, question: false })];
    await s.sendPrompt('1', 'why?', 'read');
    expect(posts()[0].body.testCommand).toBeUndefined();
  });
});

describe('chat without repository', () => {
  it('sends chat and workspaceId without a folder', async () => {
    const s = await boot();
    s.newSession(null, { workspaceId: 'w1', defaultMode: 'chat' });
    const key = Object.keys(s.drafts.value).at(-1)!;
    await s.sendPrompt(key, 'oi');
    expect(posts()[0].body).toMatchObject({ prompt: 'oi', chat: true, workspaceId: 'w1' });
    expect(posts()[0].body.repoPath).toBeUndefined();
    expect(calls.some((c) => c.url.startsWith('/ui/project'))).toBe(false);
  });

  it('tells the server when the folder of the project was taken out of a new session', async () => {
    const s = await boot();
    s.newSession('C:\\repo', { workspaceId: 'w1' });
    const key = s.focused.value!;
    s.setSessionFolder(key, null);
    await s.sendPrompt(key, 'oi');
    expect(sent(0)).toEqual({ prompt: 'oi', chat: true, workspaceId: 'w1', detachRepo: true });
  });

  it('sends chat false for a workspace draft whose default mode is code', async () => {
    const s = await boot();
    s.newSession('C:\\repo', { workspaceId: 'w1', defaultMode: 'code' });
    const key = Object.keys(s.drafts.value).at(-1)!;
    await s.sendPrompt(key, 'faça');
    expect(posts()[0].body).toMatchObject({ chat: false, workspaceId: 'w1', repoPath: 'C:\\repo' });
  });
});

// What goes in POST /jobs: every choice on a first message, then each situation and option once (not their product).
describe('request body', () => {
  type Mode = 'auto' | 'read' | 'change';
  type Plan = 'auto' | 'plan-only' | 'plan' | 'direct';
  type Body = Record<string, unknown>;

  const read = { question: true };
  const only = { planOnly: true, skipPlan: false };
  const withPlan = { skipPlan: false };
  const direct = { skipPlan: true, escalateOnFailure: true };
  // mode, plan, what they add without a race, what they add when a race of 2 is asked for.
  const choices: [Mode, Plan, Body, Body][] = [
    ['auto', 'auto', {}, { race: 2 }],
    ['auto', 'plan-only', only, only],
    ['auto', 'plan', withPlan, withPlan],
    // "Sem plano" asks for execution, so it is never routed as a question.
    ['auto', 'direct', { question: false, ...direct }, { question: false, race: 2, ...direct }],
    ['read', 'auto', read, read],
    ['read', 'plan-only', read, read],
    ['read', 'plan', read, read],
    ['read', 'direct', read, read],
    ['change', 'auto', { question: false }, { question: false, race: 2 }],
    ['change', 'plan-only', { question: false, ...only }, { question: false, ...only }],
    ['change', 'plan', { question: false, ...withPlan }, { question: false, ...withPlan }],
    ['change', 'direct', { question: false, ...direct }, { question: false, race: 2, ...direct }],
  ];

  const commands = { testCommand: 'npm test', buildCommand: 'npm run build' };
  const situations = [
    { name: 'first message', previous: null, base: { repoPath: 'C:\\repo' }, commands: true },
    {
      name: 'continuation', previous: done('1', { question: false, integrationBranch: 'capataz/x' }),
      base: { continuesFrom: '1' }, commands: false,
    },
    { name: 'after a failure', previous: job('1', { status: 'failed', isTerminal: true, question: false }), base: { continuesFrom: '1' }, commands: true },
    { name: 'after a cancellation', previous: job('1', { status: 'cancelled', isTerminal: true, question: false }), base: { continuesFrom: '1' }, commands: true },
  ];

  type Case = [(typeof situations)[number], (typeof choices)[number], number, boolean];
  const cases: Case[] = [
    ...choices.flatMap((c) => [0, 2].map((race): Case => [situations[0], c, race, false])),
    ...situations.slice(1).map((s): Case => [s, choices[0], 0, false]),
    [situations[0], choices[0], 0, true],
    [situations[0], choices[4], 0, true],
  ];
  const rows = cases.map(([situation, [mode, plan, alone, raced], race, reproTest]) => ({
      title: `${situation.name}: ${mode} + ${plan}${race ? ' + race' : ''}${reproTest ? ' + repro test' : ''}`,
      situation, mode, plan, race, reproTest,
      expected: {
        prompt: 'go',
        ...situation.base,
        ...(situation.commands && mode !== 'read' ? commands : {}),
        ...(race ? raced : alone),
        ...(reproTest && mode !== 'read' ? { reproTest: true } : {}),
        // Whatever changes files asks to see what is not committed in the folder; the server decides if it applies.
        ...(mode !== 'read' ? { includeUncommitted: true } : {}),
      },
  }));

  it.each(rows)('$title', async ({ situation, mode, plan, race, reproTest, expected }) => {
    const s = await boot();
    project = { ...commands };
    let key = 'draft:t';
    if (situation.previous) {
      key = '1';
      s.jobs.value = [situation.previous];
    } else {
      s.drafts.value = { [key]: { projectPath: 'C:\\repo' } };
    }
    await s.sendPrompt(key, 'go', mode, plan, 'auto', false, { race, reproTest });
    expect(posts()).toHaveLength(1);
    expect(posts()[0].body.origin).toEqual({ channel: 'ui' });
    // A session with a folder always says it is not a chat.
    expect(sent(0)).toEqual({ ...expected, chat: false });
  });
});

// The single session: the folder decides between a chat and a code request (contract "Corpo da sessão única").
describe('single session body', () => {
  const delivered = (over: Record<string, unknown> = {}) => done('1', { question: false, integrationBranch: 'capataz/x', ...over });

  it('without a folder sends a chat, whatever the lock, and reads no project', async () => {
    const s = await boot();
    s.drafts.value = { 'draft:a': { projectPath: null, noFolder: true } };
    await s.sendPrompt('draft:a', 'oi');
    s.drafts.value = { ...s.drafts.value, 'draft:b': { projectPath: null, noFolder: true } };
    await s.sendPrompt('draft:b', 'só falar', 'read');
    expect(posts().map((_, n) => sent(n))).toEqual([{ prompt: 'oi', chat: true }, { prompt: 'só falar', chat: true }]);
    expect(calls.some((c) => c.url.startsWith('/ui/project'))).toBe(false);
  });

  it('without a folder ignores a plan saved by an old code session', async () => {
    storage['capataz.planChoice'] = 'direct';
    const s = await boot();
    s.drafts.value = { 'draft:a': { projectPath: null, noFolder: true } };
    await s.sendPrompt('draft:a', 'oi');
    expect(sent(0)).toEqual({ prompt: 'oi', chat: true });
  });

  it('without a folder refuses a mode that changes files, and keeps the text', async () => {
    const s = await boot();
    s.drafts.value = { 'draft:a': { projectPath: null, noFolder: true } };
    s.setDraftText('draft:a', 'mude');
    await expect(s.sendPrompt('draft:a', 'mude', 'change')).rejects.toThrow(s.NEEDS_FOLDER);
    s.setPaneTurn('draft:a', 'direct');
    await expect(s.sendPrompt('draft:a', 'mude')).rejects.toThrow(s.NEEDS_FOLDER);
    await expect(s.sendPrompt('draft:a', 'mude', 'auto', undefined, undefined, true)).rejects.toThrow(s.NEEDS_FOLDER);
    expect(posts()).toHaveLength(0);
    expect(s.getDraftText('draft:a')).toBe('mude');
  });

  it('with a folder and talk sends chat false and question true', async () => {
    const s = await boot();
    s.drafts.value = { 'draft:a': { projectPath: 'C:\\repo' } };
    await s.sendPrompt('draft:a', 'explique', 'read');
    expect(sent(0)).toEqual({ prompt: 'explique', chat: false, question: true, repoPath: 'C:\\repo' });
  });

  it('sends adoptFolder only after the user accepts a folder without git', async () => {
    const s = await boot();
    project = { isRepo: false };
    s.drafts.value = { 'draft:a': { projectPath: 'C:\\repo' } };
    await expect(s.sendPrompt('draft:a', 'faça')).rejects.toThrow();
    expect(posts()).toHaveLength(0);
    s.acceptFolder('C:\\repo');
    await s.sendPrompt('draft:a', 'faça');
    expect(posts()[0].body).toMatchObject({ repoPath: 'C:\\repo', adoptFolder: true });
  });

  it('keeps the accepted folder across a reload, and no other folder', async () => {
    (await boot()).acceptFolder('C:\\work\\notes\\');
    const s = await boot();
    expect(s.folderAccepted('c:/work/notes')).toBe(true);
    expect(['C:\\work', 'C:\\work\\notes\\sub', 'C:\\work\\notes2'].filter(s.folderAccepted)).toEqual([]);
  });

  it('changes the folder of a thread with the next message, and only then', async () => {
    const s = await boot();
    project = { path: 'C:\\other', testCommand: 'npm test' };
    s.jobs.value = [delivered({ merged: true })];
    s.setSessionFolder('1', 'C:\\other');
    expect(s.sessionFolder('1')).toBe('C:\\other');
    expect(s.pendingFolderChange('1')).toBe('C:\\other');
    await s.sendPrompt('1', 'agora aqui');
    expect(sent(0)).toEqual({ prompt: 'agora aqui', chat: false, continuesFrom: '1', repoPath: 'C:\\other', testCommand: 'npm test', includeUncommitted: true });
    expect(s.pendingFolderChange('1')).toBeUndefined();
  });

  it('picking the folder the thread already has is no change', async () => {
    const s = await boot();
    s.jobs.value = [delivered({ merged: true })];
    s.setSessionFolder('1', 'c:\\REPO');
    expect(s.pendingFolderChange('1')).toBeUndefined();
  });

  it('takes the folder out with detachRepo, as a chat', async () => {
    const s = await boot();
    s.jobs.value = [delivered({ discarded: false, merged: true })];
    s.setSessionFolder('1', null);
    expect(s.sessionFolder('1')).toBeNull();
    await s.sendPrompt('1', 'sem pasta agora');
    expect(sent(0)).toEqual({ prompt: 'sem pasta agora', chat: true, continuesFrom: '1', detachRepo: true });
  });

  it('keeps the folder change and the text when the server refuses it', async () => {
    const s = await boot();
    s.jobs.value = [delivered({ merged: true })];
    s.setSessionFolder('1', null);
    s.setDraftText('1', 'texto');
    onPost = () => { throw new Error('Esta sessão tem uma entrega que ainda não foi integrada.'); };
    await expect(s.sendPrompt('1', 'texto')).rejects.toThrow('entrega');
    expect(s.pendingFolderChange('1')).toBeNull();
    expect(s.getDraftText('1')).toBe('texto');
  });

  it('locks the folder while a delivery is not merged nor discarded', async () => {
    const s = await boot();
    s.jobs.value = [delivered()];
    expect(s.folderLock('1')).toBe(s.FOLDER_LOCKED);
    // A question after the delivery still carries it.
    s.jobs.value = [delivered(), job('2', { status: 'completed', isTerminal: true, question: true, continuesFrom: '1' })];
    expect(s.folderLock('2')).toBe(s.FOLDER_LOCKED);
    s.jobs.value = [delivered({ merged: true }), job('2', { status: 'completed', isTerminal: true, question: true, continuesFrom: '1' })];
    expect(s.folderLock('2')).toBeNull();
    s.jobs.value = [done('1', { question: true })];
    expect(s.folderLock('1')).toBeNull();
  });

  it('opens an old conversation and a draft of a chat project with the lock on', async () => {
    const s = await boot();
    s.jobs.value = [done('1', { chat: true, question: true })];
    expect(s.getPaneMode('1')).toBe('read');
    s.drafts.value = { 'draft:c': { projectPath: 'C:\\repo', defaultMode: 'chat' }, 'draft:d': { projectPath: 'C:\\repo' } };
    expect(s.getPaneMode('draft:c')).toBe('read');
    expect(s.getPaneMode('draft:d')).toBe('auto');
    // Released by hand, it stays released.
    s.setPaneTurn('1', 'auto');
    expect(s.getPaneMode('1')).toBe('auto');
  });

  it('continues an old conversation with a folder as talk, and one without a folder as a chat', async () => {
    const s = await boot();
    s.jobs.value = [done('1', { chat: true, question: true })];
    await s.sendPrompt('1', 'e isso?', s.getPaneMode('1'));
    expect(sent(0)).toEqual({ prompt: 'e isso?', chat: false, question: true, continuesFrom: '1' });
    s.jobs.value = [done('2', { chat: true, question: true, repoPath: '' })];
    await s.sendPrompt('2', 'e aquilo?', s.getPaneMode('2'));
    expect(sent(1)).toEqual({ prompt: 'e aquilo?', chat: true, continuesFrom: '2' });
  });
});

describe('newSession in a single session', () => {
  it('takes the folder and the project of the session in focus', async () => {
    const s = await boot();
    s.jobs.value = [done('1', { question: true, repoPath: 'C:\\loja', workspaceId: 'w1' })];
    s.openSession('1');
    s.newSession();
    const draft = Object.values(s.drafts.value).at(-1)!;
    expect(draft).toMatchObject({ projectPath: 'C:\\loja', workspaceId: 'w1' });
    expect(draft.noFolder).toBeUndefined();
  });

  it('a session without a folder gives one without a folder', async () => {
    const s = await boot();
    s.activeProject.value = 'C:\\other';
    s.newSession(null, { noFolder: true });
    const first = Object.keys(s.drafts.value).at(-1)!;
    expect(s.sessionFolder(first)).toBeNull();
    s.newSession();
    const second = Object.keys(s.drafts.value).at(-1)!;
    expect(second).not.toBe(first);
    expect(s.drafts.value[second]).toMatchObject({ projectPath: null, noFolder: true });
  });

  it('without a session in focus uses the active project as before', async () => {
    const s = await boot();
    s.activeProject.value = 'C:\\other';
    s.newSession();
    expect(Object.values(s.drafts.value).at(-1)!.projectPath).toBe('C:\\other');
  });
});

describe('pending changes and pane errors', () => {
  it('checkPending returns the count and 0 on any error', async () => {
    const s = await boot();
    pending = 3;
    expect(await s.checkPending('C:\\repo')).toBe(3);
    pending = 'error';
    expect(await s.checkPending('C:\\repo')).toBe(0);
  });

  it('setPaneError sets and removes', async () => {
    const s = await boot();
    s.setPaneError('k', 'falhou');
    expect(s.paneErrors.value.k).toBe('falhou');
    s.setPaneError('k', '');
    expect(s.paneErrors.value.k).toBeUndefined();
  });
});

describe('attachments', () => {
  const file = (name: string, text: string) => ({ name, size: text.length, text: () => Promise.resolve(text) });
  const big = (n: number) => 'a'.repeat(n);

  it('joins them to the prompt and drops them once accepted', async () => {
    const s = await boot();
    s.drafts.value = { 'draft:a': { projectPath: null, noFolder: true } };
    expect(await s.addAttachments('draft:a', [file('a.csv', 'x;y')])).toEqual([]);
    await s.sendPrompt('draft:a', 'veja', 'auto', undefined, undefined, undefined, undefined, false, s.getAttachments('draft:a'));
    expect(posts()[0].body.prompt).toBe('veja\n\nAnexo: a.csv\n\n```csv\nx;y\n```');
    expect(s.draftAttachments.value).toEqual({});
  });

  it('refuses a file of another type or one that would pass the sum limit', async () => {
    const s = await boot();
    const refused = await s.addAttachments('k', [file('foto.png', 'x'), file('a.txt', big(30_000)), file('b.txt', big(20_000))]);
    expect(refused).toHaveLength(2);
    expect(s.getAttachments('k').map((a) => a.name)).toEqual(['a.txt']);
  });

  it('does not send past the limit and keeps the text and the files', async () => {
    const s = await boot();
    s.drafts.value = { 'draft:a': { projectPath: null, noFolder: true } };
    s.setDraftText('draft:a', 'veja');
    s.setAttachments('draft:a', [{ name: 'a.txt', text: big(30_000) }, { name: 'b.txt', text: big(20_000) }]);
    await expect(s.sendPrompt('draft:a', 'veja', 'auto', undefined, undefined, undefined, undefined, false, s.getAttachments('draft:a')))
      .rejects.toThrow('limite');
    expect(posts()).toHaveLength(0);
    expect(s.getDraftText('draft:a')).toBe('veja');
    expect(s.getAttachments('draft:a')).toHaveLength(2);
  });

  it('sends the files of a queued message, leaving the ones of the draft', async () => {
    const s = await boot();
    await startRunning(s, '1');
    s.queuePrompt('1', queued('next', { attachments: [{ name: 'a.md', text: 'oi' }] }));
    s.setAttachments('1', [{ name: 'b.md', text: 'depois' }]);
    details['1'] = done('1');
    listing = [done('1')];
    await s.refreshJobs();
    await vi.waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0].body.prompt).toBe('next\n\nAnexo: a.md\n\n```md\noi\n```');
    await vi.waitFor(() => expect(s.autoSending.value['1']).toBeUndefined());
    expect(s.getAttachments('1').map((a) => a.name)).toEqual(['b.md']);
  });

  it('returns the files to the draft with the text when the queued send fails', async () => {
    const s = await boot();
    await startRunning(s, '1');
    s.queuePrompt('1', queued('next', { attachments: [{ name: 'a.md', text: 'oi' }] }));
    details['1'] = done('1');
    listing = [done('1')];
    onPost = () => { throw new Error('servidor recusou'); };
    await s.refreshJobs();
    await vi.waitFor(() => expect(s.getDraftText('1')).toBe('next'));
    expect(s.getAttachments('1')).toEqual([{ name: 'a.md', text: 'oi' }]);
  });
});

it('should process a pending commit job and warn on its status', async () => {
  const s = await boot();
  const saved = done('1', { partial: 'commit pendente', unverified: true, noChanges: false });
  listing = [saved];
  details['1'] = saved;
  await s.refreshJobs();
  await s.refreshJob('1');
  s.openSession('1');
  expect(s.jobData.value['1']?.j?.partial).toBe('commit pendente');
  const { statusOf, summaryOf } = await import('./derive');
  expect(statusOf(summaryOf(s.jobData.value['1']!.j!)).tone).toBe('warn');
});

it('should fail to send prompt for local paths and track fetch calls', async () => {
  const s = await boot();
  s.newSession('C:\\repo');
  const key = Object.keys(s.drafts.value).at(-1)!;
  await expect(s.sendPrompt(key, 'comit e push tudo que tá só no local', 'change')).rejects.toThrow();
  expect(posts()).toHaveLength(0);
  expect(calls.some(c => c.url === '/ui/local-git')).toBe(true);
});

describe('webSearch', () => {
  it('sends webSearch only in chat or question mode and never in code mode', async () => {
    const s = await boot();
    s.drafts.value = {
      'draft:chat1': { projectPath: null, noFolder: true },
      'draft:chat2': { projectPath: null, noFolder: true },
    };
    await s.sendPrompt('draft:chat1', 'pesquise isso', 'auto', undefined, undefined, undefined, { webSearch: true });
    await s.sendPrompt('draft:chat2', 'sem busca', 'auto', undefined, undefined, undefined, { webSearch: false });
    expect(sent(0)).toEqual({ prompt: 'pesquise isso', chat: true, webSearch: true });
    expect(sent(1)).toEqual({ prompt: 'sem busca', chat: true });

    s.drafts.value = { ...s.drafts.value, 'draft:q': { projectPath: 'C:\\repo' } };
    await s.sendPrompt('draft:q', 'explique', 'read', undefined, undefined, undefined, { webSearch: true });
    expect(sent(2)).toEqual({ prompt: 'explique', chat: false, question: true, repoPath: 'C:\\repo', webSearch: true });

    const codeCases: Array<[mode: 'auto' | 'change' | 'read', plan: 'auto' | 'direct' | 'plan' | 'plan-only', profile?: string]> = [
      ['change', 'auto'],
      ['auto', 'auto'],
      ['auto', 'direct'],
      ['auto', 'plan'],
      ['auto', 'plan-only'],
      ['read', 'auto', 'team-a'],
    ];
    for (let i = 0; i < codeCases.length; i++) {
      const [mode, plan, profile] = codeCases[i];
      const key = `draft:code${i}`;
      s.drafts.value = { ...s.drafts.value, [key]: { projectPath: 'C:\\repo' } };
      await s.sendPrompt(key, 'altere o código', mode, plan, 'auto', false, { webSearch: true, ...(profile ? { profile } : {}) });
      expect(posts().at(-1)!.body.webSearch).toBeUndefined();
    }
    expect(posts()).toHaveLength(3 + codeCases.length);
  });

  it('turns off webSearch automatically when switching to a code-change mode', async () => {
    const s = await boot();
    s.drafts.value = { 'draft:w': { projectPath: 'C:\\repo' } };
    s.setPaneTurn('draft:w', 'talk');
    s.setPaneOptions('draft:w', { webSearch: true });
    expect(s.getPaneOptions('draft:w').webSearch).toBe(true);

    s.setPaneTurn('draft:w', 'change');
    expect(s.getPaneOptions('draft:w').webSearch).toBe(false);

    s.setPaneTurn('draft:w', 'talk');
    s.setPaneOptions('draft:w', { webSearch: true });
    s.setPaneTurn('draft:w', 'plan');
    expect(s.getPaneOptions('draft:w').webSearch).toBe(false);

    s.setPaneTurn('draft:w', 'talk');
    s.setPaneOptions('draft:w', { webSearch: true });
    s.setPaneMode('draft:w', 'change');
    expect(s.getPaneOptions('draft:w').webSearch).toBe(false);
  });
});

describe('a send whose answer is lost', () => {
  const offline = () => { throw new TypeError('Failed to fetch'); };
  const keys = () => posts().map((c) => c.body.idempotencyKey);

  /** The first `lost` requests reach the server, but their answers do not come back. */
  async function bootLosing(lost: number) {
    const s = await boot();
    vi.stubGlobal('fetch', (input: string, init?: RequestInit) => {
      const answer = fakeFetch(input, init);
      return init?.method === 'POST' && input === '/jobs' && posts().length <= lost ? answer.then(offline) : answer;
    });
    vi.useFakeTimers();
    return s;
  }
  afterEach(() => { vi.useRealTimers(); });

  it('is asked again with the same key', async () => {
    const s = await bootLosing(1);
    const sending = s.sendPrompt('d1', 'hello');
    await vi.advanceTimersByTimeAsync(10000);
    await sending;
    expect(keys()).toHaveLength(2);
    expect(keys()[0]).toMatch(/^[0-9a-f]{32}$/);
    expect(new Set(keys()).size).toBe(1);
  });

  it('keeps the text and the key for the next try; another message gets another key', async () => {
    const s = await bootLosing(3);
    s.setDraftText('d1', 'hello');
    const failing = expect(s.sendPrompt('d1', 'hello')).rejects.toThrow(/Failed|resposta/);
    await vi.advanceTimersByTimeAsync(10000);
    await failing;
    expect(s.getDraftText('d1')).toBe('hello');
    await s.sendPrompt('d1', 'hello');
    await s.sendPrompt('d2', 'hello');
    expect(keys()).toHaveLength(5);
    expect(new Set(keys().slice(0, 4)).size).toBe(1);
    expect(keys()[4]).not.toBe(keys()[0]);
  });
});
