import type { WorkerActivity, RemoteBehind, RouteDecision } from './types';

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
  dsh: 'DeepSeek', codex: 'Codex', claude: 'Claude', antigravity: 'Antigravity', copilot: 'Copilot',
};
export const workerShort = (w: string) => WORKERS[w] || w;
export const workerFull = (w: string) => (WORKERS[w] ? `${WORKERS[w]} (${w})` : w);

/** A job warning worth flagging: "no files changed" is a normal outcome, not a partial delivery. */
export const stepLimited = (warning?: string | null) => !!warning && warning !== 'no files changed';

/** E.g. "origin/main (1a2b3c4d)". */
export const upstreamLabel = (b: RemoteBehind) => `${b.upstream} (${b.remoteCommit.slice(0, 8)})`;

/** The routing decision, e.g. "alteração · codex high · direto". */
export function decisionLine(d: RouteDecision): string {
  const who = [d.worker, d.model, d.effort].filter(Boolean).join(' ');
  const parts = [d.question ? 'leitura' : 'alteração', who, d.plan ? 'plano' : 'direto'];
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
