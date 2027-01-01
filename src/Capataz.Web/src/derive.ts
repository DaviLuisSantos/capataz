import { clip, dur, sentName, stepLimited, whenAhead, workerShort } from './fmt';
import { t, tn, type Key } from './i18n';
import { renamedNotice, serverLine, serverText } from './serverText';
import type { AttentionKind, DataSent, DiffFile, DiffLine, JobBaseSyncResult, JobEvent, JobState, JobSummary, LogLine, MergeResponse, Thread, Tone } from './types';

/** A thread is a root job plus its continuations (continuesFrom) and its replanned jobs (escalatedTo). */
export function buildThreads(list: JobSummary[]): { threads: Thread[]; escalatedFrom: Record<string, string> } {
  const all: Record<string, JobSummary> = {};
  list.forEach((j) => (all[j.id] = j));
  const parent: Record<string, string> = {};
  const escalatedFrom: Record<string, string> = {};
  list.forEach((j) => {
    if (j.continuesFrom && all[j.continuesFrom]) parent[j.id] = j.continuesFrom;
  });
  list.forEach((j) => {
    if (j.escalatedTo && all[j.escalatedTo]) {
      parent[j.escalatedTo] = j.id;
      escalatedFrom[j.escalatedTo] = j.id;
    }
  });
  // Another version of a first request has nothing before it, and belongs to the thread of the one it is a version of.
  const rootOf = (id: string): string => {
    const seen = new Set<string>();
    while (!seen.has(id)) {
      seen.add(id);
      id = parent[id] ?? (all[id].versionOf && all[all[id].versionOf!] ? all[id].versionOf! : id);
    }
    return id;
  };
  const versions: Record<string, JobSummary[]> = {};
  list.forEach((j) => {
    if (parent[j.id] || !j.versionOf) return;
    const root = rootOf(j.id);
    if (root !== j.id) (versions[root] ||= []).push(j);
  });
  const placed = new Set(Object.values(versions).flat().map((j) => j.id));
  const children: Record<string, JobSummary[]> = {};
  list.forEach((j) => {
    if (parent[j.id]) (children[parent[j.id]] ||= []).push(j);
  });
  const byDate = (a: JobSummary, b: JobSummary) => Date.parse(a.createdAt) - Date.parse(b.createdAt);
  const walk = (j: JobSummary, out: JobSummary[], seen: Set<string>) => {
    if (seen.has(j.id)) return;
    seen.add(j.id);
    out.push(j);
    (children[j.id] || []).sort(byDate).forEach((c) => walk(c, out, seen));
  };
  const threads: Thread[] = [];
  list
    .filter((j) => !parent[j.id] && !placed.has(j.id))
    .forEach((r) => {
      const jobs: JobSummary[] = [];
      const seen = new Set<string>();
      [r, ...(versions[r.id] || []).sort(byDate)].forEach((first) => walk(first, jobs, seen));
      const last = jobs.reduce((a, b) => (Date.parse(b.createdAt) >= Date.parse(a.createdAt) ? b : a));
      const parents: Record<string, string> = {};
      jobs.forEach((j) => { if (parent[j.id]) parents[j.id] = parent[j.id]; });
      threads.push({ rootId: r.id, jobs, last, parents });
    });
  threads.sort((a, b) => Date.parse(b.last.createdAt) - Date.parse(a.last.createdAt));
  return { threads, escalatedFrom };
}

/** Where a session shows its thread: up to a request and on from it, or stopping there (`cut`) to branch from it. */
export interface ThreadPoint {
  id: string;
  cut?: boolean;
  /** The request the session showed last before the cut. */
  back?: string;
}

export interface ThreadView {
  /** One line of the conversation, from its first request to the last one: each continues the one before. */
  jobs: JobSummary[];
  /** The other requests made at the same place, itself included and oldest first; only where there is more than one. */
  versions: Record<string, string[]>;
}

/** The line of a thread that passes through `at`; where it says nothing, the one with the newest request. */
export function threadView(thread: Thread, at?: ThreadPoint | null): ThreadView {
  const parents = thread.parents;
  if (!parents) return { jobs: thread.jobs, versions: {} };
  const byId = new Map(thread.jobs.map((j) => [j.id, j]));
  const children = new Map<string, JobSummary[]>();
  thread.jobs.forEach((j) => {
    const p = parents[j.id] ?? '';
    children.set(p, [...(children.get(p) ?? []), j]);
  });
  const newest = (j: JobSummary): number =>
    Math.max(Date.parse(j.createdAt), ...(children.get(j.id) ?? []).map(newest));

  const jobs: JobSummary[] = [];
  const point = at ? byId.get(at.id) : undefined;
  for (let j = point; j; j = byId.get(parents[j.id] ?? '')) jobs.unshift(j);
  if (!point || !at!.cut) {
    for (let next = children.get(jobs.at(-1)?.id ?? ''); next?.length; next = children.get(jobs.at(-1)!.id)) {
      jobs.push(next.reduce((a, b) => (newest(b) >= newest(a) ? b : a)));
    }
  }
  const versions: Record<string, string[]> = {};
  jobs.forEach((j) => {
    const same = children.get(parents[j.id] ?? '')!;
    if (same.length > 1) {
      versions[j.id] = [...same].sort((a, b) => Date.parse(a.createdAt) - Date.parse(b.createdAt)).map((s) => s.id);
    }
  });
  return { jobs, versions };
}

export const summaryOf = (j: JobState): JobSummary => ({
  id: j.id, status: j.status, repoPath: j.repoPath, prompt: j.prompt, estimatedCostUsd: j.estimatedCostUsd,
  durationMs: j.durationMs, createdAt: j.createdAt, isTerminal: j.isTerminal, reason: j.reason, failureKind: j.failureKind,
  skipPlan: j.skipPlan, unverified: j.unverified, escalatedTo: j.escalatedTo, continuesFrom: j.continuesFrom, versionOf: j.versionOf,
  integrationBranch: j.integrationBranch, question: j.question, chat: j.chat, workspaceId: j.workspaceId, warning: j.warning,
  decision: j.decision, noChanges: j.noChanges, partial: j.partial, contextCut: j.contextCut, behind: j.behind, merged: j.merged,
  discarded: j.discarded, deferred: j.deferred, waitingApproval: j.waitingApproval,
  waitingInput: j.waitingInput, paired: !!j.paired, paused: j.paused,
});

/** The browser check of the job when it found something: it passes with findings, unless an option blocks them. */
export const browserProblems = (j: JobState) => j.checks?.find((c) => c.stage === 'browser' && c.findings.length > 0);

export function reasonShort(kind?: string | null, reason?: string | null): string {
  if (kind === 'needs_human') return t('session.derive.reasonNeedsHuman');
  if (kind === 'budget_exceeded') return t('session.derive.reasonBudget');
  if (kind === 'privacy') return t('session.derive.reasonPrivacy');
  if (kind === 'worker_out_of_credit') return t('session.derive.reasonNoBalance');
  return clip(serverText(reason || kind).text, 48);
}

export interface StatusInfo {
  text: string;
  tone: Tone;
}

/** Classifies a thread's latest job for the attention inbox and board. */
export function attentionOf(
  last: JobSummary,
  isMergedFn: (id: string) => boolean,
  isDiscardedFn: (id: string) => boolean,
): AttentionKind {
  // Waiting for idle quota, or a finished run of a comparison: nothing runs and nobody has to decide anything.
  if (last.deferred || (last.paired && last.isTerminal)) return 'idle';
  if (!last.isTerminal) return last.waitingApproval || last.waitingInput ? 'needs_attention' : 'running';
  if (last.status === 'planned' || (last.status === 'failed' && !last.escalatedTo) || !!last.partial || stepLimited(last.warning)) {
    return 'needs_attention';
  }
  if (last.status === 'completed' && !!last.integrationBranch && !last.merged && !isMergedFn(last.id) && !isDiscardedFn(last.id)) {
    return 'ready_merge';
  }
  return 'idle';
}

/** The status shown for a job in the sidebar and in the pane header. */
export function statusOf(j: JobSummary, replanned = false): StatusInfo {
  switch (j.status) {
    case 'completed':
      if (j.partial) return { text: t('session.derive.statusPartial'), tone: 'warn' };
      if (stepLimited(j.warning)) return { text: t('session.derive.statusWarning'), tone: 'warn' };
      if (j.question || (j.noChanges && !doneOutside(j))) return { text: t('session.derive.statusAnswered'), tone: 'ok' };
      return j.unverified ? { text: t('session.derive.statusUnverified'), tone: 'warn' } : { text: t('session.derive.statusApproved'), tone: 'ok' };
    case 'failed':
      if (j.escalatedTo) return { text: t('session.derive.statusReplanned'), tone: 'info' };
      if (/^interrupted/.test(j.reason || '')) return { text: t('session.derive.statusInterrupted'), tone: 'warn' };
      return { text: t('session.derive.statusFailed', { reason: reasonShort(j.failureKind, j.reason) }), tone: 'bad' };
    case 'cancelled':
      if (j.paused) return { text: t('session.derive.statusPaused'), tone: 'info' };
      return { text: t('session.derive.statusCancelled'), tone: 'muted' };
    case 'planned':
      return { text: t('session.derive.statusPlanReady'), tone: 'info' };
    case 'preparing':
      if (j.deferred) return { text: t('session.derive.statusWaiting'), tone: 'muted' };
      return { text: t('session.derive.statusPreparing'), tone: 'run' };
    case 'planning':
      return { text: replanned ? t('session.derive.statusReplanning') : t('session.derive.statusPlanning'), tone: 'run' };
    default:
      return { text: t('session.derive.statusRunning'), tone: 'run' };
  }
}

/** Why a completed job counts as not verified: the end of the key of its text. */
/** The worker says it did what was asked outside the repository: the only job without changes that is unverified. */
export const doneOutside = (j: { noChanges?: boolean; unverified?: boolean }): boolean => !!j.noChanges && !!j.unverified;

export function unverifiedReason(j: JobState): 'outside' | 'textNotReviewed' | 'textRejected' | 'textMisplaced' | 'textPartial' | 'textUnchecked' | 'visualUnverified' | 'untested' {
  if (doneOutside(j)) return 'outside';
  if (j.kind === 'general') {
    const review = j.textReview?.review;
    if (!review) return 'textNotReviewed';
    if (!review.approved || review.findings.some((f) => f.severity === 'blocking')) return 'textRejected';
    if (j.textReview?.misplaced?.length) return 'textMisplaced';
    return j.textReview?.partial ? 'textPartial' : 'textUnchecked';
  }
  return j.testCommand || (j.kind && j.kind !== 'code') ? 'visualUnverified' : 'untested';
}

/** What the review of the text said, or why there was none. */
export const textReviewSaid = (j: JobState): string => j.textReview?.review?.summary || j.textReview?.skipped || '';

/** What the review read only in part (files, the request, BRIEF.md), verified or not; empty when it read everything. */
export function textCutSaid(j: JobState): string {
  const cut = j.textReview?.cut ?? [];
  return cut.length ? t('session.derive.textCut', { what: cut.join(', ') }) : '';
}

export const lastOf = (events: JobEvent[], types: string[]) => {
  for (let i = events.length - 1; i >= 0; i--) if (types.includes(events[i].type)) return events[i];
  return null;
};

export function integrationInfo(j: JobState, evs: JobEvent[]): { text: string; line: string; tone: Tone } | null {
  const started = lastOf(evs, ['integration.started']);
  const res = lastOf(evs, ['integration.merged', 'integration.conflict', 'integration.started']);
  if (!res && !j.integrationBranch) return null;
  const n = started?.payload.branches ? (started.payload.branches as string[]).length : j.completedSubtasks.length;
  if ((res && res.type === 'integration.merged') || (!res && j.integrationBranch))
    return { line: tn('session.derive.branchesMerged', n), text: t('session.derive.noConflict'), tone: 'ok' };
  if (res?.type === 'integration.conflict') return { line: tn('session.derive.branches', n), text: t('session.derive.conflict'), tone: 'bad' };
  return {
    line: tn('session.derive.branches', n),
    text: j.isTerminal ? t('session.derive.statusInterrupted') : t('session.derive.statusRunning'), tone: j.isTerminal ? 'muted' : 'run',
  };
}

export function testInfo(j: JobState, evs: JobEvent[]): { text: string; line: string; tone: Tone } | null {
  const lv = lastOf(evs, ['job.verify.started', 'job.verify.finished']);
  const cmd = j.testCommand || '';
  if (lv && lv.type === 'job.verify.finished')
    return { line: cmd, text: lv.payload.passed ? t('session.derive.testsPassed') : t('session.derive.testsFailed'), tone: lv.payload.passed ? 'ok' : 'bad' };
  if (lv) return { line: cmd, text: j.isTerminal ? t('session.derive.statusInterrupted') : t('session.derive.statusRunning'), tone: j.isTerminal ? 'muted' : 'run' };
  if (j.status === 'completed' && j.testCommand) return { line: cmd, text: t('session.derive.testsPassed'), tone: 'ok' };
  return null;
}

export type StepState = 'done' | 'run' | 'bad' | 'wait' | 'skip';
export interface Step {
  label: string;
  state: StepState;
}

/** The pipeline strip: plan, subtasks, integration, verification. A question only has its answer;
 * a job that changed no file skips integration and verification. */
export function pipeline(j: JobState, evs: JobEvent[]): Step[] {
  const term = j.isTerminal;
  if (j.question)
    return [{ label: t('session.derive.stepAnswer'), state: j.status === 'completed' ? 'done' : term ? 'bad' : 'run' }];
  const plan: Step = j.skipPlan
    ? { label: t('session.derive.stepNoPlan'), state: 'skip' }
    : j.plan
      ? { label: t('session.derive.stepPlan'), state: 'done' }
      : { label: t('session.derive.stepPlan'), state: j.status === 'failed' || j.status === 'cancelled' ? 'bad' : 'run' };
  const total = j.subtasks.length;
  const ok = j.subtasks.filter((s) => s.status === 'succeeded').length;
  const anyBad = j.subtasks.some((s) => s.status === 'failed');
  const subs: Step = {
    label: total ? t('session.derive.stepSubtasksCount', { ok, total }) : t('session.derive.stepSubtasks'),
    state: !total || j.status === 'planned' ? 'wait' : ok === total ? 'done' : anyBad ? 'bad' : term ? 'bad' : 'run',
  };
  if (j.noChanges) return [plan, subs, { label: t('session.derive.stepAnswer'), state: 'done' }];
  const ig = integrationInfo(j, evs);
  const integ: Step = {
    label: t('session.derive.stepIntegration'),
    state: !ig ? 'wait' : ig.tone === 'ok' ? 'done' : ig.tone === 'bad' ? 'bad' : ig.tone === 'run' ? 'run' : 'wait',
  };
  const ts = testInfo(j, evs);
  const ver: Step = {
    label: t('session.derive.stepVerification'),
    state: !ts ? (j.status === 'completed' ? 'skip' : 'wait') : ts.tone === 'ok' ? 'done' : ts.tone === 'bad' ? 'bad' : ts.tone === 'run' ? 'run' : 'wait',
  };
  const steps: Step[] = [plan, subs, integ, ver];
  const revStart = evs.some((e) => e.type === 'critic.started');
  if (j.reviewSkipped) {
    steps.push({ label: t('session.derive.stepReviewSkipped'), state: 'skip' });
  } else if (j.review || revStart || j.reviewResult) {
    steps.push({
      label: t('session.derive.stepReview'),
      state: j.reviewResult ? (j.reviewResult.approved ? 'done' : 'bad') : revStart ? 'run' : 'wait',
    });
  }
  return steps;
}

/** How the server says that the base had nothing new; not a failure. */
export const SYNC_UP_TO_DATE = 'already_up_to_date';

export function syncText(res: JobBaseSyncResult): { ok: boolean; text: string } {
  if (res.status === SYNC_UP_TO_DATE) return { ok: true, text: t('session.derive.syncUpToDate') };
  const ok = res.status === 'ok';
  return { ok, text: res.reason || t(ok ? 'session.job.baseUpdated' : 'session.job.baseFailed') };
}

export function mergeText(res: MergeResponse): { ok: boolean; text: string } {
  const br = res.branch ? ` (${res.branch})` : '';
  const renamed = renamedNotice(res.message);
  // The texts below say that the folder is as it was, which is not so when a file kept another name.
  if (renamed && res.status !== 'merged') return { ok: false, text: serverLine(res.message) };
  switch (res.status) {
    case 'merged':
      return {
        ok: true,
        text: t('session.derive.mergeDone') + (res.commit ? ' · ' + String(res.commit).slice(0, 8) : '') + '.' + (renamed && ` ${renamed}`),
      };
    case 'dirty':
      return { ok: false, text: t('session.derive.mergeDirty') };
    case 'detached':
      return { ok: false, text: t('session.derive.mergeDetached') };
    case 'conflict':
      return { ok: false, text: t('session.derive.mergeConflict', { branch: br }) };
    case 'outdated':
      return { ok: false, text: t('session.derive.mergeOutdated') };
    case 'locked':
      return { ok: false, text: serverText(res.message).text };
    case 'no_integration':
      return { ok: false, text: t('session.derive.mergeNoIntegration') };
    case 'not_finished':
      return { ok: false, text: t('session.derive.mergeNotFinished') };
    case 'not_found':
      return { ok: false, text: t('session.derive.mergeNotFound') };
    default:
      return { ok: false, text: serverLine(res.message) || t('session.derive.mergeFailed') };
  }
}

export function parseDiff(text: string): DiffFile[] {
  const files: (DiffFile & { head: string[] })[] = [];
  let cur: (DiffFile & { head: string[] }) | null = null;
  let inHunk = false;
  let oldLine = 0;
  let newLine = 0;
  text.split(/\r?\n/).forEach((line) => {
    if (line.startsWith('diff --git ')) {
      const m = /^diff --git a\/(.*?) b\/(.*)$/.exec(line);
      cur = { name: m ? m[2] : line.slice(11), add: 0, del: 0, lines: [], head: [] };
      files.push(cur);
      inHunk = false;
      return;
    }
    if (!cur) return;
    if (line.startsWith('@@')) {
      inHunk = true;
      const hm = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@/.exec(line);
      oldLine = hm ? Number(hm[1]) : 1;
      newLine = hm ? Number(hm[2]) : 1;
      cur.lines.push({ k: 'hunk', t: line });
      return;
    }
    if (!inHunk) {
      if (line) cur.head.push(line);
      return;
    }
    if (line.startsWith('+')) {
      cur.add++;
      cur.lines.push({ k: 'add', t: line, oldNum: null, newNum: newLine++ });
    } else if (line.startsWith('-')) {
      cur.del++;
      cur.lines.push({ k: 'del', t: line, oldNum: oldLine++, newNum: null });
    } else {
      cur.lines.push({ k: 'ctx', t: line, oldNum: oldLine++, newNum: newLine++ });
    }
  });
  files.forEach((f) => {
    const l = f.lines[f.lines.length - 1];
    if (l && l.k === 'ctx' && l.t === '') f.lines.pop();
    if (!f.lines.length && f.head.length)
      f.lines = f.head.filter((h) => !/^(index |--- |\+\+\+ )/.test(h)).map((h) => ({ k: 'ctx' as const, t: h }));
  });
  return files;
}

export interface SideBySideRow {
  kind: 'hunk' | 'row';
  hunk?: string;
  left?: DiffLine | null;
  right?: DiffLine | null;
}

/** Pairs contiguous del/add blocks for side-by-side diff viewing. */
export function buildSideBySide(lines: DiffLine[]): SideBySideRow[] {
  const rows: SideBySideRow[] = [];
  let dels: DiffLine[] = [];
  let adds: DiffLine[] = [];

  const flush = () => {
    const n = Math.max(dels.length, adds.length);
    for (let i = 0; i < n; i++) {
      rows.push({ kind: 'row', left: dels[i] ?? null, right: adds[i] ?? null });
    }
    dels = [];
    adds = [];
  };

  for (const l of lines) {
    if (l.k === 'hunk') {
      flush();
      rows.push({ kind: 'hunk', hunk: l.t });
    } else if (l.k === 'del') {
      dels.push(l);
    } else if (l.k === 'add') {
      adds.push(l);
    } else {
      flush();
      rows.push({ kind: 'row', left: l, right: l });
    }
  }
  flush();
  return rows;
}

const hms = (iso: string) => {
  const d = new Date(iso);
  return [d.getHours(), d.getMinutes(), d.getSeconds()].map((n) => String(n).padStart(2, '0')).join(':');
};
export { hms };

/** Whether the cancel `e` ends a pause: a pause was asked for and the job has not resumed since. */
export const endsPause = (events: JobEvent[], e: JobEvent): boolean => e.type === 'job.cancelled'
  && lastOf(events.filter((x) => x.id < e.id), ['job.pause.requested', 'job.resumed'])?.type === 'job.pause.requested';

/** One log line for a durable event, or null when the event is not worth a line. */
export function describeEvent(e: JobEvent, paused = false): LogLine | null {
  const p = e.payload || {};
  const mk = (tag: string, tone: Tone, text: string): LogLine => ({
    key: 'e' + e.id, at: e.at, subtaskId: e.subtaskId, tag, tone, text,
  });
  const sub = e.subtaskId ? ' ' + e.subtaskId : '';
  switch (e.type) {
    case 'job.accepted': return mk(t('session.tag.request'), 'info', t('session.event.accepted'));
    case 'job.created': return mk(t('session.tag.request'), 'info', t('session.event.created'));
    case 'job.resumed': return mk(t('session.tag.resume'), 'info', tn('session.event.resumed', (p.reusedSubtasks || []).length));
    case 'plan.requested': return mk(t('session.tag.plan'), 'run', t('session.event.planRequested', { attempt: p.attempt ?? 1 }));
    case 'plan.created': return mk(t('session.tag.plan'), 'ok', `${tn('session.event.subtasks', p.plan?.subtasks?.length ?? 0)}${p.plan?.summary ? ' · ' + clip(p.plan.summary, 90) : ''}`);
    case 'plan.rejected': return mk(t('session.tag.plan'), 'bad', t('session.event.planRejected', { why: clip(p.reason, 120) }));
    case 'plan.waiting': return mk(t('session.tag.plan'), 'warn', t(p.until ? 'session.event.planWaitingUntil' : 'session.event.planWaiting', {
      worker: workerShort(p.lead), when: p.until ? whenAhead(p.until) : '', why: clip(serverLine(p.reason), 120),
    }));
    case 'swarm.decided': return mk(t('session.tag.plan'), 'info', p.split
      ? t('session.event.swarmSplit', { n: p.workers, speedup: p.speedup })
      : t('session.event.swarmInSequence', { reason: t(`session.event.swarm.${p.reason}` as Key, { speedup: p.speedup }) }));
    case 'plan.amended': {
      const n = (p.added || []).length;
      const kind = n === 0 && (p.replaced || []).length === 0 ? 'nothing' : p.trigger;
      return mk(t('session.tag.plan'), 'info', t(`session.event.amended.${kind}` as Key, { id: p.subtask, n }));
    }
    case 'subtask.blocked': return mk(t('session.tag.plan'), 'warn', t('session.event.blocked', {
      id: p.subtaskId, reason: t(`session.event.blocked.${p.reason}` as Key), asked: clip(p.asked, 120),
    }));
    case 'subtask.integrated': return mk(t('session.tag.integration'), 'ok',
      t(p.repaired ? 'session.event.integratedRepaired' : 'session.event.integrated', { id: p.subtaskId }));
    case 'swarm.notice': return mk(t('session.tag.integration'), p.kind === 'stale_base' || p.kind === 'resource_busy' ? 'info' : 'warn', t(`session.event.notice.${p.kind}` as Key, {
      id: p.subtaskId, files: clip((p.files || []).join(', '), 120), with: (p.with || []).join(', '),
    }));
    case 'plan.approved': return mk(t('session.tag.plan'), 'ok', t('session.event.planApproved'));
    case 'subtask.scheduled': return mk(t('session.tag.queue'), 'info', t('session.event.scheduled', { sub, worker: workerShort(p.worker) }).trim());
    case 'subtask.waiting': return mk(t('session.tag.queue'), 'warn', t(p.until ? 'session.event.subtaskWaitingUntil' : 'session.event.subtaskWaiting', {
      sub: p.subtaskId ?? e.subtaskId, worker: workerShort(p.worker), when: p.until ? whenAhead(p.until) : '', why: clip(serverLine(p.reason), 120),
    }));
    case 'worker.silent': return mk(t('session.tag.worker'), 'warn',
      t('common.derive.workerSilent', { sub, time: dur(Date.parse(e.at) - Date.parse(p.since)) }).trim());
    case 'worker.resumed': return mk(t('session.tag.worker'), 'run', t('common.derive.workerResumed', { sub }).trim());
    case 'worker.nudged': return mk(t('session.tag.worker'), 'warn', t('common.derive.workerNudged', { sub, text: clip(p.text, 120) }).trim());
    case 'subtask.skipped': return mk(t('session.tag.skipped'), 'muted', `${sub}: ${p.reason}`.trim());
    case 'approval.requested': return mk(t('session.tag.approval'), 'warn', t('session.event.approvalRequested', { tool: p.tool, server: p.server }));
    case 'approval.decided': return mk(t('session.tag.approval'), p.allowed ? 'ok' : 'bad',
      t(p.allowed ? 'session.event.allowed' : 'session.event.denied', { tool: p.tool, server: p.server }));
    case 'worker.question.asked': return mk(t('session.tag.question'), 'warn',
      t('session.event.questionAsked', { sub: p.subtaskId, question: clip(p.question, 120) }));
    case 'worker.question.answered': return mk(t('session.tag.question'), p.timedOut ? 'muted' : 'ok',
      p.timedOut ? t('session.event.questionTimedOut', { sub: p.subtaskId })
        : t('session.event.questionAnswered', { sub: p.subtaskId, answer: clip(p.answer, 120) }));
    case 'tests.updated': return mk(t('session.tag.tests'), 'warn',
      t('session.event.testsUpdated', { files: (p.files || []).join(', ') }));
    case 'checkout.changed': return mk(t('session.tag.checkout'), 'warn',
      t('session.event.checkoutChanged', { sub, worker: workerShort(p.worker), files: (p.files || []).join(', ') }).trim());
    case 'mcp.skipped': return mk(t('session.tag.mcp'), 'warn',
      t('session.event.mcpSkipped', { worker: workerShort(p.worker), servers: (p.servers || []).join(', ') })
        + (p.reason === 'incompatible' || p.reason === 'approval' || p.reason === 'unavailable'
          ? ' · ' + t(`session.composer.connector.${p.reason as 'incompatible' | 'approval' | 'unavailable'}`) : ''));
    case 'subtask.steered': {
      const how = p.method === 'restart' ? t('session.event.restarted') : p.method === 'turn_interrupt' ? t('session.event.turnInterrupted')
        : p.method === 'session_cancel' ? t('session.event.promptCancelled') : String(p.method || '');
      return mk(t('session.tag.steer'), 'warn', `${sub}${how ? ' (' + how + ')' : ''}: ${clip(p.text, 120)}`.trim());
    }
    case 'worker.started': return mk(t('session.tag.worker'), 'run', t('session.event.workerStarted', { sub, worker: workerShort(p.worker) }).trim());
    case 'worker.finished': return mk(t('session.tag.worker'), p.timedOut ? 'bad' : 'ok',
      `${t('session.event.workerFinished', { sub, time: dur(p.durationMs) })}${p.timedOut ? ' ' + t('session.event.timedOut') : ''}`.trim());
    case 'changes.committed': return mk(t('session.tag.commit'), 'ok', tn('session.event.filesChanged', (p.files || []).length, { sub }).trim());
    case 'verify.started': return mk(t('session.tag.build'), 'run', t('session.event.verifying', { sub }).trim());
    case 'verify.finished': return mk(t('session.tag.build'), p.passed ? 'ok' : 'bad',
      t(p.passed ? 'session.event.passed' : 'session.event.failed', { sub }).trim());
    case 'task.completed': return mk(t('session.tag.subtask'), p.approved ? 'ok' : 'bad',
      t(p.approved ? 'session.event.subtaskApproved' : 'session.event.subtaskRejected', { sub }).trim());
    case 'task.failed': return mk(t('session.tag.subtask'), 'bad', `${sub}: ${clip(serverLine(p.reason), 120)}`.trim());
    case 'task.cancelled': return mk(t('session.tag.subtask'), 'muted', t('session.event.subtaskCancelled', { sub }).trim());
    case 'integration.started': return mk(t('session.tag.integration'), 'run', tn('session.event.merging', (p.branches || []).length));
    case 'integration.merged': return mk(t('session.tag.integration'), 'ok', t('session.derive.noConflict'));
    case 'integration.conflict': return mk(t('session.tag.integration'), 'bad', t('session.event.conflictIn', { files: (p.conflictFiles || []).join(', ') }));
    case 'job.verify.started': return mk(t('session.tag.tests'), 'run', clip(p.command, 100));
    case 'job.verify.finished': return mk(t('session.tag.tests'), p.passed ? 'ok' : 'bad',
      p.passed ? t('session.derive.testsPassed') : t('session.derive.testsFailed'));
    case 'job.sync.started': return mk(t('session.tag.sync'), 'run', t('session.event.syncStarted'));
    case 'job.synced': return mk(t('session.tag.sync'), 'ok', p.repaired ? t('session.event.syncRepaired') : t('session.event.synced'));
    case 'job.merged': return mk(t('session.tag.merge'), 'ok',
      `${t('session.event.branchMerged')}${p.commit ? ' · ' + String(p.commit).slice(0, 8) : ''}${p.source ? ' (' + p.source + ')' : ''}`);
    case 'job.discarded': return mk(t('session.tag.discard'), 'muted', tn('session.event.branchesDeleted', (p.deleted || []).length));
    case 'job.escalated': return mk(t('session.tag.escalated'), 'warn', t('session.event.escalatedJob', { why: clip(p.reason, 100) }));
    case 'race.started': return mk(t('session.tag.race'), 'run', (p.contestants || []).map((c: any) => workerShort(c.worker)).join(' × '));
    case 'race.finished': return mk(t('session.tag.race'), p.winner ? 'ok' : 'bad',
      p.winner ? t('session.event.winner', { worker: workerShort(p.winner) }) : clip(p.reason, 100));
    case 'job.repro': return mk(t('session.tag.repro'), p.outcome === 'reproduced' ? 'ok' : 'warn', clip(p.message, 120));
    case 'contract.prepared': return mk(t('session.tag.contract'), p.requestedSeconds != null ? 'warn' : 'ok',
      p.requestedSeconds != null
        ? t('session.thread.videoDuration', { made: Math.round(p.durationSeconds), asked: Math.round(p.requestedSeconds) })
        : t('session.event.contractPrepared', { made: Math.round(p.durationSeconds) }));
    case 'job.test_strength': return mk(t('session.tag.testStrength'),
      p.outcome === 'strong' ? 'ok' : p.outcome === 'skipped' ? 'muted' : p.outcome === 'error' ? 'bad' : 'warn', clip(p.message, 120));
    case 'worktree.setup': return mk(t('session.tag.setup'), p.succeeded ? 'ok' : 'warn',
      (p.succeeded ? t('session.event.setupReady', { sub }) : t('session.event.setupFailed', { sub, why: clip(p.error, 80) })).trim());
    case 'dependencies.synced': return mk(t('session.tag.dependencies'), p.succeeded ? 'ok' : 'warn',
      t(p.succeeded ? 'session.event.dependenciesInstalled' : 'session.event.dependenciesFailed', { sub, command: clip(p.command, 60) }).trim());
    case 'critic.started': return mk(t('session.tag.review'), 'run', t('session.event.reviewing', { worker: workerShort(p.provider || '') }));
    case 'critic.finished': {
      if (p.skipped) return mk(t('session.tag.review'), 'muted', t('session.event.reviewSkipped', { why: clip(serverLine(p.skipped), 120) }));
      const r = p.review || {};
      return mk(t('session.tag.review'), r.approved ? 'ok' : 'warn',
        r.approved ? t('session.event.reviewApproved') : t('session.event.reviewFindings', { n: (r.findings || []).length }));
    }
    case 'task.warm_repair': return mk(t('session.tag.repair'), 'warn', t('session.event.warmRepair', { sub, command: clip(p.command, 60) }).trim());
    case 'job.remote_behind': return mk(t('session.tag.sync'), 'warn', t('session.shared.behind', { upstream: p.upstream || '' }));
    case 'repair.started': return mk(t('session.tag.repair'), 'warn',
      t('session.event.repairStarted', { target: clip(String(p.target || '').replace('subtask:', ''), 40), worker: workerShort(p.worker) }));
    case 'repair.waiting': return mk(t('session.tag.repair'), 'warn', t(p.until ? 'session.event.repairWaitingUntil' : 'session.event.repairWaiting', {
      when: p.until ? whenAhead(p.until) : '', why: clip(serverLine(p.reason), 120),
    }));
    case 'repair.finished': return mk(t('session.tag.repair'), p.succeeded ? 'ok' : 'bad', p.succeeded ? t('session.event.repaired')
      : `${t('session.event.notFixed')}${p.reason ? `: ${clip(serverLine(p.reason), 120)}` : ''}${p.said ? ` (${clip(p.said, 160)})` : ''}`);
    case 'escalation.started': return mk(t('session.tag.escalated'), 'warn', t('session.event.escalateTo', { worker: workerShort(p.worker) }));
    case 'budget.warning': return mk(t('session.tag.budget'), 'warn', t('session.event.budgetWarning', { kind: p.kind }));
    case 'budget.blocked': return mk(t('session.tag.budget'), 'bad', `${p.action} (${p.kind})`);
    case 'memory.injected': return mk(t('job.memory.tag'), p.heldOut ? 'muted' : 'info',
      p.heldOut ? t('job.memory.heldOut') : tn(p.target === 'repair' ? 'job.memory.injectedRepair' : 'job.memory.injected', (p.items || []).length));
    case 'sessions.injected': return mk(t('job.sessions.tag'), 'info', tn('job.sessions.injected', (p.jobIds || []).length));
    case 'data.sent': return mk(t('job.sent.tag'), 'muted', t('job.sent.event', { name: sentName(p as DataSent) }));
    case 'memory.feedback': {
      const votes: { useful: boolean }[] = p.votes || [];
      const useful = votes.filter((v) => v.useful).length;
      return mk(t('job.memory.tag'), 'info', t('job.memory.feedback', { useful, wrong: votes.length - useful }));
    }
    case 'memory.consolidated': return mk(t('job.memory.tag'), 'ok',
      t('job.memory.consolidated', { added: p.added ?? 0, rejected: (p.rejected || []).length }));
    case 'job.pause.requested': return mk(t('session.tag.request'), 'warn', t('session.event.pauseRequested', { source: p.source }));
    case 'job.pr': return mk(t('session.tag.pr'), 'ok',
      t(p.action === 'updated' ? 'session.event.prUpdated' : 'session.event.prOpened', { number: p.number, url: p.url }));
    case 'job.pr.round': return mk(t('session.tag.pr'), 'run',
      t(p.cause === 'ci' ? 'session.event.prRoundCi' : 'session.event.prRoundReview', { number: p.number, round: p.round }));
    case 'hook.finished': {
      const passed = p.exitCode === 0 && !p.timedOut;
      return mk(t('session.tag.hook'), passed ? 'ok' : 'bad', passed
        ? t('session.event.hookPassed', { hook: p.hook, command: clip(p.command, 60), time: dur(p.durationMs) })
        : `${t('session.event.hookFailed', { hook: p.hook, command: clip(p.command, 60), code: p.exitCode })}${p.timedOut ? ' ' + t('session.event.timedOut') : ''}`);
    }
    case 'job.completed': return mk(t('session.tag.request'), 'ok', p.planOnly ? t('session.event.planReady') : t('session.event.completed'));
    case 'job.failed': return mk(t('session.tag.request'), 'bad', clip(serverLine(p.reason), 140));
    case 'job.cancelled': return mk(t('session.tag.request'), 'muted', t(paused ? 'session.event.paused' : 'session.event.cancelled'));
    default: return null;
  }
}

/** Whether the server accepts running this request again in place (mirrors JobService.IsResumable). */
export function canContinue(j: {
  status: string; failureKind?: string | null; escalatedTo?: string | null; missing?: string[]; merged?: boolean; discarded?: boolean;
}): boolean {
  return j.status === 'cancelled' || (j.status === 'completed' && !!j.missing?.length && !j.merged && !j.discarded)
    || (j.status === 'failed' && !j.escalatedTo && j.failureKind !== 'budget_exceeded');
}
