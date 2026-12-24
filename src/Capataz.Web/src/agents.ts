// Who works on a request, one row per agent in the order of the flow: the lead, the subtasks, the tests and the critic.
import { callText } from './activity';
import { testInfo } from './derive';
import { clip, dur, modelEffortLabel, routeFor, routeReasonLabel, whenAhead, workerShort } from './fmt';
import { t } from './i18n';
import { serverLine } from './serverText';
import { layout, teamItems, type TeamItem } from './panel/teamGraph';
import type { JobEvent, JobState, RouteResolution, SubtaskStatus, ToolCall } from './types';

export type AgentRole = 'lead' | 'worker' | 'tests' | 'critic';
export type AgentState = 'waiting' | 'running' | 'verifying' | 'done' | 'failed' | 'skipped' | 'swapped';

export interface AgentWho {
  provider: string;
  model: string | null;
}

export interface AgentSwap {
  from: AgentWho;
  to: AgentWho;
  reason: string;
  /** The new worker goes on with the partial work of the one before. */
  continues?: boolean;
  /** Why the one before stopped, when its attempt says so. */
  cause?: string;
}

export interface StopCause {
  text: string;
  /** The error as the provider wrote it, when the text does not already say it all. */
  detail?: string;
}

const CAUSE_BY_CATEGORY: Record<string, string> = {
  quota: t('shell.swapCause.quota'),
  credits: t('shell.swapCause.credits'),
  timeout: t('shell.swapCause.timeout'),
  loop: t('shell.swapCause.loop'),
  auth: t('shell.swapCause.auth'),
};

/** Why the attempt of a subtask between two of its starts (indexes of `events`) stopped, or null when nothing says. */
export function stopCause(events: JobEvent[], subtaskId: string, after: number, before: number): StopCause | null {
  for (let i = before - 1; i > after; i--) {
    const e = events[i];
    if (e.subtaskId !== subtaskId || (e.type !== 'task.failed' && e.type !== 'task.cancelled')) continue;
    const reason = String(e.payload.reason ?? '');
    // The texts of StuckDetector.SilentPrefix and SubtaskRetryRegistry.Reason.
    if (reason.startsWith('no worker output')) return { text: t('shell.swapCause.silent') };
    if (reason === 'retry requested') return { text: t('shell.swapCause.requested') };
    if (e.type === 'task.cancelled') return null;
    return {
      text: CAUSE_BY_CATEGORY[String(e.payload.category)] ?? t('shell.swapCause.failed'),
      detail: reason ? clip(serverLine(reason), 160) : undefined,
    };
  }
  return null;
}

/** The reason code of a change of worker, in words; "failover" says nothing to who reads it. */
export const swapReasonLabel = (reason?: string | null): string =>
  reason === 'worker_fallback' ? t('shell.swapCause.previousFailed') : routeReasonLabel(reason);

export interface AgentRow {
  /** The subtask id, or the role for the agents that are not subtasks. */
  id: string;
  role: AgentRole;
  title: string;
  /** Null when no model does the work, as in the tests. */
  provider: string | null;
  model: string | null;
  /** `swapped` stands for waiting or running after a change of model; `active` tells the two apart. */
  state: AgentState;
  active: boolean;
  /** It stands still until the user answers or approves. */
  needsYou: boolean;
  /** What it is doing now, or what it waits for; empty when there is nothing to say. */
  action: string;
  startedAt: string | null;
  durationMs: number | null;
  dependsOn: string[];
  swap: AgentSwap | null;
  /** Why it stands still, in the words of the provider; only said in its details. */
  detail?: string;
}

export const STATE_LABEL: Record<AgentState, string> = {
  waiting: t('shell.agentMap.state.waiting'),
  running: t('shell.agentMap.state.running'),
  verifying: t('shell.agentMap.state.verifying'),
  done: t('shell.agentMap.state.done'),
  failed: t('shell.agentMap.state.failed'),
  skipped: t('shell.agentMap.state.skipped'),
  swapped: t('shell.agentMap.state.swapped'),
};

/** The subtask id and route target of a direct answer. */
const ANSWER = 'answer';

const SWAP_REASONS = new Set([
  'quota', 'quota_swap', 'budget_swap', 'worker_fallback', 'lead_fallback', 'escalation_model', 'cross_model_repair',
]);

const SUB_STATE: Record<SubtaskStatus | 'planned', AgentState> = {
  planned: 'waiting',
  pending: 'waiting',
  queued: 'waiting',
  running: 'running',
  verifying: 'verifying',
  succeeded: 'done',
  failed: 'failed',
  skipped: 'skipped',
  cancelled: 'skipped',
};

/** Nothing else will run. A plan waiting for its approval has ended too, but its work is still ahead. */
const over = (job: JobState) => job.isTerminal && job.status !== 'planned';

const same = (a: string | null | undefined, b: string | null | undefined) => (a ?? '').toLowerCase() === (b ?? '').toLowerCase();

/** The provider changed, or the model did and both are known. */
const differs = (a: AgentWho, b: AgentWho) =>
  !same(a.provider, b.provider) || (!!a.model && !!b.model && !same(a.model, b.model));

const lastEvent = (events: JobEvent[], type: string, subtaskId?: string): JobEvent | null => {
  for (let i = events.length - 1; i >= 0; i--) {
    if (events[i].type === type && (subtaskId === undefined || events[i].subtaskId === subtaskId)) return events[i];
  }
  return null;
};

/** Milliseconds between two moments, or null when either is unknown. */
function between(from: string | null | undefined, to: string | number | null | undefined): number | null {
  if (!from || to == null) return null;
  const ms = (typeof to === 'number' ? to : Date.parse(to)) - Date.parse(from);
  return Number.isNaN(ms) ? null : Math.max(0, ms);
}

/** The action in progress. Workers like opencode only tell an action once it ended, so the latest one stands for it. */
function currentAction(calls: ToolCall[] | undefined): string {
  if (!calls?.length) return '';
  for (let i = calls.length - 1; i >= 0; i--) if (calls[i].state === 'running') return callText(calls[i]);
  return callText(calls[calls.length - 1]);
}

/**
 * The change of model behind the current route, or null. A fallback records the reserve as its own plan, so when the route
 * does not say who was there before, the route or the start before it does.
 */
function swapOf(routes: RouteResolution[], first: string | null): AgentSwap | null {
  const current = routes[routes.length - 1];
  for (let i = routes.length - 1; i >= 0; i--) {
    const r = routes[i];
    if (!SWAP_REASONS.has(r.reason)) continue;
    // It went back to someone else since: that change is history.
    if (!same(r.worker, current.worker)) return null;
    const to: AgentWho = { provider: r.worker, model: r.model ?? null };
    const before: AgentWho[] = [
      { provider: r.plannedWorker, model: r.plannedModel ?? null },
      ...routes.slice(0, i).reverse().map((x) => ({ provider: x.worker, model: x.model ?? null })),
      { provider: first ?? '', model: null },
    ];
    const from = before.find((x) => x.provider && differs(x, to));
    if (from) return { from, to, reason: r.reason };
  }
  return null;
}

/** The start of the repair still going on for this target ("integration" or "subtask:T1"). */
function openRepair(job: JobState, events: JobEvent[], target: string): JobEvent | null {
  if (job.isTerminal) return null;
  for (let i = events.length - 1; i >= 0; i--) {
    const e = events[i];
    if ((e.type === 'repair.started' || e.type === 'repair.finished') && e.payload.target === target)
      return e.type === 'repair.started' ? e : null;
  }
  return null;
}

const swapped = (state: AgentState, swap: AgentSwap | null): AgentState =>
  swap && (state === 'waiting' || state === 'running') ? 'swapped' : state;

const quotaText = (worker: string, until: string | null | undefined): string =>
  until ? t('shell.agentMap.quotaUntil', { worker: workerShort(worker), when: whenAhead(until) })
    : t('shell.agentMap.quota', { worker: workerShort(worker) });

function leadRow(job: JobState, events: JobEvent[], calls: Record<string, ToolCall[]>, now: number): AgentRow | null {
  const requested = lastEvent(events, 'plan.requested');
  const route = routeFor(job.routes, 'lead');
  const provider = job.waiting?.lead ?? route?.worker ?? requested?.payload.lead ?? job.planAttempts[job.planAttempts.length - 1]?.provider ?? null;
  // A direct request, or a plan that came with it, has no lead.
  if (!provider && !requested && (job.skipPlan || job.plan)) return null;

  const state: AgentState = job.plan || (job.skipPlan && job.subtasks.length > 0) ? 'done'
    : job.isTerminal ? (job.status === 'cancelled' ? 'skipped' : 'failed')
      : job.waiting || !requested ? 'waiting'
        : 'running';
  const routes = (job.routes ?? []).filter((r) => r.target === 'lead').map((r) => r.route);
  const swap = !job.waiting && routes.length > 0 ? swapOf(routes, null) : null;
  const startedAt = requested?.at ?? null;
  const wait = state === 'waiting' ? job.waiting : null;
  const needsYou = job.status === 'planned';
  return {
    id: 'lead',
    role: 'lead',
    title: t('shell.agentMap.title.lead'),
    provider,
    model: route && same(route.worker, provider) ? modelEffortLabel(route.model, route.effort) || null : null,
    state: swapped(state, swap),
    active: state === 'running',
    needsYou,
    action: needsYou ? t('shell.agentMap.approve')
      : state === 'running' ? currentAction(calls.lead)
      : wait ? quotaText(wait.lead, wait.until) : '',
    startedAt,
    durationMs: state === 'running' ? between(startedAt, now) : between(startedAt, lastEvent(events, 'plan.created')?.at),
    dependsOn: [],
    swap,
    detail: wait ? serverLine(wait.reason) : '',
  };
}

function workerRow(
  item: TeamItem, dependsOn: string[], job: JobState, events: JobEvent[], calls: Record<string, ToolCall[]>, now: number,
): AgentRow {
  const target = `subtask:${item.id}`;
  // A direct answer records its route without the `subtask:` prefix.
  const routes = (job.routes ?? [])
    .filter((r) => r.target === target || r.target === `repair:${target}` || (item.id === ANSWER && r.target === ANSWER))
    .map((r) => r.route);
  const starts = events.filter((e) => e.type === 'worker.started' && e.subtaskId === item.id);
  const last = starts[starts.length - 1];
  const route = routes[routes.length - 1] ?? null;
  const repair = openRepair(job, events, target);
  const status = SUB_STATE[item.status] ?? 'waiting';
  const state: AgentState = repair ? 'running'
    : over(job) && status !== 'done' && status !== 'failed' ? 'skipped'
      : status;
  const subtask = job.subtasks.find((s) => s.id === item.id);
  // The end of the request leaves the wait recorded, so it only counts while there is still something to run.
  const wait = !job.isTerminal && !repair && state !== 'done' && state !== 'failed' && state !== 'skipped'
    ? subtask?.waiting ?? null : null;
  const change = !wait && routes.length > 0 ? swapOf(routes, starts[0]?.payload.worker ?? null) : null;
  const previous = starts[starts.length - 2];
  const cause = change && previous && same(previous.payload.worker, change.from.provider)
    ? stopCause(events, item.id, events.indexOf(previous), events.indexOf(last!))?.text : undefined;
  const swap: AgentSwap | null = change && {
    ...change, ...(subtask?.continuesFrom ? { continues: true } : {}), ...(cause ? { cause } : {}),
  };
  const provider = wait?.worker ?? route?.worker ?? repair?.payload.worker ?? last?.payload.worker ?? (item.worker || null);
  const model = modelEffortLabel(route ? route.model : last?.payload.model, route ? route.effort : last?.payload.effort) || null;
  const startedAt = repair?.at ?? last?.at ?? null;
  const live = !wait && (state === 'running' || state === 'verifying');
  const needsYou = !job.isTerminal && !!job.pendingQuestions?.some((q) => q.subtaskId === item.id);
  const silentSince = state === 'running' && !job.isTerminal ? subtask?.silentSince : null;
  return {
    id: item.id,
    role: 'worker',
    title: item.title,
    provider,
    // The model on record belongs to another worker when the wait is for someone else's quota.
    model: !wait || same(route?.worker ?? last?.payload.worker, provider) ? model : null,
    state: wait ? 'waiting' : swapped(state, swap),
    active: !wait && state === 'running',
    needsYou,
    action: needsYou ? t('shell.agentMap.reply') : wait ? quotaText(wait.worker, wait.until)
      : silentSince ? t('shell.agentMap.silent', { time: dur(between(silentSince, now) ?? 0) })
      : state === 'running' ? currentAction(calls[item.id]) : '',
    startedAt,
    durationMs: live ? between(startedAt, now)
      : item.durationMs ?? between(startedAt, lastEvent(events, 'worker.finished', item.id)?.at),
    dependsOn,
    swap,
    detail: wait ? serverLine(wait.reason) : '',
  };
}

function testsRow(job: JobState, events: JobEvent[], calls: Record<string, ToolCall[]>, now: number, dependsOn: string[]): AgentRow | null {
  const started = lastEvent(events, 'job.verify.started');
  const repair = openRepair(job, events, 'integration');
  if (!job.testCommand && !started && !repair) return null;
  const tone = job.noChanges ? 'muted' : testInfo(job, events)?.tone;
  const state: AgentState = repair ? 'running'
    : tone === 'ok' ? 'done'
      : tone === 'bad' ? 'failed'
        : tone === 'run' ? 'running'
          : over(job) ? 'skipped' : 'waiting';
  // Only a repair of the integration puts a model here.
  const route = repair ? routeFor(job.routes, 'repair:integration') : null;
  const startedAt = repair?.at ?? started?.at ?? null;
  return {
    id: 'tests',
    role: 'tests',
    title: t('shell.agentMap.title.tests'),
    provider: repair ? route?.worker ?? repair.payload.worker ?? null : null,
    model: route ? modelEffortLabel(route.model, route.effort) || null : null,
    state,
    active: state === 'running',
    needsYou: false,
    action: state !== 'running' ? '' : repair ? currentAction(calls.job) : job.testCommand ?? started?.payload.command ?? '',
    startedAt,
    durationMs: state === 'running' ? between(startedAt, now) : between(startedAt, lastEvent(events, 'job.verify.finished')?.at),
    dependsOn,
    swap: null,
  };
}

function criticRow(job: JobState, events: JobEvent[], now: number, dependsOn: string[]): AgentRow | null {
  const started = lastEvent(events, 'critic.started');
  const finished = lastEvent(events, 'critic.finished');
  if (!started && !job.reviewResult && (job.reviewOff || (!job.review && !job.reviewSkipped))) return null;
  const reviewing = !!started && (!finished || finished.id < started.id);
  const state: AgentState = reviewing && !job.isTerminal ? 'running'
    : job.reviewResult ? (job.reviewResult.approved ? 'done' : 'failed')
      : job.reviewSkipped || over(job) ? 'skipped' : 'waiting';
  const startedAt = started?.at ?? null;
  return {
    id: 'critic',
    role: 'critic',
    title: t('shell.agentMap.title.critic'),
    provider: started?.payload.provider ?? job.reviewResult?.provider ?? null,
    model: started?.payload.model ?? null,
    state,
    active: state === 'running',
    needsYou: false,
    action: '',
    startedAt,
    durationMs: state === 'running' ? between(startedAt, now) : reviewing ? null : between(startedAt, finished?.at),
    dependsOn,
    swap: null,
  };
}

/** The one author of a question or a chat: a direct answer, or the subtask it was handed to. None once it has ended. */
function authorRows(job: JobState, events: JobEvent[], calls: Record<string, ToolCall[]>, now: number): AgentRow[] {
  if (job.isTerminal) return [];
  const items = teamItems(job);
  const item: TeamItem = items.find((i) => i.status === 'running' || i.status === 'verifying') ?? items[items.length - 1] ?? {
    id: ANSWER, title: '', worker: '', dependsOn: [],
    status: job.routes?.some((r) => r.target === ANSWER) ? 'running' : 'pending',
  };
  const row = workerRow(item, [], job, events, calls, now);
  const started = lastEvent(events, 'worker.started', item.id)?.payload;
  return [{
    ...row,
    title: t('shell.agentMap.title.answer'),
    // A route without a model leaves it to the worker, which says it when it starts.
    model: row.model ?? (modelEffortLabel(started?.model, started?.effort) || null),
  }];
}

/** `calls` are the actions by subtask id (`lead` and `job` included), as the store keeps them. */
export function agentRows(job: JobState, events: JobEvent[], calls: Record<string, ToolCall[]>, now: number): AgentRow[] {
  if (job.question || job.chat) return authorRows(job, events, calls, now);
  const lead = leadRow(job, events, calls, now);
  const items = teamItems(job);
  const known = new Set(items.map((i) => i.id));
  const workers = items.map((i) => {
    const deps = i.dependsOn.filter((d) => known.has(d) && d !== i.id);
    return workerRow(i, deps.length > 0 ? deps : lead ? ['lead'] : [], job, events, calls, now);
  });

  const needed = new Set(workers.flatMap((w) => w.dependsOn));
  const ends = workers.filter((w) => !needed.has(w.id)).map((w) => w.id);
  const last = ends.length > 0 ? ends : lead ? ['lead'] : [];
  const tests = testsRow(job, events, calls, now, last);
  const critic = criticRow(job, events, now, tests ? ['tests'] : last);
  return [lead, ...workers, tests, critic].filter((r): r is AgentRow => r !== null);
}

/** The rows as items of the dependency graph, whose layout and levels only read the ids and what each waits for. */
export const graphItems = (rows: AgentRow[]): TeamItem[] =>
  rows.map((r) => ({ id: r.id, title: r.title, worker: r.provider ?? '', dependsOn: r.dependsOn, status: 'pending' }));

/** The agents that carry their name on the strip; the others are only a mark there. */
export const speaks = (r: AgentRow): boolean => r.active || r.needsYou || r.state === 'failed' || !!r.swap || !!r.action;

const NODE_MIN = 68;
const NODE_COMPACT = 120;
const COMPACT_H = 70;
const COMPACT_ROW_GAP = 8;

/**
 * The layout of the graph with its columns narrowed to the width available, down to a width that can still be read; under it
 * the map scrolls. A narrow node is `compact`: it has no room for text beside the mark. `available` 0 is not measured yet.
 */
export function fitLayout(items: TeamItem[], available: number): ReturnType<typeof layout> & { compact: boolean } {
  const g = layout(items);
  const places = Object.values(g.nodes);
  const xs = [...new Set(places.map((p) => p.x))].sort((a, b) => a - b);
  const ys = [...new Set(places.map((p) => p.y))].sort((a, b) => a - b);
  if (!available || g.width <= available) return { ...g, compact: false };

  const margin = xs[0];
  const share = (available - 2 * margin) / xs.length;
  const gap = Math.min(56, Math.max(14, Math.round(share * 0.17)));
  const w = Math.min(g.w, Math.max(NODE_MIN, Math.floor((available - 2 * margin - (xs.length - 1) * gap) / xs.length)));
  const compact = w < NODE_COMPACT;
  const h = compact ? COMPACT_H : g.h;
  const rowGap = compact ? COMPACT_ROW_GAP : ys.length > 1 ? ys[1] - ys[0] - g.h : 0;
  const nodes: typeof g.nodes = {};
  for (const [id, p] of Object.entries(g.nodes))
    nodes[id] = { x: margin + xs.indexOf(p.x) * (w + gap), y: margin + ys.indexOf(p.y) * (h + rowGap) };
  return {
    nodes, w, h, compact,
    width: 2 * margin + xs.length * w + (xs.length - 1) * gap,
    height: 2 * margin + ys.length * h + (ys.length - 1) * rowGap,
  };
}

/** The short name under which an agent goes in the strip: the subtask id, or what the role does. */
export function agentName(r: AgentRow): string {
  switch (r.role) {
    case 'lead': return t('shell.agentMap.name.lead');
    case 'tests': return t('shell.agentMap.name.tests');
    case 'critic': return t('shell.agentMap.name.critic');
    default: return r.id === ANSWER ? t('shell.agentMap.name.answer') : r.id;
  }
}

/** E.g. "Codex gpt-5.3-codex", or empty when no model does the work. */
export const agentWho = (r: AgentRow): string => [r.provider && workerShort(r.provider), r.model].filter(Boolean).join(' ');

/** E.g. "Codex trocado por Gemini: troca por cota". Between two models of one provider, the models are named. */
export function swapText(s: AgentSwap): string {
  const model = same(s.from.provider, s.to.provider);
  const name = (w: AgentWho) => (model && w.model ? w.model : workerShort(w.provider));
  return t(s.continues ? 'shell.agentMap.swapContinues' : 'shell.agentMap.swap',
    { from: name(s.from), to: name(s.to), reason: s.cause ?? swapReasonLabel(s.reason) });
}
