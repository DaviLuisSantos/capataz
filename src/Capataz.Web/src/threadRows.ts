// The rows of a request in the thread: what happened, in the order it happened. Pure: state and durable events in,
// rows out. What a row does not carry (file lists, findings, plan text, test output, live activity) stays in its detail.
import { stopCause, swapReasonLabel, type StopCause } from './agents';
import { integrationInfo, lastOf, mergeText, testInfo, textCutSaid, textReviewSaid, unverifiedReason } from './derive';
import { t, tn } from './i18n';
import { SUB_STATE_LABEL } from './labels';
import { serverLine, serverText } from './serverText';
import {
  clip, decisionLine, dur, modelEffortLabel, providerModelLabel, routeFor, routeReasonLabel, routeSourceLabel, secs,
  stepLimited, tokensLabel, upstreamLabel, usd4, workerChain, workerShort,
} from './fmt';
import type { JobEvent, JobState, RouteResolution, SubtaskState, Tone } from './types';

export type RowKind = 'decision' | 'plan' | 'subtask' | 'swap' | 'integration' | 'tests' | 'review' | 'race' | 'repro' | 'contract' | 'testStrength' | 'notice';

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

const SUB_TONE: Record<string, Tone> = {
  succeeded: 'ok', running: 'run', verifying: 'run', failed: 'bad', skipped: 'muted', cancelled: 'muted', pending: 'muted', queued: 'muted',
};

const RACE_STATUS: Record<string, [string, Tone]> = {
  passed: [t('session.thread.racePassed'), 'ok'], failed_build: [t('session.thread.raceBuildFailed'), 'bad'],
  failed_tests: [t('session.thread.raceTestsFailed'), 'bad'], no_changes: [t('session.thread.raceNoChanges'), 'muted'],
  not_run: [t('session.thread.raceNotRun'), 'muted'], race_no_winner: [t('session.thread.raceNoWinnerShort'), 'bad'],
};

const REPRO: Record<string, [string, Tone]> = {
  reproduced: [t('session.thread.reproduced'), 'ok'], not_reproduced: [t('session.thread.notReproduced'), 'warn'],
  compile_error: [t('session.thread.reproCompileError'), 'warn'], no_tests: [t('session.thread.noReproTest'), 'warn'],
  error: [t('session.thread.reproError'), 'bad'],
};

const SWAP_REASONS = ['worker_fallback', 'budget_swap', 'quota_swap', 'cross_model_repair', 'escalation_model', 'privacy'];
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
    n > 0 && tn('session.thread.repairs', n) + (last ? ` · ${t('session.thread.lastRepairWith', { worker: workerShort(last) })}` : ''),
    esc && t('session.thread.escalatedTo', { worker: workerShort(esc) }),
  );
}

function subtaskRow(j: JobState, events: JobEvent[], s: SubtaskState): ThreadRow {
  const label = SUB_STATE_LABEL[s.status] ?? s.status;
  const tone = SUB_TONE[s.status] ?? 'muted';
  const route = routeFor(j.routes, `subtask:${s.id}`);
  const tk = s.tokens ? s.tokens.totalTokens || s.tokens.inputTokens + s.tokens.outputTokens : 0;
  return {
    id: `subtask:${s.id}`, kind: 'subtask', tone, open: false, subtaskId: s.id,
    title: `${s.id} ${s.title}`,
    worker: route?.worker || s.worker,
    detail: join(
      modelEffortLabel(route?.model, route?.effort),
      s.status !== 'succeeded' && label,
      s.status !== 'succeeded' && s.reason && serverLine(s.reason),
      route?.diverged && (routeReasonLabel(route.reason) || t('session.thread.swap')),
      route?.diverged && t('session.thread.plannedRoute', { what: providerModelLabel(route.plannedWorker, route.plannedModel, route.plannedEffort) }),
      repairNote(events, s.id),
    ),
    meta: join(
      s.files.length > 0 && tn('session.thread.files', s.files.length),
      s.durationMs != null && secs(s.durationMs),
      tk > 0 && tokensLabel(tk),
    ),
  };
}

function planRow(j: JobState, events: JobEvent[]): ThreadRow | null {
  if (j.question || j.chat) return null;
  const base = { id: 'plan', kind: 'plan' as const, open: j.status === 'planned' };
  if (j.skipPlan) return { ...base, tone: 'muted', title: t('session.thread.noPlan'), detail: t('session.thread.noPlanDetail') };
  if (j.plan) {
    const n = j.plan.subtasks?.length || j.subtasks.length;
    const att = j.planAttempts.slice(-1)[0];
    const lead = routeFor(j.routes, 'lead');
    return {
      ...base, tone: 'ok', title: tn('session.thread.planMade', n),
      worker: att?.provider || lead?.worker || undefined,
      detail: join(modelEffortLabel(att?.model || lead?.model, lead?.effort), j.plan.atomic && t('session.thread.atomic')),
      meta: j.costByRole.lead > 0 ? usd4(j.costByRole.lead) : undefined,
    };
  }
  // Still waiting for quota or for another job, or never started because of that job: no plan was ever asked for.
  if ((j.deferred && !j.isTerminal) || j.failureKind === 'wait_failed') return null;
  if (j.status === 'failed') return { ...base, tone: 'bad', title: t('session.thread.planFailed'), detail: j.reason || undefined };
  if (j.status === 'cancelled') return { ...base, tone: 'muted', title: t(j.paused ? 'session.thread.planPaused' : 'session.thread.planCancelled') };
  if (j.isTerminal) return null;
  return {
    ...base, tone: 'run', title: t('session.thread.planning'),
    detail: events.some((e) => e.type === 'plan.rejected')
      ? t('session.thread.planRejected')
      : t('session.thread.planReading'),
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
        title: won ? t('session.thread.raceWon', { worker: workerShort(e.worker) }) : `${workerShort(e.worker)}: ${label}`,
        detail: join(
          modelEffortLabel(route?.model, route?.effort),
          won && label,
          won && t('session.thread.chosen'),
          won && r.reason,
          e.detail && clip(e.detail, 160),
        ),
      });
    }
    if (!r.winner) push({ id: 'race', kind: 'race', open: false, tone: 'bad', title: t('session.thread.raceNoWinner'), detail: r.reason || undefined });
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
    title: `${workerShort(c.worker)}: ${j.isTerminal ? t('session.thread.racerStopped') : t('session.thread.racing')}`,
  }));
  if (!contestants.length) push({
    id: 'race', kind: 'race', open: false, tone: idle, title: t('session.thread.race'),
    detail: j.raceSize ? t('session.thread.contestants', { n: j.raceSize }) : undefined,
  });
  return out;
}

function swapRow(
  id: string, target: string, from: string, to: string, detail?: string, subtaskId?: string, cause?: StopCause | null, continues?: boolean,
): ThreadRow {
  const what = subtaskId ?? (target === 'answer' ? t('session.thread.theAnswer') : target);
  return {
    id, kind: 'swap', tone: 'warn', open: false, subtaskId, worker: to, detail,
    title: from.toLowerCase() === to.toLowerCase()
      ? t('session.thread.modelSwap', { what })
      : cause
        ? t(continues ? 'session.thread.swapContinues' : 'session.thread.swapTakes',
          { from: workerShort(from), cause: cause.text, to: workerShort(to), what })
        : t('session.thread.handOver', { from: workerShort(from), what, to: workerShort(to) }),
  };
}

/** Executor changes and repairs, each where its event is; a swap known only from the routes goes right before its subtask. */
function swapAndRepairRows(j: JobState, events: JobEvent[], subPos: Map<string, number>, racers: Set<string>): Placed[] {
  const out: Placed[] = [];
  const explained = new Set<string>();
  const current = new Map<string, string>();
  const startedAt = new Map<string, number>();
  events.forEach((e, i) => {
    if (e.type === 'repair.started') {
      const id = targetId(e);
      explained.add(id);
      const end = events.slice(i + 1).find((x) => x.type === 'repair.finished' && (x.payload.target == null || targetId(x) === id));
      const [tone, result]: [Tone, string] = end
        ? end.payload.succeeded ? ['ok', t('session.thread.repaired')] : ['bad', t('session.thread.notFixed')]
        : j.isTerminal ? ['muted', t('session.thread.repairStopped')] : ['run', t('session.thread.inProgress')];
      out.push({
        pos: i,
        row: {
          id: `repair:${e.id}`, kind: 'notice', tone, open: false, title: id ? t('session.thread.repairOf', { id }) : t('session.thread.repair'),
          worker: e.payload.worker || undefined,
          detail: end?.payload.said ? `${result}: ${clip(end.payload.said, 160)}` : result,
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
          title: t('session.thread.escalation', { what: id || t('session.thread.request'), worker: workerShort(String(e.payload.worker || '')) }),
          worker: e.payload.worker || undefined,
          subtaskId: j.subtasks.some((s) => s.id === id) ? id : undefined,
        },
      });
    } else if (e.type === 'worker.started' && e.subtaskId && e.payload.worker && !racers.has(e.subtaskId)) {
      const id = e.subtaskId, to = String(e.payload.worker), from = current.get(id);
      current.set(id, to);
      const previous = startedAt.get(id) ?? -1;
      startedAt.set(id, i);
      // A repair or an escalation already says why another worker came in.
      if (from && from.toLowerCase() !== to.toLowerCase() && !explained.has(id)) {
        const route = routeFor(j.routes, `subtask:${id}`);
        const cause = stopCause(events, id, previous, i)
          ?? (route?.reason === 'quota_swap' ? { text: t('shell.swapCause.quota') } : null);
        const continues = events.slice(previous + 1, i)
          .some((x) => x.type === 'subtask.scheduled' && x.payload.subtaskId === id && !!x.payload.continuesFrom);
        const detail = cause ? cause.detail : swapReasonLabel(route?.reason) || undefined;
        out.push({ pos: i, row: swapRow(`swap:${e.id}`, `subtask:${id}`, from, to, detail, id, cause, continues) });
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
      row: r.reason === 'quota_swap'
        ? swapRow(`swap:${target}`, target, r.plannedWorker || r.worker, r.worker,
          modelEffortLabel(r.model, r.effort) || undefined, at == null ? undefined : id, { text: t('shell.swapCause.quota') })
        : swapRow(`swap:${target}`, target, r.plannedWorker || r.worker, r.worker,
          join(swapReasonLabel(r.reason), modelEffortLabel(r.model, r.effort)), at == null ? undefined : id),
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
    title: (j.decision ? decisionLine(j.decision, j.routes) : workers.map(workerShort).join(' → ')) || t('session.thread.decision'),
    worker: j.decision?.worker || workers[0],
    detail: join(j.decision ? routeSourceLabel(j.decision.source) : t('session.thread.pipeline'), swapped && t('session.thread.swapFailover')),
  };
}

export function threadRows(j: JobState, events: JobEvent[]): ThreadRow[] {
  const placed: Placed[] = [];
  const add = (row: ThreadRow | null, pos: number) => { if (row) placed.push({ row, pos }); };
  const notice = (id: string, tone: Tone, title: string, detail?: string | null): ThreadRow =>
    ({ id, kind: 'notice', tone, title, detail: detail || undefined, open: false });
  const END = events.length + 10;

  add(decisionRow(j), -2);
  if (j.behind) add(notice('behind', 'warn', t('session.shared.behind', { upstream: upstreamLabel(j.behind) })), -1);
  if (j.contextCut) add(notice('contextCut', 'warn', t('session.thread.contextCut')), -1);

  // One warning per job, however many workers ran while the files changed.
  const changed = events.filter((e) => e.type === 'checkout.changed');
  if (changed.length) {
    const files = [...new Set(changed.flatMap((e): string[] => e.payload.files ?? []))];
    // An event lists at most 20 files; its total may be larger than the union.
    const total = Math.max(files.length, ...changed.map((e) => Number(e.payload.total) || 0));
    const workers = [...new Set(changed.map((e) => workerShort(String(e.payload.worker || ''))))];
    const shown = files.slice(0, 5).join(', ');
    add(notice('checkoutChanged', 'warn', t('session.thread.checkoutChanged', { worker: workers.join(', ') }),
      total > 5 ? t('session.thread.checkoutMore', { files: shown, n: total - Math.min(files.length, 5) }) : shown),
      lastIndex(events, (e) => e.type === 'checkout.changed'));
  }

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

  if (j.contract?.requestedSeconds != null) {
    const at = lastIndex(events, (e) => e.type === 'contract.prepared');
    add({
      id: 'contract', kind: 'contract', tone: 'warn', open: false,
      title: t('session.thread.videoDuration', {
        made: Math.round(j.contract.durationSeconds), asked: Math.round(j.contract.requestedSeconds),
      }),
    }, at >= 0 ? at : planPos + 0.06);
  }

  const strength = j.testStrength;
  if (strength && (strength.outcome === 'weak' || strength.outcome === 'strong')) {
    const weak = strength.outcome === 'weak';
    const at = lastIndex(events, (e) => e.type === 'job.test_strength');
    add({
      id: 'testStrength', kind: 'testStrength', tone: weak ? 'warn' : 'ok', open: false,
      title: t(weak ? 'session.thread.testsWeak' : 'session.thread.testsStrong', { caught: strength.caught, tried: strength.tried }),
      detail: weak ? join(...strength.survivors) : undefined,
    }, at >= 0 ? at : END - 6);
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
        title: ig.tone === 'ok' ? t('session.thread.integrated') : ig.tone === 'bad' ? t('session.thread.conflict')
          : ig.tone === 'run' ? t('session.thread.integrating') : t('session.thread.integrationStopped'),
        detail: join(ig.line, ig.text, conflict),
      }, pos);
    }
    const ts = testInfo(j, events);
    if (ts) {
      const at = lastIndex(events, (e) => e.type === 'job.verify.started' || e.type === 'job.verify.finished');
      // A run that failed and was followed by another one (usually after a repair) keeps its place.
      events.forEach((e, i) => {
        if (i < at && e.type === 'job.verify.finished' && !e.payload.passed)
          add({ id: `tests:${e.id}`, kind: 'tests', tone: 'bad', open: false, title: t('session.thread.testsFailed'), detail: j.testCommand || undefined }, i);
      });
      add({
        id: 'tests', kind: 'tests', tone: ts.tone, open: false,
        title: ts.tone === 'ok' ? t('session.thread.testsPassed') : ts.tone === 'bad' ? t('session.thread.testsFailed')
          : ts.tone === 'run' ? t('session.thread.testsRunning') : t('session.thread.testsStopped'),
        detail: ts.line || undefined,
      }, at >= 0 ? at : after + 0.3);
    }
  }

  const criticAt = lastIndex(events, (e) => e.type === 'critic.started' || e.type === 'critic.finished');
  const criticPos = criticAt >= 0 ? criticAt : END - 5;
  if (j.reviewSkipped) {
    add({ id: 'review', kind: 'review', tone: 'muted', open: false, title: t('session.thread.reviewSkipped'), detail: serverLine(j.reviewSkipped) }, criticPos);
  } else if (j.reviewResult) {
    const rv = j.reviewResult;
    add({
      id: 'review', kind: 'review', tone: rv.approved ? 'ok' : 'warn', open: false, worker: rv.provider,
      title: rv.approved ? t('session.thread.reviewApproved') : tn('session.thread.reviewFound', rv.findings.length),
      detail: rv.summary || undefined,
      meta: join(rv.approved && rv.findings.length > 0 && tn('session.thread.findings', rv.findings.length), dur(rv.durationMs)),
    }, criticPos);
  } else if (!j.isTerminal && criticAt >= 0 && events[criticAt].type === 'critic.started') {
    add({ id: 'review', kind: 'review', tone: 'run', open: false, title: t('session.thread.reviewing'), worker: events[criticAt].payload.provider || undefined }, criticPos);
  }

  if (j.partial) add(notice('partial', 'warn', t('session.thread.unfinished'), t('session.thread.missing', { what: j.partial })), END);
  if (stepLimited(j.warning)) add(notice('stepLimit', 'warn', t('session.thread.stepLimit'),
    j.question || j.noChanges ? t('session.thread.answerIncomplete') : t('session.thread.reviewTheDiff')), END);
  if (j.noChanges && !j.question && !j.unverified) add(notice('noChanges', 'muted', t('session.thread.noFilesChanged')), END);
  if (j.status === 'completed' && j.unverified) {
    const why = unverifiedReason(j);
    add(notice('unverified', 'warn', t('session.thread.unverified'),
      [t(why === 'untested' ? 'session.thread.noTestCommand' : `session.thread.${why}`), textReviewSaid(j)].filter(Boolean).join(' ')), END);
  }

  if (j.status === 'completed' && j.voiceNotMade) add(notice('voiceNotMade', 'warn', t('job.final.voiceNotMade')), END);
  if (j.status === 'completed' && textCutSaid(j)) add(notice('textCut', 'warn', textCutSaid(j)), END);

  const mergedAt = lastIndex(events, (e) => e.type === 'job.merged');
  if (j.merged || mergedAt >= 0) {
    add(notice('merged', 'ok', mergeText({
      status: 'merged', commit: events[mergedAt]?.payload.commit,
      message: events[mergedAt]?.payload.message ?? (j.autoMerge?.status === 'merged' ? j.autoMerge.message : null),
    }).text), mergedAt >= 0 ? mergedAt : END);
  } else if (j.autoMerge) {
    add(notice('autoMerge', 'warn', t('session.thread.autoMergeSkipped'), serverLine(j.autoMerge.message)), END);
  }
  const discardedAt = lastIndex(events, (e) => e.type === 'job.discarded');
  if (j.discarded || discardedAt >= 0) {
    add(notice('discarded', 'muted', t('session.thread.discarded'), t('session.thread.discardedDetail')),
      discardedAt >= 0 ? discardedAt : END);
  }
  if (j.status === 'cancelled') {
    add(notice('cancelled', 'muted', t(j.paused ? 'session.thread.paused' : 'session.thread.cancelled'), j.paused ? undefined : j.reason), END);
  }
  if (j.escalatedTo) {
    const at = lastIndex(events, (e) => e.type === 'job.escalated');
    add(notice('escalated', 'info', t('session.thread.replanned'), j.reason), at >= 0 ? at : END);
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
      if (j.reason && !culprit.detail?.includes(j.reason)) culprit.detail = join(culprit.detail, serverText(j.reason).text);
    } else {
      const kept = j.completedSubtasks.length, total = j.subtasks.length;
      add({
        ...notice('failure', interrupted ? 'warn' : 'bad', interrupted ? t('session.thread.interrupted') : t('session.thread.failed'), join(
          j.reason && serverLine(j.reason),
          interrupted && (total ? tn('session.thread.kept', total, { kept }) : t('session.thread.stoppedBeforePlan')),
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
