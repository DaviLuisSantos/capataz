import { t, type Key } from '../i18n';
import type { JobState, SubtaskStatus, Tone } from '../types';

export type TeamStage = 'wait' | 'run' | 'done' | 'bad' | 'skip';

export interface TeamItem {
  id: string;
  title: string;
  worker: string;
  dependsOn: string[];
  status: SubtaskStatus | 'planned';
  durationMs?: number | null;
  costUsd?: number | null;
  addedBy?: string | null;
  addedFor?: string | null;
  integrated?: boolean;
  blocked?: string | null;
}

const NODE_W = 168;
const NODE_H = 64;
const COL_GAP = 56;
const ROW_GAP = 12;
const MARGIN = 8;

const STATUS_LABELS: Record<SubtaskStatus | 'planned', string> = {
  pending: t('job.teamGraph.waiting'),
  queued: t('job.teamGraph.waiting'),
  running: t('job.teamGraph.running'),
  verifying: t('job.teamGraph.running'),
  succeeded: t('job.teamGraph.delivered'),
  failed: t('job.teamGraph.failed'),
  skipped: t('job.teamGraph.skipped'),
  cancelled: t('job.teamGraph.cancelled'),
  planned: t('job.teamGraph.planned'),
};

/** Label, in the interface language, for a subtask or planned item status. */
export function statusLabel(status: SubtaskStatus | 'planned'): string {
  return STATUS_LABELS[status] ?? status;
}

/** Extracts team items from `job.subtasks`, falling back to `job.plan?.subtasks` when empty. */
export function teamItems(job: JobState): TeamItem[] {
  if (job.subtasks.length > 0) {
    return job.subtasks.map((s) => ({
      id: s.id,
      title: s.title,
      worker: s.worker,
      dependsOn: Array.isArray(s.dependsOn) ? s.dependsOn : [],
      status: s.status,
      durationMs: s.durationMs,
      costUsd: s.costUsd,
      addedBy: s.addedBy,
      addedFor: s.addedFor,
      integrated: s.integrated,
      blocked: s.blocked,
    }));
  }
  return (job.plan?.subtasks ?? []).map((s) => ({
    id: s.id,
    title: s.title,
    worker: s.worker,
    dependsOn: Array.isArray(s.dependsOn) ? s.dependsOn : [],
    status: 'planned',
  }));
}

/** What happened to the item besides its status, the most important first; null when nothing did. */
export function markOf(it: TeamItem): 'blocked' | 'added' | 'integrated' | null {
  if (it.blocked) return 'blocked';
  if (it.addedBy) return 'added';
  return it.integrated ? 'integrated' : null;
}

/** Sentences about the plan changing around the item, for its details. */
export function notesOf(it: TeamItem): string[] {
  const notes: string[] = [];
  if (it.addedBy) notes.push(t(`job.teamGraph.addedBy.${it.addedBy}` as Key, { id: it.addedFor ?? '' }));
  if (it.blocked) notes.push(t('job.teamGraph.blockedWhy', { reason: t(`session.event.blocked.${it.blocked}` as Key) }));
  if (it.integrated) notes.push(t('job.teamGraph.integratedNote'));
  return notes;
}

/** Why the plan runs at the same time or in sequence; null when nobody had to decide. */
export function swarmLine(job: JobState): string | null {
  const s = job.swarm;
  if (!s) return null;
  return s.split
    ? t('session.event.swarmSplit', { n: s.workers, speedup: s.speedup })
    : t('session.event.swarmInSequence', { reason: t(`session.event.swarm.${s.reason}` as Key, { speedup: s.speedup }) });
}

/** Maps a subtask status to a coarse visual stage. */
export function stageOf(status: SubtaskStatus | 'planned'): TeamStage {
  if (status === 'succeeded') return 'done';
  if (status === 'running' || status === 'verifying') return 'run';
  if (status === 'failed') return 'bad';
  if (status === 'skipped' || status === 'cancelled') return 'skip';
  return 'wait';
}

/** Maps a coarse visual stage to a UI tone. */
export function stageTone(stage: TeamStage): Tone {
  if (stage === 'done') return 'ok';
  if (stage === 'run') return 'run';
  if (stage === 'bad') return 'bad';
  return 'muted';
}

/**
 * Computes topological column levels (0-based) for each item.
 * Non-existent prerequisite IDs are ignored, and cycles break cleanly without infinite loops.
 * Returns keys in the same order as the input items array.
 */
export function levels(items: TeamItem[]): Record<string, number> {
  const byId = new Map(items.map((it) => [it.id, it]));
  const memo: Record<string, number> = {};
  const visiting = new Set<string>();

  const visit = (id: string): number => {
    if (memo[id] !== undefined) return memo[id];
    const item = byId.get(id);
    if (!item) return 0;

    visiting.add(id);
    let maxDep = -1;
    for (const dep of item.dependsOn) {
      if (!byId.has(dep) || visiting.has(dep)) continue;
      const d = visit(dep);
      if (d > maxDep) maxDep = d;
    }
    visiting.delete(id);

    const lvl = maxDep + 1;
    memo[id] = lvl;
    return lvl;
  };

  for (const it of items) visit(it.id);
  const result: Record<string, number> = {};
  for (const it of items) result[it.id] = memo[it.id];
  return result;
}

/** Returns transitive ancestors (`up`) and descendants (`down`) of `id`, excluding `id` itself. */
export function chain(items: TeamItem[], id: string): { up: Set<string>; down: Set<string> } {
  const up = new Set<string>();
  const down = new Set<string>();
  const byId = new Map(items.map((it) => [it.id, it]));
  if (!byId.has(id)) return { up, down };

  const rev = new Map<string, string[]>();
  for (const it of items) {
    for (const dep of it.dependsOn) {
      if (!byId.has(dep)) continue;
      const list = rev.get(dep);
      if (list) list.push(it.id);
      else rev.set(dep, [it.id]);
    }
  }

  const walk = (start: string, nextOf: (cur: string) => string[], out: Set<string>) => {
    const queue = [...nextOf(start)];
    while (queue.length > 0) {
      const cur = queue.shift()!;
      if (cur === start || out.has(cur)) continue;
      out.add(cur);
      for (const nxt of nextOf(cur)) {
        if (nxt !== start && !out.has(nxt)) queue.push(nxt);
      }
    }
  };

  walk(id, (cur) => (byId.get(cur)?.dependsOn ?? []).filter((d) => byId.has(d)), up);
  walk(id, (cur) => rev.get(cur) ?? [], down);
  return { up, down };
}

/** Direct prerequisites of `id` whose stage is not yet `'done'`. */
export function blockers(items: TeamItem[], id: string): string[] {
  const byId = new Map(items.map((it) => [it.id, it]));
  const item = byId.get(id);
  if (!item) return [];
  return item.dependsOn.filter((dep) => {
    const target = byId.get(dep);
    return target !== undefined && stageOf(target.status) !== 'done';
  });
}

/** Summary counts across all team items. */
export function counts(items: TeamItem[]): { total: number; done: number; running: number; waiting: number; bad: number } {
  let done = 0;
  let running = 0;
  let waiting = 0;
  let bad = 0;
  for (const it of items) {
    const st = stageOf(it.status);
    if (st === 'done') done++;
    else if (st === 'run') running++;
    else if (st === 'wait') waiting++;
    else if (st === 'bad') bad++;
  }
  return { total: items.length, done, running, waiting, bad };
}

/** Computes 2D graph coordinates (columns by level, rows by plan order within each level). */
export function layout(items: TeamItem[]): { nodes: Record<string, { x: number; y: number }>; width: number; height: number; w: number; h: number } {
  if (items.length === 0) {
    return { nodes: {}, width: 0, height: 0, w: NODE_W, h: NODE_H };
  }
  const lvls = levels(items);
  const rowsInCol: Record<number, number> = {};
  const nodes: Record<string, { x: number; y: number }> = {};
  let maxCol = 0;
  let maxRows = 0;

  for (const it of items) {
    const col = lvls[it.id] ?? 0;
    const row = rowsInCol[col] ?? 0;
    rowsInCol[col] = row + 1;
    if (col > maxCol) maxCol = col;
    if (row + 1 > maxRows) maxRows = row + 1;
    nodes[it.id] = {
      x: MARGIN + col * (NODE_W + COL_GAP),
      y: MARGIN + row * (NODE_H + ROW_GAP),
    };
  }

  const width = MARGIN * 2 + (maxCol + 1) * NODE_W + maxCol * COL_GAP;
  const height = MARGIN * 2 + maxRows * NODE_H + (maxRows - 1) * ROW_GAP;
  return { nodes, width, height, w: NODE_W, h: NODE_H };
}

/** Groups items by worker in order of first appearance, tracking how many are `'done'`. */
export function byWorker(items: TeamItem[]): { worker: string; items: TeamItem[]; done: number }[] {
  const groups: { worker: string; items: TeamItem[]; done: number }[] = [];
  const byName = new Map<string, { worker: string; items: TeamItem[]; done: number }>();
  for (const it of items) {
    let g = byName.get(it.worker);
    if (!g) {
      g = { worker: it.worker, items: [], done: 0 };
      byName.set(it.worker, g);
      groups.push(g);
    }
    g.items.push(it);
    if (stageOf(it.status) === 'done') g.done++;
  }
  return groups;
}
