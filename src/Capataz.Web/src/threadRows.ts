// The rows of a request in the thread: what happened, in the order it happened. Pure: state and durable events in,
// rows out. What a row does not carry (file lists, findings, plan text, test output, live activity) stays in its detail.
import { integrationInfo, lastOf, mergeText, testInfo } from './derive';
import {
  clip, decisionLine, dur, modelEffortLabel, plural, providerModelLabel, routeFor, routeReasonLabel, routeSourceLabel, secs,
  stepLimited, tokensLabel, upstreamLabel, usd4, workerChain, workerShort,
} from './fmt';
import type { JobEvent, JobState, RouteResolution, SubtaskState, Tone } from './types';

export type RowKind = 'decision' | 'plan' | 'subtask' | 'swap' | 'integration' | 'tests' | 'review' | 'race' | 'repro' | 'notice';

export interface ThreadRow {
  id: string;
  kind: RowKind;
  tone: Tone;
  title: string;
  detail?: string;
  /** Raw worker id, for the provider icon and name; the model and effort go at the start of `detail`. */
  worker?: string;
  meta?: string;
  subtaskId?: string;
  open: boolean;
}

const SUB_STATE: Record<string, [string, Tone]> = {
  succeeded: ['aprovada', 'ok'], running: ['rodando', 'run'], verifying: ['verificando', 'run'], failed: ['falhou', 'bad'],
  skipped: ['ignorada', 'muted'], cancelled: ['cancelada', 'muted'], pending: ['aguardando', 'muted'], queued: ['na fila', 'muted'],
};

const RACE_STATUS: Record<string, [string, Tone]> = {
  passed: ['passou', 'ok'], failed_build: ['não compilou', 'bad'], failed_tests: ['testes falharam', 'bad'],
  no_changes: ['sem alterações', 'muted'], not_run: ['não rodou', 'muted'], race_no_winner: ['sem vencedor', 'bad'],
};

const REPRO: Record<string, [string, Tone]> = {
  reproduced: ['Erro reproduzido', 'ok'], not_reproduced: ['Erro não reproduzido', 'warn'],
  compile_error: ['Teste de reprodução não compilou', 'warn'], no_tests: ['Sem teste de reprodução', 'warn'],
  error: ['Erro no teste de reprodução', 'bad'],
};

const SWAP_REASONS = ['worker_fallback', 'budget_swap', 'quota_swap', 'cross_model_repair', 'escalation_model'];
const SUB_END = ['task.completed', 'task.failed', 'task.cancelled', 'subtask.skipped'];

const join = (...parts: (string | null | undefined | false)[]) => parts.filter(Boolean).join(' · ') || undefined;
const targetId = (e: JobEvent) => String(e.payload?.target || '').replace('subtask:', '');
const lastIndex = (events: JobEvent[], match: (e: JobEvent) => boolean) => {
  for (let i = events.length - 1; i >= 0; i--) if (match(events[i])) return i;
  return -1;
};

interface Placed {
  row: ThreadRow;
  /** Index of the event where the row happened; fractions place what has no event of its own. */
  pos: number;
}

/** How many repairs a subtask took and whether it was escalated, as the subtask card says it. */
function repairNote(events: JobEvent[], id: string): string | undefined {
  let n = 0, last = '', esc = '';
  for (const e of events) {
    if (targetId(e) !== id) continue;
    if (e.type === 'repair.started') { n++; last = String(e.payload.worker || ''); }
    if (e.type === 'escalation.started') esc = String(e.payload.worker || '');
  }
  return join(
    n > 0 && plural(n, 'reparo', 'reparos') + (last ? ` · último com ${workerShort(last)}` : ''),
    esc && `escalonado para ${workerShort(esc)}`,
  );
}

function subtaskRow(j: JobState, events: JobEvent[], s: SubtaskState): ThreadRow {
  const [label, tone] = SUB_STATE[s.status] ?? [s.status, 'muted' as Tone];
  const route = routeFor(j.routes, `subtask:${s.id}`);
  const tk = s.tokens ? s.tokens.totalTokens || s.tokens.inputTokens + s.tokens.outputTokens : 0;
  return {
    id: `subtask:${s.id}`, kind: 'subtask', tone, open: false, subtaskId: s.id,
    title: `${s.id} ${s.title}`,
    worker: route?.worker || s.worker,
    detail: join(
      modelEffortLabel(route?.model, route?.effort),
      s.status !== 'succeeded' && label,
      s.status !== 'succeeded' && s.reason,
      route?.diverged && (routeReasonLabel(route.reason) || 'troca'),
      route?.diverged && `Planejado: ${providerModelLabel(route.plannedWorker, route.plannedModel, route.plannedEffort)}`,
      repairNote(events, s.id),
    ),
    meta: join(
      s.files.length > 0 && plural(s.files.length, 'arquivo', 'arquivos'),
      s.durationMs != null && secs(s.durationMs),
      tk > 0 && tokensLabel(tk),
    ),
  };
}

function planRow(j: JobState, events: JobEvent[]): ThreadRow | null {
  if (j.question || j.chat) return null;
  const base = { id: 'plan', kind: 'plan' as const, open: j.status === 'planned' };
  if (j.skipPlan) return { ...base, tone: 'muted', title: 'Sem plano', detail: 'execução direta pelo worker' };
  if (j.plan) {
    const n = j.plan.subtasks?.length || j.subtasks.length;
    const att = j.planAttempts.slice(-1)[0];
    const lead = routeFor(j.routes, 'lead');
    return {
      ...base, tone: 'ok', title: `Planejou ${plural(n, 'subtarefa', 'subtarefas')}`,
      worker: att?.provider || lead?.worker || undefined,
      detail: join(modelEffortLabel(att?.model || lead?.model, lead?.effort), j.plan.atomic && 'atômico'),
      meta: j.costByRole.lead > 0 ? usd4(j.costByRole.lead) : undefined,
    };
  }
  if (j.status === 'failed') return { ...base, tone: 'bad', title: 'O plano falhou', detail: j.reason || undefined };
  if (j.status === 'cancelled') return { ...base, tone: 'muted', title: 'Plano cancelado' };
  if (j.isTerminal) return null;
  return {
    ...base, tone: 'run', title: 'Planejando',
    detail: events.some((e) => e.type === 'plan.rejected')
      ? 'plano rejeitado, tentando de novo'
      : 'o lead está lendo o repositório e montando as subtarefas',
  };
}

/** One row per contestant, plus the outcome row when nobody won. */
function raceRows(j: JobState, events: JobEvent[], fallbackPos: number): Placed[] {
  const at = lastIndex(events, (e) => e.type === 'race.finished' || e.type === 'race.started');
  const pos = at >= 0 ? at : fallbackPos;
  const out: Placed[] = [];
  const push = (row: ThreadRow) => out.push({ row, pos });
  const r = j.race;
  if (r) {
    for (const e of r.entries) {
      const won = !!r.winner && e.worker === r.winner;
      const [label, tone] = RACE_STATUS[e.status] ?? [e.status, 'muted' as Tone];
      const route = routeFor(j.routes, `subtask:${e.subtaskId}`);
      push({
        id: `race:${e.subtaskId}`, kind: 'race', open: false, subtaskId: e.subtaskId, worker: e.worker,
        tone: won ? 'ok' : tone,
        title: won ? `${workerShort(e.worker)} venceu a corrida` : `${workerShort(e.worker)}: ${label}`,
        detail: join(
          modelEffortLabel(route?.model, route?.effort),
          won && label,
          won && 'escolhido',
          won && r.reason,
          e.detail && clip(e.detail, 160),
        ),
      });
    }
    if (!r.winner) push({ id: 'race', kind: 'race', open: false, tone: 'bad', title: 'Corrida sem vencedor', detail: r.reason || undefined });
    return out;
  }
  const idle: Tone = j.isTerminal ? 'muted' : 'run';
  if (j.subtasks.length) {
    for (const s of j.subtasks) {
      const row = subtaskRow(j, events, s);
      push({ ...row, id: `race:${s.id}`, kind: 'race' });
    }
    return out;
  }
  const started = lastOf(events, ['race.started']);
  const contestants: { worker: string }[] = started?.payload.contestants ?? [];
  contestants.forEach((c, i) => push({
    id: `race:${i}`, kind: 'race', open: false, worker: c.worker, tone: idle,
    title: `${workerShort(c.worker)}: ${j.isTerminal ? 'interrompido' : 'correndo'}`,
  }));
  if (!contestants.length) push({
    id: 'race', kind: 'race', open: false, tone: idle, title: 'Corrida entre modelos',
    detail: j.raceSize ? `${j.raceSize} concorrentes` : undefined,
  });
  return out;
}

function swapRow(id: string, target: string, from: string, to: string, detail?: string, subtaskId?: string): ThreadRow {
  const what = subtaskId ?? (target === 'answer' ? 'a resposta' : target);
  return {
    id, kind: 'swap', tone: 'warn', open: false, subtaskId, worker: to, detail,
    title: from.toLowerCase() === to.toLowerCase() ? `Troca de modelo em ${what}` : `${workerShort(from)} passou ${what} para ${workerShort(to)}`,
  };
}

/** Executor changes and repairs, each where its event is; a swap known only from the routes goes right before its subtask. */
function swapAndRepairRows(j: JobState, events: JobEvent[], subPos: Map<string, number>, racers: Set<string>): Placed[] {
  const out: Placed[] = [];
  const explained = new Set<string>();
  const current = new Map<string, string>();
  events.forEach((e, i) => {
    if (e.type === 'repair.started') {
      const id = targetId(e);
      explained.add(id);
      const end = events.slice(i + 1).find((x) => x.type === 'repair.finished' && (x.payload.target == null || targetId(x) === id));
      const [tone, result]: [Tone, string] = end
        ? end.payload.succeeded ? ['ok', 'reparado'] : ['bad', 'não resolveu']
        : j.isTerminal ? ['muted', 'interrompido'] : ['run', 'em andamento'];
      out.push({
        pos: i,
        row: {
          id: `repair:${e.id}`, kind: 'notice', tone, open: false, title: id ? `Reparo de ${id}` : 'Reparo',
          worker: e.payload.worker || undefined, detail: result,
          subtaskId: j.subtasks.some((s) => s.id === id) ? id : undefined,
        },
      });
    } else if (e.type === 'escalation.started') {
      const id = targetId(e);
      explained.add(id);
      out.push({
        pos: i,
        row: {
          id: `escalation:${e.id}`, kind: 'swap', tone: 'warn', open: false,
          title: `${id || 'Pedido'} escalonado para ${workerShort(String(e.payload.worker || ''))}`,
          worker: e.payload.worker || undefined,
          subtaskId: j.subtasks.some((s) => s.id === id) ? id : undefined,
        },
      });
    } else if (e.type === 'worker.started' && e.subtaskId && e.payload.worker && !racers.has(e.subtaskId)) {
      const id = e.subtaskId, to = String(e.payload.worker), from = current.get(id);
      current.set(id, to);
      // A repair or an escalation already says why another worker came in.
      if (from && from.toLowerCase() !== to.toLowerCase() && !explained.has(id)) {
        const route = routeFor(j.routes, `subtask:${id}`);
        out.push({ pos: i, row: swapRow(`swap:${e.id}`, `subtask:${id}`, from, to, routeReasonLabel(route?.reason) || undefined, id) });
        explained.add(id);
      }
    }
  });
  const latest = new Map<string, RouteResolution>();
  for (const item of j.routes ?? []) if (item.target !== 'lead') latest.set(item.target, item.route);
  for (const [target, r] of latest) {
    const id = target.replace(/^repair:/, '').replace(/^subtask:/, '');
    if (explained.has(id) || racers.has(id)) continue;
    const changed = !!r.plannedWorker && r.plannedWorker.toLowerCase() !== r.worker.toLowerCase();
    if (!changed && !SWAP_REASONS.includes(r.reason)) continue;
    explained.add(id);
    const at = subPos.get(id);
    out.push({
      pos: at == null ? -0.5 : at - 0.0005,
      row: swapRow(`swap:${target}`, target, r.plannedWorker || r.worker, r.worker,
        join(routeReasonLabel(r.reason), modelEffortLabel(r.model, r.effort)), at == null ? undefined : id),
    });
  }
  return out;
}

function decisionRow(j: JobState): ThreadRow | null {
  if (!j.decision && !j.routes?.length && !j.advice) return null;
  const { workers, hadSwap } = workerChain(j);
  const swapped = hadSwap || (j.routes ?? []).some((r) => r.route.diverged || [...SWAP_REASONS, 'lead_fallback'].includes(r.route.reason));
  return {
    id: 'decision', kind: 'decision', tone: 'info', open: false,
    title: (j.decision ? decisionLine(j.decision, j.routes) : workers.map(workerShort).join(' → ')) || 'Decisão',
    worker: j.decision?.worker || workers[0],
    detail: join(j.decision ? routeSourceLabel(j.decision.source) : 'Pipeline', swapped && 'troca/failover'),
  };
}

export function threadRows(j: JobState, events: JobEvent[]): ThreadRow[] {
  const placed: Placed[] = [];
  const add = (row: ThreadRow | null, pos: number) => { if (row) placed.push({ row, pos }); };
  const notice = (id: string, tone: Tone, title: string, detail?: string | null): ThreadRow =>
    ({ id, kind: 'notice', tone, title, detail: detail || undefined, open: false });
  const END = events.length + 10;

  add(decisionRow(j), -2);
  if (j.behind) add(notice('behind', 'warn', `Quando este pedido foi criado, o repositório estava atrás de ${upstreamLabel(j.behind)}.`), -1);
  if (j.contextCut) add(notice('contextCut', 'warn', 'A conversa anterior era grande demais: o trecho mais antigo foi cortado.'), -1);

  const planAt = lastIndex(events, (e) => e.type.startsWith('plan.'));
  const planPos = planAt >= 0 ? planAt : 0;
  add(planRow(j, events), planPos);

  const isRace = !!j.race || !!j.raceSize;
  const raced = isRace ? raceRows(j, events, planPos + 0.1) : [];
  placed.push(...raced);
  const racers = new Set(raced.map((p) => p.row.subtaskId).filter((id): id is string => !!id));

  const subPos = new Map<string, number>();
  if (j.status !== 'planned') {
    j.subtasks.forEach((s, i) => {
      if (racers.has(s.id)) return;
      const mine = (e: JobEvent) => e.subtaskId === s.id;
      const going = ['pending', 'queued', 'running', 'verifying'].includes(s.status) && !j.isTerminal;
      let at = lastIndex(events, (e) => mine(e) && SUB_END.includes(e.type));
      if (at < 0) at = lastIndex(events, mine);
      const pos = going ? events.length + i * 0.001 : at >= 0 ? at : planPos + 0.1 + i * 0.001;
      subPos.set(s.id, pos);
      add(subtaskRow(j, events, s), pos);
    });
  }

  placed.push(...swapAndRepairRows(j, events, subPos, racers));

  if (j.repro) {
    const [title, tone] = REPRO[j.repro.outcome] ?? [j.repro.outcome, 'info' as Tone];
    const at = lastIndex(events, (e) => e.type === 'job.repro');
    add({
      id: 'repro', kind: 'repro', tone, title, open: false,
      detail: join(j.repro.message, j.repro.testFiles.join(', ')),
    }, at >= 0 ? at : planPos + 0.05);
  }

  if (!j.question && !j.noChanges && !j.chat && j.status !== 'planned') {
    let after = Math.max(planPos, ...subPos.values(), ...raced.map((p) => p.pos));
    const ig = integrationInfo(j, events);
    if (ig) {
      const at = lastIndex(events, (e) => ['integration.started', 'integration.merged', 'integration.conflict'].includes(e.type));
      const pos = at >= 0 ? at : after + 0.2;
      after = Math.max(after, pos);
      const conflict = ig.tone === 'bad' ? (lastOf(events, ['integration.conflict'])?.payload.conflictFiles ?? []).join(', ') : '';
      add({
        id: 'integration', kind: 'integration', tone: ig.tone, open: false,
        title: ig.tone === 'ok' ? 'Integrou as branches' : ig.tone === 'bad' ? 'Conflito na integração' : ig.tone === 'run' ? 'Integrando' : 'Integração interrompida',
        detail: join(ig.line, ig.text, conflict),
      }, pos);
    }
    const ts = testInfo(j, events);
    if (ts) {
      const at = lastIndex(events, (e) => e.type === 'job.verify.started' || e.type === 'job.verify.finished');
      // A run that failed and was followed by another one (usually after a repair) keeps its place.
      events.forEach((e, i) => {
        if (i < at && e.type === 'job.verify.finished' && !e.payload.passed)
          add({ id: `tests:${e.id}`, kind: 'tests', tone: 'bad', open: false, title: 'Testes falharam', detail: j.testCommand || undefined }, i);
      });
      add({
        id: 'tests', kind: 'tests', tone: ts.tone, open: false,
        title: ts.tone === 'ok' ? 'Testes passaram' : ts.tone === 'bad' ? 'Testes falharam' : ts.tone === 'run' ? 'Rodando os testes' : 'Testes interrompidos',
        detail: ts.line || undefined,
      }, at >= 0 ? at : after + 0.3);
    }
  }

  const criticAt = lastIndex(events, (e) => e.type === 'critic.started' || e.type === 'critic.finished');
  const criticPos = criticAt >= 0 ? criticAt : END - 5;
  if (j.reviewSkipped) {
    add({ id: 'review', kind: 'review', tone: 'muted', open: false, title: 'Revisão ignorada', detail: j.reviewSkipped }, criticPos);
  } else if (j.reviewResult) {
    const rv = j.reviewResult;
    add({
      id: 'review', kind: 'review', tone: rv.approved ? 'ok' : 'warn', open: false, worker: rv.provider,
      title: rv.approved ? 'Revisão aprovou' : `Revisão achou ${plural(rv.findings.length, 'achado', 'achados')}`,
      detail: rv.summary || undefined,
      meta: join(rv.approved && rv.findings.length > 0 && plural(rv.findings.length, 'achado', 'achados'), dur(rv.durationMs)),
    }, criticPos);
  } else if (!j.isTerminal && criticAt >= 0 && events[criticAt].type === 'critic.started') {
    add({ id: 'review', kind: 'review', tone: 'run', open: false, title: 'Revisando', worker: events[criticAt].payload.provider || undefined }, criticPos);
  }

  if (j.partial) add(notice('partial', 'warn', 'O worker informou que não terminou.', `Falta: ${j.partial}`), END);
  if (stepLimited(j.warning)) add(notice('stepLimit', 'warn', 'O worker atingiu o limite de passos.',
    j.question || j.noChanges ? 'A resposta pode estar incompleta.' : 'O trabalho feito foi entregue. Revise o diff.'), END);
  if (j.noChanges && !j.question) add(notice('noChanges', 'muted', 'Nenhum arquivo foi alterado.'), END);
  if (j.status === 'completed' && j.unverified) add(notice('unverified', 'warn', 'Concluído sem verificação',
    j.testCommand ? undefined : 'Nada foi testado: este projeto não tem comando de teste.'), END);

  const mergedAt = lastIndex(events, (e) => e.type === 'job.merged');
  if (j.merged || mergedAt >= 0) {
    add(notice('merged', 'ok', mergeText({ status: 'merged', commit: events[mergedAt]?.payload.commit }).text), mergedAt >= 0 ? mergedAt : END);
  } else if (j.autoMerge) {
    add(notice('autoMerge', 'warn', 'Merge automático não feito.', j.autoMerge.message), END);
  }
  const discardedAt = lastIndex(events, (e) => e.type === 'job.discarded');
  if (j.discarded || discardedAt >= 0) {
    add(notice('discarded', 'muted', 'Branches descartadas', 'As alterações deste pedido foram apagadas; sua branch não foi tocada.'),
      discardedAt >= 0 ? discardedAt : END);
  }
  if (j.status === 'cancelled') add(notice('cancelled', 'muted', 'Cancelado', j.reason), END);
  if (j.escalatedTo) {
    const at = lastIndex(events, (e) => e.type === 'job.escalated');
    add(notice('escalated', 'info', 'Replanejado', j.reason), at >= 0 ? at : END);
  }

  if (j.status === 'failed' && !j.escalatedTo) {
    const interrupted = /^interrupted/.test(j.reason || '');
    const bad = (find: (r: ThreadRow) => boolean) => {
      for (let i = placed.length - 1; i >= 0; i--) if (placed[i].row.tone === 'bad' && find(placed[i].row)) return placed[i].row;
      return undefined;
    };
    const failedSubs = new Set(j.subtasks.filter((s) => s.status === 'failed').map((s) => s.id));
    const culprit = interrupted ? undefined
      : bad((r) => r.id === 'integration') ?? bad((r) => r.id === 'race') ?? bad((r) => r.id === 'tests')
        ?? bad((r) => r.kind === 'subtask' && failedSubs.has(r.subtaskId!)) ?? bad((r) => r.id === 'plan');
    if (culprit) {
      culprit.open = true;
      if (j.reason && !culprit.detail?.includes(j.reason)) culprit.detail = join(culprit.detail, j.reason);
    } else {
      const kept = j.completedSubtasks.length, total = j.subtasks.length;
      add({
        ...notice('failure', interrupted ? 'warn' : 'bad', interrupted ? 'Interrompido' : 'Falhou', join(
          j.reason,
          interrupted && (total ? `${kept} de ${plural(total, 'subtarefa', 'subtarefas')} será mantida` : 'O servidor parou antes do plano ficar pronto.'),
        )),
        open: true,
      }, END);
    }
  }

  // Array.prototype.sort is stable: rows at the same event keep the order they were added in.
  return placed.sort((a, b) => a.pos - b.pos).map((p) => p.row);
}

/** True when the next move on this request is the user's: a plan to approve, a delivery to merge, a failure to handle. */
export function needsYou(j: JobState, opts: { merged: boolean; discarded: boolean }): boolean {
  if (!j.isTerminal || opts.discarded || j.discarded) return false;
  if (j.status === 'planned') return true;
  if (j.status === 'failed') return !j.escalatedTo;
  if (j.status !== 'completed' || opts.merged || j.merged) return false;
  if (j.partial || stepLimited(j.warning)) return true;
  return !!j.integrationBranch && !j.question && !j.noChanges;
}
