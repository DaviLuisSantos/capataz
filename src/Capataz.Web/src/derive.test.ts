import { canContinue } from './derive';
// What the interface says about a request in each of its endings.
import { describe, expect, it } from 'vitest';
import { attentionOf, browserProblems, describeEvent, endsPause, pipeline, reasonShort, statusOf, summaryOf } from './derive';
import type { StatusInfo, Step, StepState } from './derive';
import { dur, whenAhead } from './fmt';
import { FINALS } from './test/fixtures';
import type { AttentionKind, JobSummary } from './types';

const step = (label: string, state: StepState): Step => ({ label, state });
const plan = (state: StepState) => step('plano', state);
const direct = step('sem plano', 'skip');
const subs = (count: string, state: StepState) => step(count ? `subtarefas ${count}` : 'subtarefas', state);
const integ = (state: StepState) => step('integração', state);
const check = (state: StepState) => step('verificação', state);
const delivered = [plan('done'), subs('2/2', 'done'), integ('done'), check('done')];

const cases: Record<string, { attention: AttentionKind; status: StatusInfo; steps: Step[] }> = {
  planned: {
    attention: 'needs_attention', status: { text: 'plano pronto', tone: 'info' },
    steps: [plan('done'), subs('0/2', 'wait'), integ('wait'), check('wait')],
  },
  running: {
    attention: 'running', status: { text: 'rodando', tone: 'run' },
    steps: [plan('done'), subs('0/1', 'run'), integ('wait'), check('wait')],
  },
  running3: {
    attention: 'running', status: { text: 'rodando', tone: 'run' },
    steps: [plan('done'), subs('0/3', 'run'), integ('wait'), check('wait')],
  },
  approved: { attention: 'ready_merge', status: { text: 'aprovado', tone: 'ok' }, steps: delivered },
  unverified: {
    attention: 'ready_merge', status: { text: 'sem verificação', tone: 'warn' },
    steps: [plan('done'), subs('2/2', 'done'), integ('done'), check('skip')],
  },
  partial: { attention: 'needs_attention', status: { text: 'entregue parcialmente', tone: 'warn' }, steps: delivered },
  stepLimited: { attention: 'needs_attention', status: { text: 'entregue com aviso', tone: 'warn' }, steps: delivered },
  failedTests: {
    attention: 'needs_attention', status: { text: 'falhou · os testes falharam depois de 2 reparos', tone: 'bad' },
    steps: [plan('done'), subs('2/2', 'done'), integ('done'), check('bad')],
  },
  failedPlan: {
    attention: 'needs_attention', status: { text: 'falhou · o lead não produziu um plano válido', tone: 'bad' },
    steps: [plan('bad'), subs('', 'wait'), integ('wait'), check('wait')],
  },
  interrupted: {
    attention: 'needs_attention', status: { text: 'interrompido', tone: 'warn' },
    steps: [plan('done'), subs('1/2', 'bad'), integ('wait'), check('wait')],
  },
  needsHuman: {
    attention: 'needs_attention', status: { text: 'falhou · sua vez', tone: 'bad' },
    steps: [plan('done'), subs('0/1', 'bad'), integ('wait'), check('wait')],
  },
  outOfCredit: {
    attention: 'needs_attention', status: { text: 'falhou · sem saldo', tone: 'bad' },
    steps: [plan('done'), subs('0/1', 'bad'), integ('wait'), check('wait')],
  },
  cancelled: {
    attention: 'idle', status: { text: 'cancelado', tone: 'muted' },
    steps: [plan('bad'), subs('', 'wait'), integ('wait'), check('wait')],
  },
  escalated: {
    attention: 'idle', status: { text: 'replanejado', tone: 'info' },
    steps: [direct, subs('0/1', 'bad'), integ('wait'), check('bad')],
  },
  conflict: {
    attention: 'needs_attention', status: { text: 'falhou · conflito ao integrar as subtarefas', tone: 'bad' },
    steps: [plan('done'), subs('2/2', 'done'), integ('bad'), check('wait')],
  },
  merged: { attention: 'idle', status: { text: 'aprovado', tone: 'ok' }, steps: delivered },
  discarded: { attention: 'idle', status: { text: 'aprovado', tone: 'ok' }, steps: delivered },
  question: { attention: 'idle', status: { text: 'respondido', tone: 'ok' }, steps: [step('resposta', 'done')] },
  doneOutside: {
    attention: 'idle', status: { text: 'sem verificação', tone: 'warn' },
    steps: [direct, subs('1/1', 'done'), step('resposta', 'done')],
  },
  noChanges: {
    attention: 'idle', status: { text: 'respondido', tone: 'ok' },
    steps: [direct, subs('1/1', 'done'), step('resposta', 'done')],
  },
  chat: { attention: 'idle', status: { text: 'respondido', tone: 'ok' }, steps: [step('resposta', 'done')] },
  raceWon: {
    attention: 'ready_merge', status: { text: 'aprovado', tone: 'ok' },
    steps: [direct, subs('1/2', 'bad'), integ('done'), check('done')],
  },
  raceNoWinner: {
    attention: 'needs_attention', status: { text: 'falhou · nenhum concorrente passou nos testes', tone: 'bad' },
    steps: [direct, subs('0/2', 'bad'), integ('wait'), check('wait')],
  },
  repro: { attention: 'ready_merge', status: { text: 'aprovado', tone: 'ok' }, steps: delivered },
  reviewFindings: {
    attention: 'ready_merge', status: { text: 'aprovado', tone: 'ok' },
    steps: [...delivered, step('revisão', 'bad')],
  },
  reviewSkipped: {
    attention: 'ready_merge', status: { text: 'aprovado', tone: 'ok' },
    steps: [...delivered, step('revisão ignorada', 'skip')],
  },
};

describe('FINALS', () => {
  it('has a case for every fixture and a fixture for every case', () => {
    expect(Object.keys(FINALS).sort()).toEqual(Object.keys(cases).sort());
  });

  it('gives each fixture its own job id', () => {
    const ids = Object.values(FINALS).map((f) => f.job.id);
    expect(new Set(ids).size).toBe(ids.length);
  });
});

describe.each(Object.entries(cases))('%s', (key, expected) => {
  const { job, events } = FINALS[key];
  const summary = summaryOf(job);

  it('attentionOf', () => {
    expect(attentionOf(summary, (id) => id === job.id && !!job.merged, (id) => id === job.id && !!job.discarded)).toBe(expected.attention);
  });

  it('statusOf', () => {
    expect(statusOf(summary)).toEqual(expected.status);
  });

  it('pipeline', () => {
    expect(pipeline(job, events)).toEqual(expected.steps);
  });
});

describe('an MCP action that waits for the user', () => {
  it('needs attention while the job runs', () => {
    const waiting = { ...summaryOf(FINALS.running.job), waitingApproval: true };
    expect(attentionOf(waiting, () => false, () => false)).toBe('needs_attention');
    expect(summaryOf({ ...FINALS.running.job, waitingApproval: true }).waitingApproval).toBe(true);
  });

  it('asks for nothing while a job waits for idle quota, nor when a run of a comparison ends', () => {
    const at = (over: Partial<JobSummary>) => attentionOf({ id: 'a', isTerminal: true, status: 'failed', ...over } as JobSummary, () => false, () => false);
    expect(at({ isTerminal: false, status: 'preparing', deferred: true })).toBe('idle');
    expect(at({ paired: true })).toBe('idle');
    expect(at({})).toBe('needs_attention');
  });
});

describe('a question of a worker', () => {
  it('is the turn of the user while the job runs', () => {
    const summary = summaryOf({ ...FINALS.running.job, waitingInput: true });
    expect(attentionOf(summary, () => false, () => false)).toBe('needs_attention');
  });
});

describe('describeEvent: silent worker', () => {
  it('says for how long, and when the worker comes back', () => {
    const line = (type: string, payload: Record<string, unknown>) =>
      describeEvent({ id: 1, type, at: '2026-12-20T12:01:30Z', subtaskId: 'T1', payload });
    expect(line('worker.silent', { since: '2026-12-20T12:00:00Z' }))
      .toMatchObject({ tone: 'warn', text: `T1 executor sem saída há ${dur(90_000)}` });
    expect(line('worker.resumed', {})?.text).toBe('T1 o executor voltou a responder');
  });
});

describe('summaryOf', () => {
  it('keeps chat and workspaceId', () => {
    expect(summaryOf(FINALS.chat.job)).toMatchObject({ chat: true, workspaceId: 'fx-workspace' });
  });

  it('leaves both unset on a request that has neither', () => {
    const summary = summaryOf(FINALS.approved.job);
    expect(summary.chat).toBeUndefined();
    expect(summary.workspaceId).toBeUndefined();
  });
});

describe('canContinue', () => {
  it.each([
    [{ status: 'failed', failureKind: 'needs_human' }, true],
    [{ status: 'failed' }, true],
    [{ status: 'cancelled' }, true],
    [{ status: 'failed', failureKind: 'budget_exceeded' }, false],
    [{ status: 'failed', escalatedTo: 'abc' }, false],
    [{ status: 'completed' }, false],
    [{ status: 'completed', missing: ['b'] }, true],
    [{ status: 'completed', missing: ['b'], merged: true }, false],
  ])('%o -> %s', (job, expected) => {
    expect(canContinue(job)).toBe(expected);
  });
});

describe('describeEvent: memory', () => {
  const line = (type: string, payload: Record<string, unknown>) =>
    describeEvent({ id: 1, type, at: '2026-12-20T12:00:00Z', subtaskId: null, payload })?.text;

  it('writes a line for each memory event', () => {
    expect(line('memory.injected', { items: [{}, {}] })).toBe('2 memórias incluídas');
    expect(line('sessions.injected', { jobIds: ['a', 'b'] })).toBe('viu 2 jobs de outras sessões do projeto');
    expect(line('data.sent', { provider: 'claude', model: 'claude-opus-5-6' })).toContain('(claude-opus-5-6)');
    expect(line('memory.feedback', { votes: [{ useful: true }, { useful: false }] })).toBe('avaliação da memória: 1 úteis, 1 erradas');
    expect(line('memory.consolidated', { added: 2, rejected: ['x'] })).toBe('memória consolidada: 2 novas, 1 recusadas');
  });
});

it('writes a line for a plan waiting for quota', () => {
  const until = '2026-12-20T15:00:00Z';
  const line = describeEvent({
    id: 1, type: 'plan.waiting', at: '2026-12-20T12:00:00Z', subtaskId: null,
    payload: { lead: 'claude', reason: 'usage limit reached', until },
  });
  expect(line).toMatchObject({ tone: 'warn', text: `esperando a cota de Claude, renova ${whenAhead(until)}: usage limit reached` });
});

it('writes a line for a subtask waiting for quota', () => {
  const until = '2026-12-20T15:00:00Z';
  const line = describeEvent({
    id: 1, type: 'subtask.waiting', at: '2026-12-20T12:00:00Z', subtaskId: null,
    payload: { subtaskId: 'T1', worker: 'codex', reason: 'usage limit reached', until },
  });
  expect(line).toMatchObject({ tone: 'warn', text: `T1 esperando a cota de Codex, renova ${whenAhead(until)}: usage limit reached` });
});

it('translates a reason of the server before cutting it', () => {
  const reason = 'narration cannot be made: this machine is missing the Python packages kokoro-onnx and soundfile. '
    + 'Run: pip install kokoro-onnx soundfile (or point HYPERFRAMES_PYTHON at a venv python that has them)';
  expect(reasonShort('narration_voice_missing', reason)).toContain('a narração não pode ser feita');
});

describe('pause and pull request', () => {
  it('shows a paused job as paused, not cancelled', () => {
    const summary = summaryOf({ ...FINALS.cancelled.job, paused: true });
    expect(statusOf(summary)).toEqual({ text: 'pausado', tone: 'info' });
  });

  it('writes a line for the pause and the pull request', () => {
    const line = (type: string, payload: Record<string, unknown>) =>
      describeEvent({ id: 1, type, at: '2026-12-20T12:00:00Z', subtaskId: null, payload })?.text;
    expect(line('job.pause.requested', { source: 'ui' })).toBe('pausa pedida via ui');
    expect(line('job.pr', { number: 7, url: 'https://example.test/pr/7', action: 'opened' })).toBe('PR 7 aberto · https://example.test/pr/7');
    expect(line('job.pr.round', { number: 7, round: 1, cause: 'ci' })).toBe('PR 7: rodada 1 por falha do CI');
  });
});

it('shows what the browser check found though the check passed', () => {
  const check = { stage: 'browser', passed: true, exitCode: 0, timedOut: false, elapsedMs: 1, outputTail: [], findings: [] };
  const found = { ...check, findings: [{ severity: 'warning', rule: 'browser_console', message: '/: boom' }] };
  expect(browserProblems({ ...FINALS.approved.job, checks: [check] })).toBeUndefined();
  expect(browserProblems({ ...FINALS.approved.job, checks: [found] })).toBe(found);
});

it('writes the cancel of a pause as paused', () => {
  const at = '2026-12-20T12:00:00Z';
  const events = ['job.pause.requested', 'job.cancelled', 'job.resumed', 'job.cancelled']
    .map((type, i) => ({ id: i + 1, type, at, subtaskId: null, payload: {} }));
  expect([events[1], events[3]].map((e) => describeEvent(e, endsPause(events, e))?.text)).toEqual(['pausado', 'cancelado']);
});
