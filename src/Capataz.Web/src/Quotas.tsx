// Subscription quotas as rings: the arc is what is left, the outer ring the long window and the inner one the short.
import { antigravityUsage, claudeUsage, codexUsage } from './store';
import { whenAhead, whenLong } from './fmt';
import type { ClaudeUsageStatus, ClaudeUsageWindow } from './types';

const WARN_USED = 75;
const BAD_USED = 90;

type Mark = 'claude' | 'codex' | 'gemini' | 'thirdparty';

interface Quota {
  id: string;
  name: string;
  short: string;
  mark: Mark;
  status: ClaudeUsageStatus | null;
  /** All windows of this ring's card, scoped ones included. */
  windows: ClaudeUsageWindow[];
  /** Outer then inner ring. */
  rings: ClaudeUsageWindow[];
}

const left = (w: ClaudeUsageWindow) => Math.min(100, Math.max(0, 100 - w.usedPercent));
const tone = (w: ClaudeUsageWindow) => (w.usedPercent >= BAD_USED ? 'bad' : w.usedPercent >= WARN_USED ? 'warn' : 'ok');
/** The window closest to running out: the one that blocks first. */
const tightest = (ws: ClaudeUsageWindow[]) => ws.reduce((a, b) => (b.usedPercent > a.usedPercent ? b : a));

function windowName(w: ClaudeUsageWindow): string {
  if (w.kind === 'session') return '5 horas';
  if (w.kind === 'week') return 'Semana';
  return w.resetsText || (w.kind === 'primary' ? 'Principal' : 'Secundária');
}

// Long window first: it is the outer ring.
const order = (w: ClaudeUsageWindow) => (w.kind === 'week' || w.kind === 'secondary' ? 0 : 1);

function quota(id: string, name: string, short: string, mark: Mark, status: ClaudeUsageStatus | null,
  windows: ClaudeUsageWindow[], main = windows): Quota {
  return { id, name, short, mark, status, windows, rings: [...main].sort((a, b) => order(a) - order(b)).slice(0, 2) };
}

function quotas(): Quota[] {
  const claude = claudeUsage.value;
  const codex = codexUsage.value;
  const agy = antigravityUsage.value;
  const claudeWindows = claude?.windows ?? [];
  const list = [
    // A weekly limit of one model is listed in the card, but it is not one of the rings.
    quota('claude', 'Claude', 'Claude', 'claude', claude, claudeWindows, claudeWindows.filter((w) => !w.scope)),
    quota('codex', 'Codex', 'Codex', 'codex', codex, codex?.windows ?? []),
  ];
  // Without Antigravity configured there are no windows and no error: nothing to show.
  if (agy && agy.windows.length > 0) {
    for (const scope of new Set(agy.windows.map((w) => w.scope ?? ''))) {
      const gemini = scope.startsWith('Gemini');
      list.push(quota(`agy:${scope}`, `Antigravity · ${scope}`, gemini ? 'agy Gem' : 'agy 3P',
        gemini ? 'gemini' : 'thirdparty', agy, agy.windows.filter((w) => (w.scope ?? '') === scope)));
    }
  } else if (agy?.error) {
    list.push(quota('agy', 'Antigravity', 'agy', 'gemini', agy, []));
  }
  return list;
}

function MarkIcon({ mark }: { mark: Mark }) {
  const common = { x: 14, y: 14, width: 16, height: 16, viewBox: '0 0 24 24', 'aria-hidden': true } as const;
  if (mark === 'gemini') {
    return <svg {...common} class="mark-gemini"><path fill="currentColor" d="M12 1c.8 6 5 10.2 11 11-6 .8-10.2 5-11 11-.8-6-5-10.2-11-11C7 11.200 11.200 7 12 1Z" /></svg>;
  }
  if (mark === 'codex') {
    return (
      <svg {...common} class="mark-codex" fill="none" stroke="currentColor" stroke-width="2.200" stroke-linejoin="round">
        <path d="M12 2l8.700 5v10L12 22l-8.700-5V7Z M12 7.500l4 2.250v4.500l-4 2.250-4-2.250v-4.500Z" />
      </svg>
    );
  }
  // Claude, and the Claude/GPT group of Antigravity in another colour.
  return (
    <svg {...common} class={`mark-${mark}`} fill="none" stroke="currentColor" stroke-width="2.400" stroke-linecap="round">
      <path d="M12 2v20M2 12h20M5 5l14 14M19 5 5 19" />
    </svg>
  );
}

function Ring({ q }: { q: Quota }) {
  return (
    <svg class="ring" width="44" height="44" viewBox="0 0 44 44" aria-hidden="true">
      {(q.rings.length > 0 ? q.rings : [null]).map((w, i) => {
        const r = i === 0 ? 20 : 15;
        return (
          <g key={i} transform="rotate(-90 22 22)">
            <circle class={`ring-track${w && left(w) <= 0 ? ' empty' : ''}`} cx="22" cy="22" r={r} />
            {w && left(w) > 0 && (
              <circle class={`ring-arc ${tone(w)}`} cx="22" cy="22" r={r} pathLength={100} stroke-dasharray={`${left(w)} 100`} />
            )}
          </g>
        );
      })}
      <MarkIcon mark={q.mark} />
    </svg>
  );
}

function Details({ q }: { q: Quota }) {
  const u = q.status;
  return (
    <>
      <strong>{q.name}</strong>
      {q.windows.length === 0 && <small>{u ? u.error ?? 'indisponível' : 'verificando'}</small>}
      {q.windows.map((w) => {
        // For Codex `resetsText` is the window length, not a reset moment.
        const codex = w.kind === 'primary' || w.kind === 'secondary';
        const resets = w.resetsAt ? whenAhead(w.resetsAt) : codex ? null : w.resetsText;
        const label = `${windowName(w)}${q.id === 'claude' && w.scope ? ` (${w.scope})` : ''}`;
        return (
          <div class="usage" key={`${w.kind}:${w.scope ?? ''}`}>
            <div class="foot-line"><span>{label}</span><span class={`mono left-${tone(w)}`}>{Math.round(left(w))}% livre</span></div>
            <div class="bar" role="meter" aria-label={`${q.name}, ${label}, livre`} aria-valuemin={0} aria-valuemax={100} aria-valuenow={left(w)}>
              <div class={`bar-fill ${tone(w) === 'bad' ? 'full' : tone(w) === 'warn' ? 'warn' : ''}`} style={{ width: `${left(w)}%` }} />
            </div>
            {resets && <small>zera {resets}</small>}
          </div>
        );
      })}
      {u?.error && q.windows.length > 0 && <small>Última leitura {whenLong(u.fetchedAt)}. {u.error}</small>}
    </>
  );
}

const summary = (q: Quota) => q.windows.length === 0
  ? `${q.name}: ${q.status ? 'indisponível' : 'verificando'}`
  : `${q.name}: ${q.windows.map((w) => `${windowName(w)} ${Math.round(left(w))}% livre`).join(', ')}`;

/** Compact row for the sidebar; hovering, focusing or clicking a ring shows its windows. */
export function QuotaRings() {
  return (
    <div class="quotas" role="group" aria-label="Cotas">
      {quotas().map((q) => {
        const worst = q.rings.length > 0 ? tightest(q.rings) : null;
        return (
          <div class="quota" key={q.id}>
            <button type="button" class="quota-btn" aria-label={summary(q)}>
              <Ring q={q} />
              <span class={`quota-pct${worst ? ` left-${tone(worst)}` : ''}`}>{worst ? `${Math.round(left(worst))}%` : '—'}</span>
              <span class="quota-name">{q.short}</span>
            </button>
            <div class="quota-pop" role="tooltip"><Details q={q} /></div>
          </div>
        );
      })}
    </div>
  );
}

/** The statistics screen: one card per quota, with everything visible. */
export function QuotaCards() {
  return (
    <div class="stats-cols">
      {quotas().map((q) => (
        <div class="card quota-card" key={q.id}>
          <Ring q={q} />
          <div class="quota-detail"><Details q={q} /></div>
        </div>
      ))}
    </div>
  );
}
