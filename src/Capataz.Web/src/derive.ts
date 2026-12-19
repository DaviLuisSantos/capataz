import { clip, dur, plural, stepLimited, workerShort } from './fmt';
import type { AttentionKind, DiffFile, DiffLine, JobEvent, JobState, JobSummary, LogLine, MergeResponse, Thread, Tone } from './types';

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
    .filter((j) => !parent[j.id])
    .forEach((r) => {
      const jobs: JobSummary[] = [];
      walk(r, jobs, new Set());
      const last = jobs.reduce((a, b) => (Date.parse(b.createdAt) >= Date.parse(a.createdAt) ? b : a));
      threads.push({ rootId: r.id, jobs, last });
    });
  threads.sort((a, b) => Date.parse(b.last.createdAt) - Date.parse(a.last.createdAt));
  return { threads, escalatedFrom };
}

export const summaryOf = (j: JobState): JobSummary => ({
  id: j.id, status: j.status, repoPath: j.repoPath, prompt: j.prompt, estimatedCostUsd: j.estimatedCostUsd,
  durationMs: j.durationMs, createdAt: j.createdAt, isTerminal: j.isTerminal, reason: j.reason, failureKind: j.failureKind,
  skipPlan: j.skipPlan, unverified: j.unverified, escalatedTo: j.escalatedTo, continuesFrom: j.continuesFrom,
  integrationBranch: j.integrationBranch, question: j.question, chat: j.chat, workspaceId: j.workspaceId, warning: j.warning,
  decision: j.decision, noChanges: j.noChanges, partial: j.partial, contextCut: j.contextCut, behind: j.behind, merged: j.merged,
  discarded: j.discarded, deferred: j.deferred, waitingApproval: j.waitingApproval,
});

export function reasonShort(kind?: string | null, reason?: string | null): string {
  if (kind === 'needs_human') return 'sua vez';
  if (kind === 'budget_exceeded') return 'orçamento';
  if (kind === 'worker_out_of_credit') return 'sem saldo';
  return clip(reason || kind || '', 48);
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
  if (!last.isTerminal) return last.waitingApproval ? 'needs_attention' : 'running';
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
      if (j.partial) return { text: 'entregue parcialmente', tone: 'warn' };
      if (stepLimited(j.warning)) return { text: 'entregue com aviso', tone: 'warn' };
      if (j.question || j.noChanges) return { text: 'respondido', tone: 'ok' };
      return j.unverified ? { text: 'sem verificação', tone: 'warn' } : { text: 'aprovado', tone: 'ok' };
    case 'failed':
      if (j.escalatedTo) return { text: 'replanejado', tone: 'info' };
      if (/^interrupted/.test(j.reason || '')) return { text: 'interrompido', tone: 'warn' };
      return { text: 'falhou · ' + reasonShort(j.failureKind, j.reason), tone: 'bad' };
    case 'cancelled':
      return { text: 'cancelado', tone: 'muted' };
    case 'planned':
      return { text: 'plano pronto', tone: 'info' };
    case 'preparing':
      return { text: 'preparando', tone: 'run' };
    case 'planning':
      return { text: replanned ? 'replanejando' : 'planejando', tone: 'run' };
    default:
      return { text: 'rodando', tone: 'run' };
  }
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
    return { line: plural(n, 'branch unida', 'branches unidas'), text: 'sem conflito', tone: 'ok' };
  if (res?.type === 'integration.conflict') return { line: plural(n, 'branch', 'branches'), text: 'conflito', tone: 'bad' };
  return { line: plural(n, 'branch', 'branches'), text: j.isTerminal ? 'interrompido' : 'rodando', tone: j.isTerminal ? 'muted' : 'run' };
}

export function testInfo(j: JobState, evs: JobEvent[]): { text: string; line: string; tone: Tone } | null {
  const lv = lastOf(evs, ['job.verify.started', 'job.verify.finished']);
  const cmd = j.testCommand || '';
  if (lv && lv.type === 'job.verify.finished')
    return { line: cmd, text: lv.payload.passed ? 'passaram' : 'falharam', tone: lv.payload.passed ? 'ok' : 'bad' };
  if (lv) return { line: cmd, text: j.isTerminal ? 'interrompido' : 'rodando', tone: j.isTerminal ? 'muted' : 'run' };
  if (j.status === 'completed' && j.testCommand) return { line: cmd, text: 'passaram', tone: 'ok' };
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
    return [{ label: 'resposta', state: j.status === 'completed' ? 'done' : term ? 'bad' : 'run' }];
  const plan: Step = j.skipPlan
    ? { label: 'sem plano', state: 'skip' }
    : j.plan
      ? { label: 'plano', state: 'done' }
      : { label: 'plano', state: j.status === 'failed' || j.status === 'cancelled' ? 'bad' : 'run' };
  const total = j.subtasks.length;
  const ok = j.subtasks.filter((s) => s.status === 'succeeded').length;
  const anyBad = j.subtasks.some((s) => s.status === 'failed');
  const subs: Step = {
    label: total ? `subtarefas ${ok}/${total}` : 'subtarefas',
    state: !total || j.status === 'planned' ? 'wait' : ok === total ? 'done' : anyBad ? 'bad' : term ? 'bad' : 'run',
  };
  if (j.noChanges) return [plan, subs, { label: 'resposta', state: 'done' }];
  const ig = integrationInfo(j, evs);
  const integ: Step = {
    label: 'integração',
    state: !ig ? 'wait' : ig.tone === 'ok' ? 'done' : ig.tone === 'bad' ? 'bad' : ig.tone === 'run' ? 'run' : 'wait',
  };
  const ts = testInfo(j, evs);
  const ver: Step = {
    label: 'verificação',
    state: !ts ? (j.status === 'completed' ? 'skip' : 'wait') : ts.tone === 'ok' ? 'done' : ts.tone === 'bad' ? 'bad' : ts.tone === 'run' ? 'run' : 'wait',
  };
  const steps: Step[] = [plan, subs, integ, ver];
  const revStart = evs.some((e) => e.type === 'critic.started');
  if (j.reviewSkipped) {
    steps.push({ label: 'revisão ignorada', state: 'skip' });
  } else if (j.review || revStart || j.reviewResult) {
    steps.push({
      label: 'revisão',
      state: j.reviewResult ? (j.reviewResult.approved ? 'done' : 'bad') : revStart ? 'run' : 'wait',
    });
  }
  return steps;
}

export function mergeText(res: MergeResponse): { ok: boolean; text: string } {
  const br = res.branch ? ` (${res.branch})` : '';
  switch (res.status) {
    case 'merged':
      return { ok: true, text: 'Merge feito na sua branch' + (res.commit ? ' · ' + String(res.commit).slice(0, 8) : '') + '.' };
    case 'dirty':
      return { ok: false, text: 'Sua árvore de trabalho tem alterações não commitadas. Faça commit ou stash e tente de novo. Nada foi alterado.' };
    case 'detached':
      return { ok: false, text: 'O repositório está com HEAD solto (sem branch). Entre numa branch e tente de novo.' };
    case 'conflict':
      return { ok: false, text: `Conflito ao juntar${br}. O merge foi abortado e o repositório ficou como estava.` };
    case 'no_integration':
      return { ok: false, text: 'Este pedido não tem branch de integração.' };
    case 'not_finished':
      return { ok: false, text: 'O pedido ainda está rodando.' };
    case 'not_found':
      return { ok: false, text: 'Pedido não encontrado no servidor.' };
    default:
      return { ok: false, text: res.message || 'Não foi possível fazer o merge.' };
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

/** One log line for a durable event, or null when the event is not worth a line. */
export function describeEvent(e: JobEvent): LogLine | null {
  const p = e.payload || {};
  const mk = (tag: string, tone: Tone, text: string): LogLine => ({
    key: 'e' + e.id, at: e.at, subtaskId: e.subtaskId, tag, tone, text,
  });
  const sub = e.subtaskId ? ' ' + e.subtaskId : '';
  switch (e.type) {
    case 'job.accepted': return mk('pedido', 'info', 'pedido aceito, preparando o repositório');
    case 'job.created': return mk('pedido', 'info', 'pedido criado');
    case 'job.resumed': return mk('retomada', 'info', `retomado, ${plural((p.reusedSubtasks || []).length, 'subtarefa mantida', 'subtarefas mantidas')}`);
    case 'plan.requested': return mk('plano', 'run', `planejamento em andamento (tentativa ${p.attempt ?? 1})`);
    case 'plan.created': return mk('plano', 'ok', `${plural(p.plan?.subtasks?.length ?? 0, 'subtarefa', 'subtarefas')}${p.plan?.summary ? ' · ' + clip(p.plan.summary, 90) : ''}`);
    case 'plan.rejected': return mk('plano', 'bad', 'rejeitado: ' + clip(p.reason, 120));
    case 'plan.approved': return mk('plano', 'ok', 'plano aprovado — iniciando execução');
    case 'subtask.scheduled': return mk('fila', 'info', `${sub} em ${workerShort(p.worker)}`.trim());
    case 'subtask.skipped': return mk('ignorada', 'muted', `${sub}: ${p.reason}`.trim());
    case 'approval.requested': return mk('aprovação', 'warn', `sua vez: aprovar ${p.tool} em ${p.server}`);
    case 'approval.decided': return mk('aprovação', p.allowed ? 'ok' : 'bad', `${p.allowed ? 'aprovada' : 'recusada'}: ${p.tool} em ${p.server}`);
    case 'mcp.skipped': return mk('mcp', 'warn',
      `${workerShort(p.worker)} não sabe pedir aprovação e ficou sem: ${(p.servers || []).join(', ')}`);
    case 'subtask.steered': {
      const how = p.method === 'restart' ? 'executor reiniciado' : p.method === 'turn_interrupt' ? 'turno interrompido'
        : p.method === 'session_cancel' ? 'prompt cancelado' : String(p.method || '');
      return mk('correção', 'warn', `${sub}${how ? ' (' + how + ')' : ''}: ${clip(p.text, 120)}`.trim());
    }
    case 'worker.started': return mk('executor', 'run', `${sub} ${workerShort(p.worker)} começou`.trim());
    case 'worker.finished': return mk('executor', p.timedOut ? 'bad' : 'ok', `${sub} terminou em ${dur(p.durationMs)}${p.timedOut ? ' (estourou o tempo)' : ''}`.trim());
    case 'changes.committed': return mk('commit', 'ok', `${sub} ${plural((p.files || []).length, 'arquivo alterado', 'arquivos alterados')}`.trim());
    case 'verify.started': return mk('build', 'run', `${sub} verificando`.trim());
    case 'verify.finished': return mk('build', p.passed ? 'ok' : 'bad', `${sub} ${p.passed ? 'passou' : 'falhou'}`.trim());
    case 'task.completed': return mk('subtarefa', p.approved ? 'ok' : 'bad', `${sub} ${p.approved ? 'aprovada' : 'rejeitada'}`.trim());
    case 'task.failed': return mk('subtarefa', 'bad', `${sub}: ${clip(p.reason, 120)}`.trim());
    case 'task.cancelled': return mk('subtarefa', 'muted', `${sub} cancelada`.trim());
    case 'integration.started': return mk('integração', 'run', `unindo ${plural((p.branches || []).length, 'branch', 'branches')}`);
    case 'integration.merged': return mk('integração', 'ok', 'sem conflito');
    case 'integration.conflict': return mk('integração', 'bad', 'conflito em ' + (p.conflictFiles || []).join(', '));
    case 'job.verify.started': return mk('testes', 'run', clip(p.command, 100));
    case 'job.verify.finished': return mk('testes', p.passed ? 'ok' : 'bad', p.passed ? 'passaram' : 'falharam');
    case 'job.sync.started': return mk('sync', 'run', 'atualizando a base');
    case 'job.synced': return mk('sync', 'ok', p.repaired ? 'sincronizado com reparo' : 'sincronizado com HEAD');
    case 'job.merged': return mk('merge', 'ok', `branch juntada${p.commit ? ' · ' + String(p.commit).slice(0, 8) : ''}${p.source ? ' (' + p.source + ')' : ''}`);
    case 'job.discarded': return mk('descarte', 'muted', plural((p.deleted || []).length, 'branch apagada', 'branches apagadas'));
    case 'job.escalated': return mk('escalonado', 'warn', 'novo pedido com planejamento: ' + clip(p.reason, 100));
    case 'race.started': return mk('corrida', 'run', (p.contestants || []).map((c: any) => workerShort(c.worker)).join(' × '));
    case 'race.finished': return mk('corrida', p.winner ? 'ok' : 'bad', p.winner ? `vencedor: ${workerShort(p.winner)}` : clip(p.reason, 100));
    case 'job.repro': return mk('reprodução', p.outcome === 'reproduced' ? 'ok' : 'warn', clip(p.message, 120));
    case 'worktree.setup': return mk('preparo', p.succeeded ? 'ok' : 'warn', `${sub} ${p.succeeded ? 'ambiente pronto' : 'preparo falhou: ' + clip(p.error, 80)}`.trim());
    case 'dependencies.synced': return mk('dependências', p.succeeded ? 'ok' : 'warn', `${sub} ${p.succeeded ? 'instaladas' : 'falhou'}: ${clip(p.command, 60)}`.trim());
    case 'critic.started': return mk('revisão', 'run', `revisando com ${workerShort(p.provider || '')}`);
    case 'critic.finished': {
      if (p.skipped) return mk('revisão', 'muted', 'ignorada: ' + clip(p.skipped, 100));
      const r = p.review || {};
      return mk('revisão', r.approved ? 'ok' : 'warn', r.approved ? 'aprovado' : `${(r.findings || []).length} achado(s)`);
    }
    case 'repair.started': return mk('reparo', 'warn', `${clip(String(p.target || '').replace('subtask:', ''), 40)} com ${workerShort(p.worker)}`);
    case 'repair.finished': return mk('reparo', p.succeeded ? 'ok' : 'bad', p.succeeded ? 'reparado' : 'não resolveu');
    case 'escalation.started': return mk('escalonado', 'warn', `para ${workerShort(p.worker)}`);
    case 'budget.warning': return mk('orçamento', 'warn', `aviso (${p.kind})`);
    case 'budget.blocked': return mk('orçamento', 'bad', `${p.action} (${p.kind})`);
    case 'job.completed': return mk('pedido', 'ok', p.planOnly ? 'plano pronto' : 'concluído');
    case 'job.failed': return mk('pedido', 'bad', clip(p.reason, 140));
    case 'job.cancelled': return mk('pedido', 'muted', 'cancelado');
    default: return null;
  }
}

/** Whether the server accepts running this request again in place (mirrors JobService.IsResumable). */
export function canContinue(j: { status: string; failureKind?: string | null; escalatedTo?: string | null }): boolean {
  return j.status === 'cancelled' || (j.status === 'failed' && !j.escalatedTo && j.failureKind !== 'budget_exceeded');
}
