import { describe, expect, it } from 'vitest';
import { agentRows, speaks, swapText } from './agents';
import { dur, whenAhead } from './fmt';
import type { JobEvent, JobRoute, JobState, SubtaskState, ToolCall } from './types';

const iso = (sec: number) => new Date(Date.UTC(2026, 0, 1, 0, 0, sec)).toISOString();
const at = (sec: number) => Date.UTC(2026, 0, 1, 0, 0, sec);

let evId = 0;
const ev = (type: string, sec: number, payload: Record<string, any> = {}, subtaskId: string | null = null): JobEvent =>
  ({ id: ++evId, type, at: iso(sec), subtaskId, payload });

const sub = (id: string, worker: string, status: SubtaskState['status'], dependsOn: string[] = []): SubtaskState =>
  ({ id, title: `Task ${id}`, worker, status, dependsOn, files: [] });

const route = (target: string, worker: string, over: Partial<JobRoute['route']> = {}): JobRoute =>
  ({ target, route: { role: 'subtask', plannedWorker: worker, worker, reason: 'plan', ...over } });

const call = (subtaskId: string, sec: number, target: string, state: ToolCall['state']): ToolCall => ({
  id: `${subtaskId}:${sec}`, seq: sec, taskId: subtaskId, subtaskId, source: 'worker', kind: 'read', tool: 'Read', target, state, at: iso(sec),
});

function baseJob(overrides: Partial<JobState> = {}): JobState {
  return {
    id: 'j1',
    status: 'running',
    repoPath: '/repo',
    prompt: 'test',
    estimatedCostUsd: 0,
    durationMs: 0,
    createdAt: iso(0),
    isTerminal: false,
    planAttempts: [],
    subtasks: [],
    tokens: { inputTokens: 0, outputTokens: 0, totalTokens: 0 },
    costByRole: { lead: 0, workers: 0, escalation: 0, repair: 0 },
    completedSubtasks: [],
    lastTestOutput: [],
    lastEventId: 0,
    plan: { subtasks: [] },
    ...overrides,
  };
}

describe('agentRows', () => {
  it('lists the lead, the subtasks and the critic in the order of the flow', () => {
    const job = baseJob({
      review: true,
      subtasks: [sub('T1', 'codex', 'succeeded'), sub('T2', 'dsh', 'running'), sub('T3', 'gemini', 'pending', ['T1'])],
      routes: [route('lead', 'claude', { model: 'opus' }), route('subtask:T1', 'codex'), route('subtask:T2', 'dsh', { model: 'v4', effort: 'high' })],
    });
    const events = [
      ev('plan.requested', 1, { lead: 'claude' }), ev('plan.created', 5),
      ev('worker.started', 6, { worker: 'codex' }, 'T1'), ev('worker.started', 7, { worker: 'dsh' }, 'T2'),
      ev('worker.finished', 16, {}, 'T1'),
    ];
    const calls = { T2: [call('T2', 8, 'src/A.cs', 'ok'), call('T2', 9, 'src/B.cs', 'running')] };
    const rows = agentRows(job, events, calls, at(20));

    expect(rows.map((r) => [r.id, r.role, r.provider, r.model, r.state, r.startedAt, r.durationMs])).toEqual([
      ['lead', 'lead', 'claude', 'opus', 'done', iso(1), 4000],
      ['T1', 'worker', 'codex', null, 'done', iso(6), 10000],
      ['T2', 'worker', 'dsh', 'v4 · high', 'running', iso(7), 13000],
      ['T3', 'worker', 'gemini', null, 'waiting', null, null],
      ['critic', 'critic', null, null, 'waiting', null, null],
    ]);
    expect(rows.map((r) => r.dependsOn)).toEqual([[], ['lead'], ['lead'], ['T1'], ['T2', 'T3']]);
    expect(rows.map((r) => r.action)).toEqual(['', '', 'Lendo src/B.cs', '', '']);
    expect(rows.filter(speaks).map((r) => r.id)).toEqual(['T2']);
  });

  it('shows a subtask moved by quota as swapped, with where it came from and went to', () => {
    const job = baseJob({
      subtasks: [sub('T1', 'gemini', 'running')],
      routes: [route('subtask:T1', 'gemini', { plannedWorker: 'codex', plannedModel: 'gpt-5.3-codex', reason: 'quota_swap' })],
    });
    const row = agentRows(job, [ev('worker.started', 3, { worker: 'gemini' }, 'T1')], {}, at(4)).find((r) => r.id === 'T1')!;

    expect(row).toMatchObject({ provider: 'gemini', state: 'swapped', active: true });
    expect(row.swap).toEqual({
      from: { provider: 'codex', model: 'gpt-5.3-codex' }, to: { provider: 'gemini', model: null }, reason: 'quota_swap',
    });
    expect(swapText(row.swap!)).toBe('Codex trocado por Gemini: troca por cota');
  });

  it('shows a lead without quota as waiting, with when it comes back and why', () => {
    const until = iso(3600);
    const job = baseJob({ plan: undefined, waiting: { lead: 'claude', reason: 'usage limit reached', until } });
    const [lead] = agentRows(job, [ev('plan.requested', 1, { lead: 'claude' })], {}, at(5));

    expect(lead).toMatchObject({
      id: 'lead', provider: 'claude', state: 'waiting', active: false,
      action: `espera a cota de Claude, renova ${whenAhead(until)}`, detail: 'usage limit reached',
    });
    expect(speaks(lead)).toBe(true);
  });

  it('tells the lead that took the plan over, with its model and why', () => {
    const job = baseJob({ routes: [route('lead', 'gemini'), route('lead', 'gemini')] });
    const events = [
      ev('plan.requested', 1, { lead: 'gemini', model: 'gemini-4' }),
      ev('plan.requested', 2, { lead: 'agy-gemini', model: 'gemini-4-medium', previousError: 'gemini free quota blocked' }),
    ];
    const [lead] = agentRows(job, events, {}, at(9));
    expect([lead.provider, lead.model, swapText(lead.swap!)])
      .toEqual(['agy-gemini', 'gemini-4-medium', 'Gemini trocado por agy-gemini: sem cota']);
  });

  it('does not show a review cut by failing tests as done', () => {
    const cut = { review: true, reviewSkipped: 'cancelled', reviewResult: { approved: true, summary: '', findings: [], provider: 'gemini', durationMs: 7 } };
    const events = [ev('critic.started', 1, { provider: 'gemini' }), ev('critic.finished', 2)];
    const stateOf = (over: Partial<JobState>) => agentRows(baseJob({ ...cut, ...over }), events, {}, at(9)).find((r) => r.role === 'critic')!.state;
    expect([stateOf({}), stateOf({ isTerminal: true, status: 'failed' })]).toEqual(['waiting', 'skipped']);
  });

  it('shows a subtask out of quota as waiting, and forgets the wait once the request has ended', () => {
    const until = iso(3600);
    const subtasks = [{ ...sub('T1', 'codex', 'queued'), waiting: { worker: 'codex', reason: 'usage limit reached', until } }];
    const events = [ev('worker.started', 2, { worker: 'codex' }, 'T1')];
    const row = agentRows(baseJob({ subtasks }), events, {}, at(5)).find((r) => r.id === 'T1')!;

    expect(row).toMatchObject({
      provider: 'codex', state: 'waiting', active: false,
      action: `espera a cota de Codex, renova ${whenAhead(until)}`, detail: 'usage limit reached',
    });
    expect(speaks(row)).toBe(true);
    const ended = agentRows(baseJob({ subtasks, status: 'failed', isTerminal: true }), events, {}, at(5)).find((r) => r.id === 'T1')!;
    expect(ended).toMatchObject({ state: 'skipped', action: '', detail: '' });
  });

  it('says that the new worker carries on the work of the one before', () => {
    const job = baseJob({
      subtasks: [{ ...sub('T1', 'gemini', 'running'), continuesFrom: 'codex' }],
      routes: [route('subtask:T1', 'gemini', { plannedWorker: 'codex', reason: 'worker_fallback' })],
    });
    const row = agentRows(job, [ev('worker.started', 3, { worker: 'gemini' }, 'T1')], {}, at(4)).find((r) => r.id === 'T1')!;

    expect(swapText(row.swap!)).toBe('Codex trocado por Gemini, que continua o trabalho do anterior: o anterior falhou');
  });

  it('says for how long a running subtask has written nothing', () => {
    const job = baseJob({ subtasks: [{ ...sub('T1', 'codex', 'running'), silentSince: iso(10) }] });
    const row = agentRows(job, [ev('worker.started', 2, { worker: 'codex' }, 'T1')], {}, at(130)).find((r) => r.id === 'T1')!;

    expect(row).toMatchObject({ state: 'running', action: `sem saída há ${dur(120_000)}` });
  });

  it('shows only the author of a question while it runs, and nothing once it has ended', () => {
    const question = { question: true, plan: undefined, routes: [route('answer', 'codex')] };
    const events = [ev('worker.started', 2, { worker: 'codex', model: 'gpt-5.3-codex' }, 'answer')];
    const calls = { answer: [call('answer', 3, 'src/A.cs', 'running')] };
    const rows = agentRows(baseJob(question), events, calls, at(5));

    expect(rows).toHaveLength(1);
    expect(rows[0]).toMatchObject({
      id: 'answer', provider: 'codex', model: 'gpt-5.3-codex', state: 'running', active: true, action: 'Lendo src/A.cs',
    });
    expect(agentRows(baseJob({ ...question, status: 'completed', isTerminal: true }), events, calls, at(5))).toEqual([]);
  });

  it('has only the lead and the worker when there is one subtask and nothing to check', () => {
    const job = baseJob({ subtasks: [sub('T1', 'codex', 'queued')], routes: [route('lead', 'claude')] });
    expect(agentRows(job, [], {}, at(1)).map((r) => r.id)).toEqual(['lead', 'T1']);
  });

  it('lists the explorers, running and done, before a plan that waits for them', () => {
    const start = (subtaskId: string, sec: number, focusKey: string) =>
      ev('scout.started', sec, { subtaskId, worker: 'gemini', focus: 'what to look for', focusKey });
    const events = [
      start('explorer', 1, 'change'), start('explorer-2', 2, 'usage'),
      ev('scout.finished', 6, { subtaskId: 'explorer', worker: 'gemini', ok: true, files: 3, costUsd: 0, durationMs: 5000 }),
    ];
    const rows = agentRows(baseJob({ plan: undefined }), events, {}, at(10));

    expect(rows.map((r) => [r.id, r.role, r.state, r.focus, r.startedAt, r.durationMs, r.action])).toEqual([
      ['lead', 'lead', 'waiting', undefined, null, null, 'espera os exploradores'],
      ['explorer', 'scout', 'done', 'change', iso(1), 5000, ''],
      ['explorer-2', 'scout', 'running', 'usage', iso(2), 8000, 'lendo o repositório'],
    ]);
    expect(rows[1].title).toBe('Achar os arquivos a mudar');
    expect(rows.map((r) => r.dependsOn)).toEqual([['explorer', 'explorer-2'], [], []]);
  });

  it('marks an explorer cut by time as skipped, and ignores the scout of a subtask and one that never ran', () => {
    const run = (subtaskId: string, worker: string, reason: string) =>
      ({ subtaskId, worker, ok: false, files: 0, costUsd: 0, durationMs: 4000, reason });
    const runs = [
      run('explorer', 'gemini', 'cancelled'), run('explorer-2', 'codex', 'unknown error'),
      run('explorer-3', '', 'no worker'), run('T1', 'codex', 'cancelled'),
    ];
    const events = runs.map((r) => ev('scout.finished', 9, r, r.subtaskId === 'T1' ? 'T1' : null));
    const scoutsOf = (rows: ReturnType<typeof agentRows>) =>
      rows.filter((r) => r.role === 'scout').map((r) => [r.id, r.state, r.startedAt]);

    expect(scoutsOf(agentRows(baseJob(), events, {}, at(10))))
      .toEqual([['explorer', 'skipped', iso(5)], ['explorer-2', 'failed', iso(5)]]);
    // Without the events, the finished runs the job keeps stand for them.
    expect(scoutsOf(agentRows(baseJob({ scouts: runs }), [], {}, at(10))))
      .toEqual([['explorer', 'skipped', null], ['explorer-2', 'failed', null]]);
  });

  it('hangs a part added while the job ran from the one that asked for it', () => {
    const job = baseJob({
      subtasks: [sub('T1', 'codex', 'succeeded'), { ...sub('T2', 'codex', 'running'), addedBy: 'missing_task', addedFor: 'T1' }],
      routes: [route('lead', 'claude')],
    });
    const rows = agentRows(job, [], {}, at(1));
    const part = rows.find((r) => r.id === 'T2')!;

    expect(part).toMatchObject({ addedFor: 'T1', dependsOn: ['T1'] });
    expect(rows.find((r) => r.id === 'T1')!.dependsOn).toEqual(['lead']);
  });
});
