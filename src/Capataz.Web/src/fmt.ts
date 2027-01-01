import { locale, t } from './i18n';
import type { DataSent, ExcludedWorker, JobRoute, JobState, RemoteBehind, RouteDecision, RouteResolution } from './types';

const nf2 = new Intl.NumberFormat(locale(), { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const nf4 = new Intl.NumberFormat(locale(), { minimumFractionDigits: 4, maximumFractionDigits: 4 });
const nf1 = new Intl.NumberFormat(locale(), { minimumFractionDigits: 1, maximumFractionDigits: 1 });

/** 2 places; 4 only for an amount below one cent, which 2 would show as zero. */
export const usd = (n: number | null | undefined) => {
  const v = Number(n) || 0;
  return t('common.fmt.usd', { value: (v !== 0 && Math.abs(v) < 0.01 ? nf4 : nf2).format(v) });
};
export const usd2 = usd;
export const usd4 = usd;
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

export const plural = (n: number, one: string, many: string) => t('common.fmt.count', { n, word: n === 1 ? one : many });

export const norm = (p: string | null | undefined) => String(p || '').replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();

export const baseName = (p: string) => String(p || '').replace(/[\\/]+$/, '').split(/[\\/]/).pop() || p;

export const clip = (t: string | null | undefined, n: number) => {
  const s = String(t || '');
  return s.length > n ? s.slice(0, n - 1) + '…' : s;
};

export const unique = <T,>(a: T[]) => a.filter((x, i) => a.indexOf(x) === i);

export function tokensLabel(n: number): string {
  return n >= 1000 ? t('common.fmt.tokensThousand', { n: Math.round(n / 1000) }) : t('common.fmt.tokens', { n });
}

const WORKERS: Record<string, string> = {
  dsh: 'DeepSeek', deepseek: 'DeepSeek', gemini: 'Gemini', codex: 'Codex', claude: 'Claude', anthropic: 'Anthropic API',
  antigravity: 'Antigravity', copilot: 'Copilot', opencode: 'OpenCode', openrouter: 'OpenRouter',
};
export const workerShort = (w: string) => WORKERS[w] || w;
export const workerFull = (w: string) => (WORKERS[w] ? `${WORKERS[w]} (${w})` : w);
export const providerLabel = (p: string) => WORKERS[p.toLowerCase()] || p;

/** A job warning worth flagging: a job that changed no file, with or without the reason, is a normal outcome, not a partial delivery. */
export const stepLimited = (warning?: string | null) => !!warning && !/^(no files changed|done outside the repository)/.test(warning);

/** E.g. "origin/main (1a2b3c4d)". */
export const upstreamLabel = (b: RemoteBehind) => `${b.upstream} (${b.remoteCommit.slice(0, 8)})`;

const ROUTE_SOURCES: Record<string, string> = {
  haiku: t('common.fmt.source.haiku'),
  advisor: t('common.fmt.source.advisor'),
  rules: t('common.fmt.source.rules'),
  codex: t('common.fmt.source.codex'),
  dsh: t('common.fmt.source.dsh'),
};

const ROUTE_REASONS: Record<string, string> = {
  plan: t('common.fmt.reason.plan'),
  router: t('common.fmt.reason.router'),
  advisor: t('common.fmt.reason.advisor'),
  rules: t('common.fmt.reason.rules'),
  request: t('common.fmt.reason.request'),
  worker_fallback: t('common.fmt.reason.workerFallback'),
  budget_swap: t('common.fmt.reason.budgetSwap'),
  quota: t('common.fmt.reason.quota'),
  quota_swap: t('common.fmt.reason.quotaSwap'),
  spread: t('common.fmt.reason.spread'),
  privacy: t('common.fmt.reason.privacy'),
  repair: t('common.fmt.reason.repair'),
  cross_model_repair: t('common.fmt.reason.crossModelRepair'),
  lead_fallback: t('common.fmt.reason.leadFallback'),
  escalation_model: t('common.fmt.reason.escalationModel'),
  router_fallback: t('common.fmt.reason.routerFallback'),
};

export const routeSourceLabel = (source?: string | null) =>
  !source ? t('common.fmt.source.unknown') : ROUTE_SOURCES[source] || workerShort(source);

export const routeReasonLabel = (reason?: string | null) =>
  !reason ? '' : ROUTE_REASONS[reason] || reason;

const EXCLUDED_REASONS: Record<string, string> = {
  quota_exhausted: t('common.fmt.excluded.quotaExhausted'),
  quota: t('common.fmt.excluded.quota'),
  quota_unknown: t('common.fmt.excluded.quotaUnknown'),
  no_balance: t('common.fmt.excluded.noBalance'),
  circuit_open: t('common.fmt.excluded.circuitOpen'),
  budget: t('common.fmt.excluded.budget'),
  no_executable: t('common.fmt.excluded.noExecutable'),
  context_too_small: t('common.fmt.excluded.contextTooSmall'),
  privacy: t('common.fmt.excluded.privacy'),
};

/** E.g. "Claude (claude-opus-5-6)". */
export const sentName = (s: DataSent) => workerShort(s.provider) + (s.model ? ` (${s.model})` : '');

/** Why a worker was left out of an automatic choice. */
export const excludedReasonLabel = (reason?: string | null) =>
  !reason ? '' : EXCLUDED_REASONS[reason] || reason;

/** E.g. "Gemini: sem cota (100% usado, renova 14:30)". */
export function excludedLine(e: ExcludedWorker): string {
  const bits = [
    e.usedPercent != null ? t('common.fmt.excluded.used', { percent: Math.round(e.usedPercent) }) : null,
    e.resetsAt ? t('common.fmt.excluded.resets', { when: whenAhead(e.resetsAt) }) : null,
  ].filter(Boolean).join(', ');
  return `${workerShort(e.worker)}: ${excludedReasonLabel(e.reason)}${bits ? ` (${bits})` : ''}`;
}

export function routeTargetLabel(target: string): string {
  if (target === 'lead') return t('common.fmt.target.lead');
  if (target === 'answer') return t('common.fmt.target.answer');
  if (target.startsWith('subtask:')) return t('common.fmt.target.subtask', { id: target.slice(8) });
  if (target.startsWith('repair:')) return t('common.fmt.target.repair', { id: target.slice(7).replace(/^subtask:/, '') });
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
  const parts = [
    d.question ? t('common.fmt.decision.question') : t('common.fmt.decision.change'),
    who,
    d.plan ? t('common.fmt.decision.plan') : t('common.fmt.decision.direct'),
  ];
  if (d.source === 'rules') parts.push(t('common.fmt.decision.rules'));
  return parts.join(' · ');
}

const startOfToday = () => {
  const now = new Date();
  return new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
};
const isToday = (iso: string) => Date.parse(iso) >= startOfToday();

/** The visible name of the age group, in the language of the interface. */
export function groupOf(iso: string): string {
  if (isToday(iso)) return t('common.fmt.group.today');
  if (Date.parse(iso) >= startOfToday() - 86400000) return t('common.fmt.group.yesterday');
  return t('common.fmt.group.older');
}

/** Short "when" label: the time today, the date otherwise. */
export const whenShort = (iso: string) => (isToday(iso) ? hhmm(iso) : ddmm(iso));
export const whenLong = (iso: string) => (isToday(iso) ? hhmm(iso) : ddmm(iso) + ' ' + hhmm(iso));
