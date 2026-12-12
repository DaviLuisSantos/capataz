import type { ExcludedWorker, JobRoute, JobState, RemoteBehind, RouteDecision, RouteResolution, WorkerActivity } from './types';

const nf2 = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const nf4 = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 4, maximumFractionDigits: 4 });
const nf1 = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 1, maximumFractionDigits: 1 });

export const usd2 = (n: number | null | undefined) => 'US$ ' + nf2.format(Number(n) || 0);
export const usd4 = (n: number | null | undefined) => 'US$ ' + nf4.format(Number(n) || 0);
export const dec2 = (n: number) => nf2.format(n);

const two = (n: number) => (n < 10 ? '0' : '') + n;
export const hhmm = (d: string | number) => {
  const x = new Date(d);
  return two(x.getHours()) + ':' + two(x.getMinutes());
};
export const ddmm = (d: string | number) => {
  const x = new Date(d);
  return two(x.getDate()) + '/' + two(x.getMonth() + 1);
};

/** A moment ahead: the time alone only when it is today. */
export const whenAhead = (iso: string) =>
  (new Date(iso).toDateString() === new Date().toDateString() ? hhmm(iso) : ddmm(iso) + ' ' + hhmm(iso));

export function dur(ms: number | null | undefined): string {
  const s = Math.max(0, Math.round((ms || 0) / 1000));
  if (s >= 3600) return Math.floor(s / 3600) + 'h' + two(Math.floor((s % 3600) / 60)) + 'm';
  return s >= 60 ? Math.floor(s / 60) + 'm' + two(s % 60) + 's' : s + 's';
}

export const secs = (ms: number) => (ms < 60000 ? nf1.format(ms / 1000) + ' s' : dur(ms));

export const plural = (n: number, one: string, many: string) => n + ' ' + (n === 1 ? one : many);

export const norm = (p: string | null | undefined) => String(p || '').replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();

export const baseName = (p: string) => String(p || '').replace(/[\\/]+$/, '').split(/[\\/]/).pop() || p;

export const clip = (t: string | null | undefined, n: number) => {
  const s = String(t || '');
  return s.length > n ? s.slice(0, n - 1) + '…' : s;
};

export const unique = <T,>(a: T[]) => a.filter((x, i) => a.indexOf(x) === i);

export function tokensLabel(n: number): string {
  return n >= 1000 ? Math.round(n / 1000) + ' mil tokens' : n + ' tokens';
}

const WORKERS: Record<string, string> = {
  dsh: 'DeepSeek', deepseek: 'DeepSeek', gemini: 'Gemini', codex: 'Codex', claude: 'Claude',
  antigravity: 'Antigravity', copilot: 'Copilot', opencode: 'OpenCode', openrouter: 'OpenRouter',
};
export const workerShort = (w: string) => WORKERS[w] || w;
export const workerFull = (w: string) => (WORKERS[w] ? `${WORKERS[w]} (${w})` : w);
export const providerLabel = (p: string) => WORKERS[p.toLowerCase()] || p;

/** A job warning worth flagging: "no files changed" is a normal outcome, not a partial delivery. */
export const stepLimited = (warning?: string | null) => !!warning && warning !== 'no files changed';

/** E.g. "origin/main (1a2b3c4d)". */
export const upstreamLabel = (b: RemoteBehind) => `${b.upstream} (${b.remoteCommit.slice(0, 8)})`;

const ROUTE_SOURCES: Record<string, string> = {
  haiku: 'Roteador Haiku',
  advisor: 'Assessor',
  rules: 'Regras',
  codex: 'Fallback Codex',
  dsh: 'Fallback DeepSeek',
};

const ROUTE_REASONS: Record<string, string> = {
  plan: 'plano',
  router: 'roteador',
  advisor: 'assessor',
  rules: 'regras',
  request: 'escolha manual',
  worker_fallback: 'failover de worker',
  budget_swap: 'troca por orçamento',
  quota: 'cota',
  quota_swap: 'troca por cota',
  repair: 'reparo',
  cross_model_repair: 'reparo cross-model',
  lead_fallback: 'fallback do lead',
  escalation_model: 'escalação de modelo',
  router_fallback: 'fallback do roteador',
};

export const routeSourceLabel = (source?: string | null) =>
  !source ? 'Desconhecido' : ROUTE_SOURCES[source] || workerShort(source);

export const routeReasonLabel = (reason?: string | null) =>
  !reason ? '' : ROUTE_REASONS[reason] || reason;

const EXCLUDED_REASONS: Record<string, string> = {
  quota_exhausted: 'sem cota',
  quota: 'perto do limite',
  quota_unknown: 'cota desconhecida',
  no_balance: 'sem saldo',
  circuit_open: 'em pausa por falha',
  budget: 'orçamento',
  no_executable: 'sem executável',
  context_too_small: 'contexto pequeno',
};

/** Why a worker was left out of an automatic choice, in Portuguese. */
export const excludedReasonLabel = (reason?: string | null) =>
  !reason ? '' : EXCLUDED_REASONS[reason] || reason;

/** E.g. "Gemini: sem cota (100% usado, renova 14:30)". */
export function excludedLine(e: ExcludedWorker): string {
  const bits = [
    e.usedPercent != null ? `${Math.round(e.usedPercent)}% usado` : null,
    e.resetsAt ? `renova ${whenAhead(e.resetsAt)}` : null,
  ].filter(Boolean).join(', ');
  return `${workerShort(e.worker)}: ${excludedReasonLabel(e.reason)}${bits ? ` (${bits})` : ''}`;
}

export function routeTargetLabel(target: string): string {
  if (target === 'lead') return 'Lead';
  if (target === 'answer') return 'Resposta direta';
  if (target.startsWith('subtask:')) return `Subtarefa ${target.slice(8)}`;
  if (target.startsWith('repair:')) return `Reparo (${target.slice(7).replace(/^subtask:/, '')})`;
  return target;
}

/** Finds the latest RouteResolution recorded for a given target (e.g. "subtask:s1", "answer", "lead"). */
export function routeFor(routes: JobRoute[] | undefined, target: string): RouteResolution | null {
  if (!routes?.length) return null;
  for (let i = routes.length - 1; i >= 0; i--) {
    if (routes[i].target === target) return routes[i].route;
  }
  return null;
}

/** Formats model and effort into a compact label, e.g. "gpt-5.3-codex · medium". */
export function modelEffortLabel(model?: string | null, effort?: string | null): string {
  return [model, effort].filter(Boolean).join(' · ');
}

/** Formats provider + optional model/effort, e.g. "Codex · gpt-5.3-codex · medium". */
export function providerModelLabel(worker?: string | null, model?: string | null, effort?: string | null): string {
  return [worker ? workerShort(worker) : '', model, effort].filter(Boolean).join(' · ');
}

/** Ordered sequence of execution workers actually tried (excluding lead planning), plus whether a swap/fallback occurred. */
export function workerChain(j: Pick<JobState, 'decision' | 'routes' | 'subtasks'>): { workers: string[]; hadSwap: boolean } {
  const seq: string[] = [];
  const push = (w?: string | null) => {
    if (!w) return;
    if (!seq.length || seq[seq.length - 1].toLowerCase() !== w.toLowerCase()) seq.push(w);
  };
  let hadSwap = false;
  for (const item of j.routes ?? []) {
    if (item.target === 'lead') continue;
    const r = item.route;
    if (r.diverged || ['worker_fallback', 'budget_swap', 'cross_model_repair', 'escalation_model'].includes(r.reason)) {
      hadSwap = true;
    }
    if (r.plannedWorker && r.worker && r.plannedWorker.toLowerCase() !== r.worker.toLowerCase()) {
      hadSwap = true;
      push(r.plannedWorker);
    }
    push(r.worker);
  }
  if (!seq.length) {
    const succeeded = j.subtasks.find((s) => s.status === 'succeeded')?.worker;
    push(succeeded || j.subtasks[0]?.worker || j.decision?.worker);
  }
  if (!seq.length && j.decision?.worker) push(j.decision.worker);
  return { workers: seq, hadSwap: hadSwap || seq.length > 1 };
}

/** The routing decision, e.g. "leitura · Codex · gpt-5.3-codex · direto". */
export function decisionLine(d: RouteDecision, routes?: JobRoute[]): string {
  const chain: { w: string; m?: string | null; e?: string | null }[] = [];
  const push = (w?: string | null, m?: string | null, e?: string | null) => {
    if (!w) return;
    const prev = chain[chain.length - 1];
    if (!prev || prev.w.toLowerCase() !== w.toLowerCase()
      || (prev.m ?? '').toLowerCase() !== (m ?? '').toLowerCase()
      || (prev.e ?? '').toLowerCase() !== (e ?? '').toLowerCase()) {
      chain.push({ w, m, e });
    }
  };
  for (const item of routes ?? []) {
    if (item.target === 'lead') continue;
    const r = item.route;
    if (r.plannedWorker && r.plannedWorker.toLowerCase() !== r.worker.toLowerCase()) {
      push(r.plannedWorker, r.plannedModel, r.plannedEffort);
    }
    push(r.worker, r.model, r.effort);
  }
  const who = chain.length > 1
    ? chain.map((c) => {
        const me = modelEffortLabel(c.m, c.e);
        return me ? `${workerShort(c.w)} (${me})` : workerShort(c.w);
      }).join(' → ')
    : chain.length === 1
      ? providerModelLabel(chain[0].w, chain[0].m ?? d.model, chain[0].e ?? d.effort)
      : providerModelLabel(d.worker, d.model, d.effort);
  const parts = [d.question ? 'leitura' : 'alteração', who, d.plan ? 'com plano' : 'direto'];
  if (d.source === 'rules') parts.push('regras');
  return parts.join(' · ');
}

/** One line saying what a worker is doing, e.g. "passo 3 · lendo README.md". */
export function activityText(a: WorkerActivity): string {
  let text = a.tool;
  if (a.tool === 'read' && a.target) text = `lendo ${a.target}`;
  else if (a.tool === 'grep' && a.target) text = `buscando "${a.target}"` + (a.scope ? ` em ${a.scope}` : '');
  else if (a.tool === 'glob' && a.target) text = `listando ${a.target}`;
  else if (a.tool === 'pwsh' || a.tool === 'bash' || a.tool === 'shell') text = a.description || 'executando comando';
  return a.step != null ? `passo ${a.step} · ${text}` : text;
}

export function groupOf(iso: string): 'Hoje' | 'Ontem' | 'Anteriores' {
  const now = new Date();
  const s0 = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
  const t = Date.parse(iso);
  if (t >= s0) return 'Hoje';
  if (t >= s0 - 86400000) return 'Ontem';
  return 'Anteriores';
}

/** Short "when" label: the time today, the date otherwise. */
export const whenShort = (iso: string) => (groupOf(iso) === 'Hoje' ? hhmm(iso) : ddmm(iso));
export const whenLong = (iso: string) => (groupOf(iso) === 'Hoje' ? hhmm(iso) : ddmm(iso) + ' ' + hhmm(iso));
