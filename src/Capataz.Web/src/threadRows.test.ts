import { describe, expect, it } from 'vitest';
import { FINALS } from './test/fixtures';
import { needsYou, threadRows } from './threadRows';
import type { JobEvent, JobState, RouteResolution } from './types';

const rowsOf = (key: string) => threadRows(FINALS[key].job, FINALS[key].events);
const row = (key: string, id: string) => rowsOf(key).find((r) => r.id === id);
const no = { merged: false, discarded: false };

const DELIVERED = ['plan', 'subtask:T1', 'subtask:T2', 'integration', 'tests'];
// Per final: the rows in order, the rows that start open, and whether the next move is the user's.
const EXPECTED: Record<string, [ids: string[], open: string[], you: boolean]> = {
  planned: [['plan'], ['plan'], true],
  running: [['plan', 'subtask:T1'], [], false],
  running3: [['plan', 'subtask:T1', 'subtask:T2', 'subtask:T3'], [], false],
  approved: [DELIVERED, [], true],
  unverified: [['plan', 'subtask:T1', 'subtask:T2', 'integration', 'unverified'], [], true],
  partial: [[...DELIVERED, 'partial'], [], true],
  stepLimited: [[...DELIVERED, 'stepLimit'], [], true],
  failedTests: [DELIVERED, ['tests'], true],
  failedPlan: [['plan'], ['plan'], true],
  interrupted: [['plan', 'subtask:T1', 'subtask:T2', 'failure'], ['failure'], true],
  needsHuman: [['plan', 'subtask:T1'], ['subtask:T1'], true],
  outOfCredit: [['plan', 'subtask:T1'], ['subtask:T1'], true],
  cancelled: [['plan', 'cancelled'], [], false],
  escalated: [['plan', 'subtask:T1', 'tests', 'escalated'], [], false],
  conflict: [['plan', 'subtask:T1', 'subtask:T2', 'integration'], ['integration'], true],
  merged: [[...DELIVERED, 'merged'], [], false],
  discarded: [[...DELIVERED, 'discarded'], [], false],
  question: [['subtask:T1'], [], false],
  doneOutside: [['plan', 'subtask:T1', 'unverified'], [], false],
  noChanges: [['plan', 'subtask:T1', 'noChanges'], [], false],
  chat: [['subtask:T1'], [], false],
  raceWon: [['plan', 'race:R1', 'race:R2', 'integration', 'tests'], [], true],
  raceNoWinner: [['plan', 'race:R1', 'race:R2', 'race'], ['race'], true],
  repro: [[...DELIVERED, 'repro'], [], true],
  reviewFindings: [[...DELIVERED, 'review'], [], true],
  reviewSkipped: [[...DELIVERED, 'review'], [], true],
};

describe('threadRows: every final', () => {
  it('has a case for each fixture', () => {
    expect(Object.keys(EXPECTED).sort()).toEqual(Object.keys(FINALS).sort());
  });

  for (const [key, [ids, open, you]] of Object.entries(EXPECTED)) {
    it(key, () => {
      const rows = rowsOf(key);
      expect(rows.map((r) => r.id)).toEqual(ids);
      expect(rows.filter((r) => r.open).map((r) => r.id)).toEqual(open);
      expect(needsYou(FINALS[key].job, no)).toBe(you);
    });
  }
});

describe('threadRows: what the cards show', () => {
  it('checkout changed: one notice for the job, with the union of files', () => {
    const { job, events } = FINALS.approved;
    const changed = (id: number, files: string[]): JobEvent =>
      ({ ...events[0], id, type: 'checkout.changed', payload: { worker: 'codex', files, total: files.length } });
    const rows = threadRows(job, [...events, changed(9001, ['a', 'b', 'c', 'd']), changed(9002, ['d', 'e', 'f', 'g'])])
      .filter((r) => r.id === 'checkoutChanged');
    expect(rows).toHaveLength(1);
    expect(rows[0]).toMatchObject({ kind: 'notice', tone: 'warn', detail: 'a, b, c, d, e e mais 2' });
    expect(rows[0].title).toContain('durante a execução de');
  });

  it('plan: count and lead', () => {
    expect(row('approved', 'plan')).toMatchObject({ kind: 'plan', tone: 'ok', title: 'Planejou 2 subtarefas', worker: 'claude', detail: 'opus' });
    expect(row('escalated', 'plan')).toMatchObject({ title: 'Sem plano', detail: 'execução direta pelo executor' });
    expect(row('failedPlan', 'plan')).toMatchObject({ tone: 'bad', detail: 'o lead não produziu um plano válido' });
  });

  it('subtask: worker, files, time, tokens', () => {
    expect(row('approved', 'subtask:T1')).toMatchObject({
      tone: 'ok', worker: 'codex', subtaskId: 'T1', title: 'T1 Calcular o frete por faixa de CEP', meta: '1 arquivo · 1m24s · 20 mil tokens',
    });
    expect(row('running3', 'subtask:T2')).toMatchObject({ tone: 'run', worker: 'opencode', detail: 'verificando' });
  });

  it('integration and tests', () => {
    expect(row('approved', 'integration')?.detail).toBe('2 branches unidas · sem conflito');
    expect(row('conflict', 'integration')?.detail).toBe('2 branches · conflito · src/produto.ts · conflito ao integrar as subtarefas');
    expect(row('approved', 'tests')).toMatchObject({ tone: 'ok', title: 'Testes passaram', detail: 'npm test' });
    expect(row('failedTests', 'tests')?.detail).toBe('npm test · os testes falharam depois de 2 reparos');
  });

  it('failure reason on the row that decided', () => {
    expect(row('needsHuman', 'subtask:T1')?.detail).toBe('falhou · falta a chave do gateway no ambiente');
    expect(row('interrupted', 'failure')).toMatchObject({ tone: 'warn', detail: 'interrupted: o servidor parou · 1 de 2 subtarefas será mantida' });
  });

  it('race: one row per contestant', () => {
    expect(row('raceWon', 'race:R1')).toMatchObject({ tone: 'ok', worker: 'codex', title: 'Codex venceu a corrida', detail: 'passou · escolhido · único concorrente com os testes passando' });
    expect(row('raceWon', 'race:R2')).toMatchObject({ tone: 'bad', worker: 'opencode', title: 'OpenCode: não compilou', detail: 'erro de tipo em busca.ts' });
    expect(row('raceNoWinner', 'race')).toMatchObject({ tone: 'bad', detail: 'nenhum concorrente passou nos testes' });
  });

  it('race still running', () => {
    const { job } = FINALS.running;
    const events: JobEvent[] = [{ id: 1, type: 'race.started', at: job.createdAt, subtaskId: null, payload: { contestants: [{ worker: 'codex' }, { worker: 'opencode' }] } }];
    const rows = threadRows({ ...job, plan: null, skipPlan: true, subtasks: [], raceSize: 2 }, events).filter((r) => r.kind === 'race');
    expect(rows.map((r) => [r.worker, r.tone])).toEqual([['codex', 'run'], ['opencode', 'run']]);
  });

  it('repro and review', () => {
    expect(row('repro', 'repro')).toMatchObject({ tone: 'ok', title: 'Erro reproduzido', detail: 'o teste falha antes da correção · src/cupom.test.ts' });
    expect(row('reviewFindings', 'review')).toMatchObject({ tone: 'warn', worker: 'gemini', title: 'Revisão achou 2 achados', meta: '41s' });
    expect(row('reviewSkipped', 'review')).toMatchObject({ tone: 'muted', detail: 'o revisor está sem cota' });
  });

  it('video duration and test strength', () => {
    const { job, events } = FINALS.approved;
    const rowOf = (extra: Partial<JobState>, id: string) => threadRows({ ...job, ...extra }, events).find((r) => r.id === id);
    const contract = { durationSeconds: 42, scenes: 4, commit: 'a1b2c3d4', requestedSeconds: 30 };
    expect(rowOf({ contract }, 'contract')).toMatchObject({ tone: 'warn', title: 'vídeo com 42 s, pedido 30 s' });
    expect(rowOf({ contract: { ...contract, requestedSeconds: null } }, 'contract')).toBeUndefined();

    const survivors = ['src/frete.ts:12: > -> >=', 'src/frete.ts:20: + -> -'];
    const strength = (outcome: string) =>
      rowOf({ testStrength: { outcome, tried: 5, caught: 3, survivors, message: '' } }, 'testStrength');
    expect(strength('weak')).toMatchObject({
      tone: 'warn', title: 'Testes fracos: pegaram 3 de 5 quebras de propósito', detail: survivors.join(' · '),
    });
    expect(strength('strong')).toMatchObject({ tone: 'ok' });
    expect(strength('skipped')).toBeUndefined();
    expect(strength('error')).toBeUndefined();
  });

  it('notices', () => {
    expect(row('merged', 'merged')?.title).toBe('Merge feito na sua branch · a1b2c3d4.');
    const { job, events } = FINALS.merged;
    const kept = 'Merged b into main. What was there was kept as out/a.anterior.md.';
    const manual = events.map((e) => (e.type === 'job.merged' ? { ...e, payload: { ...e.payload, message: kept } } : e));
    expect(threadRows(job, manual).find((r) => r.id === 'merged')?.title).toContain('foi mantido como out/a.anterior.md.');
    const automatic = { ...job, merged: true, autoMerge: { status: 'merged', branch: 'b', message: kept } };
    expect(threadRows(automatic, events.filter((e) => e.type !== 'job.merged')).find((r) => r.id === 'merged')?.title)
      .toContain('foi mantido como out/a.anterior.md.');
    expect(row('partial', 'partial')?.detail).toBe('Falta: a tradução para espanhol.');
    expect(row('unverified', 'unverified')?.detail).toBe('Nada foi testado: este projeto não tem comando de teste.');
    expect(row('cancelled', 'cancelled')?.detail).toBe('cancelado por você');
  });

  it('text that was not verified says what the review said', () => {
    const { job, events } = FINALS.unverified;
    const detail = (textReview: JobState['textReview']) =>
      threadRows({ ...job, kind: 'general', testCommand: 'npm test', textReview }, events).find((r) => r.id === 'unverified')?.detail;
    const review = { approved: false, summary: 'Falta a tabela.', findings: [], provider: 'gemini', durationMs: 1 };
    expect(detail(null)).toBe('O texto não foi verificado: ninguém o revisou.');
    expect(detail({ review, unverified: true, commit: 'c1' })).toBe('O texto não foi verificado: a revisão achou problemas nele. Falta a tabela.');
    expect(detail({ review: { ...review, approved: true, summary: '' }, unverified: true, commit: 'c1' })).toContain('a revisão o aprovou, mas');
    const verified = { ...job, kind: 'general', unverified: false, textReview: { review, unverified: false, commit: 'c1', cut: ['out/a.md'] } };
    expect(threadRows(verified, events).find((r) => r.id === 'textCut')?.title).toContain('só uma parte, pelo tamanho, de: out/a.md');
    const visual = threadRows({ ...job, kind: 'document', testCommand: null }, events).find((r) => r.id === 'unverified')?.detail;
    expect(visual).toContain('O visual não foi verificado');
    expect(detail({ review: { ...review, approved: true }, unverified: true, commit: 'c1', partial: true })).toContain('não leu tudo');
  });

  it('a voice the request speaks of and nobody made is a notice', () => {
    const { job, events } = FINALS.approved;
    expect(threadRows({ ...job, voiceNotMade: true }, events).find((r) => r.id === 'voiceNotMade')?.title).toContain('nenhuma voz foi gerada');
    expect(threadRows(job, events).some((r) => r.id === 'voiceNotMade')).toBe(false);
  });

  it('behind, cut context and auto merge that did not happen', () => {
    const { job, events } = FINALS.approved;
    const rows = threadRows({
      ...job, contextCut: true, behind: { upstream: 'origin/main', remoteCommit: '1a2b3c4d5e' },
      autoMerge: { message: 'os testes não rodaram' } as JobState['autoMerge'],
    }, events);
    expect(rows.slice(0, 2).map((r) => r.id)).toEqual(['behind', 'contextCut']);
    expect(rows[0].title).toContain('origin/main (1a2b3c4d)');
    expect(rows.at(-1)).toMatchObject({ id: 'autoMerge', detail: 'os testes não rodaram' });
  });
});

describe('threadRows: swaps and repairs', () => {
  const { job } = FINALS.approved;
  const ev = (id: number, type: string, payload: Record<string, unknown> = {}, subtaskId: string | null = null): JobEvent =>
    ({ id, type, at: job.createdAt, subtaskId, payload });
  const route: RouteResolution = {
    role: 'worker', plannedWorker: 'dsh', plannedModel: 'chat', worker: 'claude', model: 'sonnet', reason: 'worker_fallback', diverged: true,
  };

  it('a change of worker sits between the subtasks, where it happened', () => {
    const rows = threadRows(job, [
      ev(1, 'plan.created'),
      ev(2, 'worker.started', { worker: 'codex' }, 'T1'),
      ev(3, 'worker.started', { worker: 'dsh' }, 'T2'),
      ev(4, 'task.completed', {}, 'T1'),
      ev(5, 'worker.started', { worker: 'claude' }, 'T2'),
      ev(6, 'task.completed', {}, 'T2'),
    ]);
    expect(rows.slice(0, 4).map((r) => r.id)).toEqual(['plan', 'subtask:T1', 'swap:5', 'subtask:T2']);
    expect(rows[2]).toMatchObject({ kind: 'swap', worker: 'claude', title: 'DeepSeek passou T2 para Claude', subtaskId: 'T2' });
  });

  it('a swap known only from the routes goes right before its subtask', () => {
    const rows = threadRows({ ...job, routes: [{ target: 'subtask:T2', route }] }, [
      ev(1, 'plan.created'), ev(2, 'task.completed', {}, 'T1'), ev(3, 'task.completed', {}, 'T2'),
    ]);
    expect(rows.slice(0, 5).map((r) => r.id)).toEqual(['decision', 'plan', 'subtask:T1', 'swap:subtask:T2', 'subtask:T2']);
    expect(rows[0].detail).toBe('Pipeline · troca/failover');
    expect(rows[3].detail).toBe('o anterior falhou · sonnet');
    expect(rows[4].detail).toBe('sonnet · troca de executor após falha · Planejado: DeepSeek · chat');
  });

  it('the line of a change says who ran out, who goes on and the error', () => {
    const rows = threadRows(job, [
      ev(1, 'plan.created'),
      ev(2, 'worker.started', { worker: 'codex' }, 'T2'),
      ev(3, 'task.failed', { reason: 'usage limit reached', category: 'quota' }, 'T2'),
      ev(4, 'subtask.scheduled', { subtaskId: 'T2', worker: 'claude', continuesFrom: 'codex' }),
      ev(5, 'worker.started', { worker: 'claude' }, 'T2'),
    ]);
    expect(rows.find((r) => r.id === 'swap:5')).toMatchObject({
      title: 'Codex sem cota: Claude continua o trabalho', detail: 'usage limit reached',
    });
  });

  it('repair and escalation appear at their events and feed the subtask note', () => {
    const rows = threadRows(job, [
      ev(1, 'plan.created'),
      ev(2, 'task.completed', {}, 'T1'),
      ev(3, 'repair.started', { target: 'subtask:T2', worker: 'codex' }),
      ev(4, 'repair.finished', { target: 'subtask:T2', succeeded: false }),
      ev(5, 'escalation.started', { target: 'subtask:T2', worker: 'claude' }),
      ev(6, 'task.completed', {}, 'T2'),
    ]);
    expect(rows.slice(0, 5).map((r) => r.id)).toEqual(['plan', 'subtask:T1', 'repair:3', 'escalation:5', 'subtask:T2']);
    expect(rows[2]).toMatchObject({ tone: 'bad', title: 'Reparo de T2', detail: 'não resolveu', worker: 'codex' });
    expect(rows[3]).toMatchObject({ kind: 'swap', title: 'T2 escalonado para Claude' });
    expect(rows[4].detail).toBe('1 reparo · último com Codex · escalonado para Claude');
  });

  it('a repair that changed nothing shows what the worker said', () => {
    const rows = threadRows(job, [
      ev(1, 'repair.started', { target: 'job', worker: 'codex' }),
      ev(2, 'repair.finished', { target: 'job', succeeded: false, reason: 'no changes', said: 'the test is already broken' }),
    ]);
    expect(rows.find((r) => r.id === 'repair:1')?.detail).toBe('não resolveu: the test is already broken');
  });

  it('a failed test run followed by a repair keeps its own row', () => {
    const rows = threadRows(job, [
      ev(1, 'plan.created'), ev(2, 'integration.merged'),
      ev(3, 'job.verify.started'), ev(4, 'job.verify.finished', { passed: false }),
      ev(5, 'repair.started', { target: 'job', worker: 'codex' }), ev(6, 'repair.finished', { target: 'job', succeeded: true }),
      ev(7, 'job.verify.started'), ev(8, 'job.verify.finished', { passed: true }),
    ]);
    const tail = rows.filter((r) => r.kind === 'tests' || r.id.startsWith('repair'));
    expect(tail.map((r) => [r.id, r.tone])).toEqual([['tests:4', 'bad'], ['repair:5', 'ok'], ['tests', 'ok']]);
  });
});

describe('needsYou', () => {
  it('stops asking once merged or discarded', () => {
    expect(needsYou(FINALS.approved.job, { merged: true, discarded: false })).toBe(false);
    expect(needsYou(FINALS.approved.job, { merged: false, discarded: true })).toBe(false);
    expect(needsYou(FINALS.partial.job, { merged: true, discarded: false })).toBe(false);
  });
});

it('has no plan row for a job that did not start', () => {
  const { job } = FINALS.failedPlan;
  const ids = (change: Partial<JobState>) => threadRows({ ...job, ...change }, []).map((r) => r.id);
  expect(ids({})).toContain('plan');
  expect(ids({ failureKind: 'wait_failed' })).not.toContain('plan');
  expect(ids({ status: 'preparing', isTerminal: false, deferred: true })).not.toContain('plan');
});

it('says a paused job is paused, in the plan row and in its notice', () => {
  const { job, events } = FINALS.cancelled;
  const rows = threadRows({ ...job, plan: null, paused: true }, events);
  expect(rows.map((r) => r.title)).toEqual(['Plano pausado', 'Pausado']);
});
