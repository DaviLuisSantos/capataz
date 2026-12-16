// Subscription quotas as rings in the provider's colour: the arc is what is left, the outer ring the week and the inner one the five hours.
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { antigravityUsage, budget, claudeUsage, codexUsage, workers } from './store';
import { providerLabel, usd2, whenAhead, whenLong, workerShort } from './fmt';
import type { ClaudeUsageStatus, ClaudeUsageWindow, WorkerInfo } from './types';

const WARN_USED = 75;
const BAD_USED = 90;

type Mark = 'claude' | 'codex' | 'gemini' | 'thirdparty' | 'money';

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
  /** Said instead of "indisponível" when there is no window (a money worker without a limit). */
  note?: string;
  /** Workers of this card whose circuit is open: paused until a given moment. */
  cooldowns: string[];
  /** Nothing can run here now: a window is spent, the budget is blocked or every worker of the card is paused. */
  paused: boolean;
  /** Per-provider cost breakdown shown inside the consolidated money card/popover. */
  breakdown?: { label: string; value: string }[];
}

const left = (w: ClaudeUsageWindow) => Math.min(100, Math.max(0, 100 - w.usedPercent));
const tone = (w: ClaudeUsageWindow) => (w.usedPercent >= BAD_USED ? 'bad' : w.usedPercent >= WARN_USED ? 'warn' : 'ok');
/** The window closest to running out: the one that blocks first. */
const tightest = (ws: ClaudeUsageWindow[]) => ws.reduce((a, b) => (b.usedPercent > a.usedPercent ? b : a));

function windowName(w: ClaudeUsageWindow): string {
  if (w.kind === 'session') return '5 horas';
  if (w.kind === 'week') return 'Semana';
  if (w.kind === 'money') return 'Orçamento do mês';
  return w.resetsText || (w.kind === 'primary' ? 'Principal' : 'Secundária');
}

// Long window first: it is the outer ring.
const order = (w: ClaudeUsageWindow) => (w.kind === 'week' || w.kind === 'secondary' ? 0 : 1);

function quota(id: string, name: string, short: string, mark: Mark, status: ClaudeUsageStatus | null,
  windows: ClaudeUsageWindow[], main = windows): Quota {
  return { id, name, short, mark, status, windows, rings: [...main].sort((a, b) => order(a) - order(b)).slice(0, 2), cooldowns: [], paused: main.some((w) => left(w) <= 0) };
}

function normalizeProvider(name: string): string {
  const n = name.trim().toLowerCase();
  if (n === 'dsh' || n === 'deepseek') return 'deepseek';
  if (n === 'gemini' || n === 'google') return 'gemini';
  return n;
}

function moneyWindow(spent: number, limit: number | null | undefined, detail: string): ClaudeUsageWindow[] {
  if (limit == null || limit <= 0) return [];
  return [{
    kind: 'money',
    usedPercent: Math.min(100, (spent / limit) * 100),
    resetsText: detail,
  }];
}

/** The consolidated pay-per-use monthly budget (used as the single '$' ring in the sidebar and as the Total card). */
function moneyQuota(): Quota | null {
  const b = budget.value;
  const paid = workers.value.filter((w) => w.billing === 'money');
  const byProvider = b?.moneyByProvider ?? [];
  if (!b || (paid.length === 0 && byProvider.length === 0)) return null;
  const status: ClaudeUsageStatus = { windows: [], fetchedAt: new Date().toISOString() };
  const breakdown = byProvider.map((p) => ({
    label: providerLabel(p.provider),
    value: usd2(p.spentUsd),
  }));
  const windows = moneyWindow(
    b.moneySpentUsd,
    b.moneyLimitUsd,
    `${usd2(b.moneySpentUsd)} de ${usd2(b.moneyLimitUsd)}${b.moneyBlocked ? ' · bloqueado' : ''}`,
  );
  const q = quota('money', 'Total API (pago por uso)', '$', 'money', status, windows);
  if (windows.length === 0) q.note = `${usd2(b.moneySpentUsd)} gastos no mês, sem limite definido.`;
  q.breakdown = breakdown;
  q.paused ||= b.moneyBlocked;
  return q;
}

/** Separate card per paid API provider plus the consolidated Total card (used on the Stats screen). */
function moneyQuotas(): Quota[] {
  const b = budget.value;
  const paid = workers.value.filter((w) => w.billing === 'money');
  const byProvider = b?.moneyByProvider ?? [];
  if (!b || (paid.length === 0 && byProvider.length === 0)) return [];

  const providers: string[] = [];
  for (const w of paid) {
    const p = normalizeProvider(w.name);
    if (!providers.includes(p)) providers.push(p);
  }
  for (const entry of byProvider) {
    const p = normalizeProvider(entry.provider);
    if (!providers.includes(p)) providers.push(p);
  }

  const status: ClaudeUsageStatus = { windows: [], fetchedAt: new Date().toISOString() };
  const cards: Quota[] = providers.map((provider) => {
    const entry = byProvider.find((p) => normalizeProvider(p.provider) === provider);
    const spent = entry?.spentUsd ?? 0;
    const calls = entry?.calls ?? 0;
    const callsText = `${calls} ${calls === 1 ? 'chamada' : 'chamadas'}`;
    const label = providerLabel(provider);
    const mark: Mark = provider === 'gemini' ? 'gemini' : 'money';
    const windows = moneyWindow(
      spent,
      b.moneyLimitUsd,
      `${usd2(spent)} de ${usd2(b.moneyLimitUsd)} · ${callsText}`,
    );
    const q = quota(`money:${provider}`, `${label} (pago por uso)`, label, mark, status, windows);
    if (windows.length === 0) q.note = `${usd2(spent)} gastos no mês (${callsText}), sem limite definido.`;
    // The limit is shared: a provider's own share being spent says nothing, the budget block does.
    q.paused = b.moneyBlocked;
    return q;
  });

  const total = moneyQuota();
  if (total) cards.push(total);
  return cards;
}

/** Where a worker's pause is shown: the card of its provider. Anything else goes in a card of its own. */
function cardOf(w: WorkerInfo, splitMoney: boolean): string {
  const n = w.name.toLowerCase();
  if (w.billing === 'money') return splitMoney ? `money:${normalizeProvider(w.name)}` : 'money';
  if (n === 'claude' || n.startsWith('claude')) return 'claude';
  if (n === 'codex' || n.startsWith('codex')) return 'codex';
  return 'circuit';
}

/** Workers the circuit breaker paused, with the moment they come back. */
function pausedWorkers(splitMoney: boolean): { card: string; text: string }[] {
  const now = Date.now();
  return workers.value
    .filter((w) => w.circuitOpenUntil && Date.parse(w.circuitOpenUntil) > now)
    .map((w) => ({ card: cardOf(w, splitMoney), text: `${workerShort(w.name)} pausado até ${whenAhead(w.circuitOpenUntil!)}` }));
}

function quotas(splitMoney = false): Quota[] {
  const claude = claudeUsage.value;
  const codex = codexUsage.value;
  const agy = antigravityUsage.value;
  const claudeWindows = claude?.windows ?? [];
  const list: Quota[] = [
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
  if (splitMoney) {
    list.push(...moneyQuotas());
  } else {
    const money = moneyQuota();
    if (money) list.push(money);
  }
  const paused = pausedWorkers(splitMoney);
  for (const p of paused) {
    const card = list.find((q) => q.id === p.card);
    if (card) card.cooldowns.push(p.text);
  }
  for (const q of list) {
    const count = paused.filter((p) => p.card === q.id).length;
    if (count > 0 && count >= workers.value.filter((w) => cardOf(w, splitMoney) === q.id).length) q.paused = true;
  }
  const loose = paused.filter((p) => p.card === 'circuit' || !list.some((q) => q.id === p.card));
  if (loose.length > 0) {
    const q = quota('circuit', 'Executores pausados', 'pausa', 'thirdparty', { windows: [], fetchedAt: new Date().toISOString() }, []);
    q.cooldowns = loose.map((p) => p.text);
    q.paused = true;
    list.push(q);
  }
  return list;
}

function MarkIcon({ mark }: { mark: Mark }) {
  const common = { x: 14, y: 14, width: 16, height: 16, viewBox: '0 0 24 24', 'aria-hidden': true } as const;
  if (mark === 'gemini') {
    return <svg {...common} class="mark-gemini"><path fill="currentColor" d="M12 1c.8 6 5 10.2 11 11-6 .8-10.2 5-11 11-.8-6-5-10.2-11-11C7 11.200 11.200 7 12 1Z" /></svg>;
  }
  if (mark === 'money') {
    return (
      <svg {...common} class="mark-money" fill="none" stroke="currentColor" stroke-width="2.200" stroke-linecap="round" stroke-linejoin="round">
        <path d="M12 2v20M17 6.500c-1-1.500-2.700-2-5-2-3 0-5 1.300-5 3.500 0 5 10 2.500 10 7.500 0 2.200-2 3.500-5 3.500-2.300 0-4.200-.7-5.500-2.200" />
      </svg>
    );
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

function Ring({ q, compact }: { q: Quota; compact?: boolean }) {
  // Compact has room for one arc only: the window that blocks first.
  const arcs = q.rings.length === 0 ? [null] : compact ? [tightest(q.rings)] : q.rings;
  return (
    <svg class={`ring mark-${q.mark}`} width={compact ? 28 : 40} height={compact ? 28 : 40} viewBox="0 0 44 44" aria-hidden="true">
      {arcs.map((w, i) => {
        const r = i === 0 ? 20 : 15;
        return (
          <g key={i} transform="rotate(-90 22 22)">
            <circle class="ring-track" cx="22" cy="22" r={r} />
            {w && left(w) > 0 && (
              <circle class="ring-arc" cx="22" cy="22" r={r} pathLength={100} stroke-dasharray={`${left(w)} 100`} />
            )}
          </g>
        );
      })}
      {compact && q.paused
        ? <path class="ring-pause" d="M18 15v14M26 15v14" />
        : <MarkIcon mark={q.mark} />}
    </svg>
  );
}

/** When the window comes back. For Codex `resetsText` is the window length, not a reset moment. */
function resetsOf(w: ClaudeUsageWindow): string | null {
  if (w.kind === 'money') return null;
  if (w.resetsAt) return whenAhead(w.resetsAt);
  return w.kind === 'primary' || w.kind === 'secondary' ? null : w.resetsText || null;
}

function Details({ q }: { q: Quota }) {
  const u = q.status;
  return (
    <>
      <strong>{q.name}</strong>
      {q.windows.length === 0 && q.cooldowns.length === 0 && <small>{q.note ?? (u ? u.error ?? 'indisponível' : 'verificando')}</small>}
      {q.windows.length === 0 && q.cooldowns.length > 0 && q.note && <small>{q.note}</small>}
      {q.cooldowns.map((c) => <small key={c} class="left-bad">{c}</small>)}
      {q.windows.map((w) => {
        const resets = resetsOf(w);
        const label = `${windowName(w)}${q.id === 'claude' && w.scope ? ` (${w.scope})` : ''}`;
        return (
          <div class="usage" key={`${w.kind}:${w.scope ?? ''}`}>
            <div class="foot-line"><span>{label}</span><span class={`mono left-${tone(w)}`}>{Math.round(left(w))}% livre</span></div>
            <div class="bar" role="meter" aria-label={`${q.name}, ${label}, livre`} aria-valuemin={0} aria-valuemax={100} aria-valuenow={left(w)}>
              <div class={`bar-fill ${tone(w) === 'bad' ? 'full' : tone(w) === 'warn' ? 'warn' : ''}`} style={{ width: `${left(w)}%` }} />
            </div>
            {w.kind === 'money' ? <small>{w.resetsText}</small> : resets && <small>zera {resets}</small>}
          </div>
        );
      })}
      {q.breakdown && q.breakdown.length > 0 && (
        <div class="usage">
          {q.breakdown.map((item) => (
            <div class="foot-line" key={item.label}>
              <span>{item.label}</span>
              <span class="mono">{item.value}</span>
            </div>
          ))}
        </div>
      )}
      {u?.error && q.windows.length > 0 && <small>Última leitura {whenLong(u.fetchedAt)}. {u.error}</small>}
    </>
  );
}

function windowSummary(q: Quota, w: ClaudeUsageWindow): string {
  const scope = q.id === 'claude' && w.scope ? ` (${w.scope})` : '';
  const resets = resetsOf(w);
  const extra = w.kind === 'money' ? w.resetsText : resets && `zera ${resets}`;
  return `${windowName(w)}${scope} ${Math.round(left(w))}% livre${extra ? `, ${extra}` : ''}`;
}

/** What a screen reader hears: provider, then each window with its free share and reset. */
const summary = (q: Quota) => `${q.name}: ${q.paused ? 'pausa. ' : ''}`
  + (q.windows.length === 0
    ? q.note ?? (q.status ? q.status.error ?? 'indisponível' : 'verificando')
    : q.windows.map((w) => windowSummary(q, w)).join('; '))
  + (q.cooldowns.length ? `. ${q.cooldowns.join('; ')}` : '');

const POP_MARGIN = 8;
const POP_GAP = 6;

interface PopPos {
  top: number;
  left: number;
}

/** Computes viewport-clamped fixed coordinates for a popover anchored to a trigger button. */
function computePopoverPos(trigger: HTMLElement, pop: HTMLElement): PopPos {
  const tr = trigger.getBoundingClientRect();
  const pr = pop.getBoundingClientRect();
  const vw = window.innerWidth;
  const vh = window.innerHeight;

  const maxLeft = Math.max(POP_MARGIN, Math.floor(vw - pr.width - POP_MARGIN));
  const left = Math.min(Math.max(POP_MARGIN, Math.round(tr.left + tr.width / 2 - pr.width / 2)), maxLeft);

  const above = tr.top - pr.height - POP_GAP;
  const below = tr.bottom + POP_GAP;
  let rawTop: number;
  if (above >= POP_MARGIN) {
    rawTop = above;
  } else if (below + pr.height <= vh - POP_MARGIN) {
    rawTop = below;
  } else {
    rawTop = vh - tr.bottom > tr.top ? below : above;
  }
  const maxTop = Math.max(POP_MARGIN, Math.floor(vh - pr.height - POP_MARGIN));
  const top = Math.min(Math.max(POP_MARGIN, Math.round(rawTop)), maxTop);

  return { top, left };
}

function QuotaItem({ q, compact }: { q: Quota; compact?: boolean }) {
  const wrapRef = useRef<HTMLDivElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const popRef = useRef<HTMLDivElement>(null);
  const [hovered, setHovered] = useState(false);
  const [focused, setFocused] = useState(false);
  const [pinned, setPinned] = useState(false);
  const [pos, setPos] = useState<PopPos | null>(null);

  const open = hovered || focused || pinned;
  const close = useCallback(() => {
    setHovered(false);
    setFocused(false);
    setPinned(false);
  }, []);

  const updatePos = useCallback(() => {
    const trigger = triggerRef.current;
    const pop = popRef.current;
    if (!trigger || !pop) return;
    const next = computePopoverPos(trigger, pop);
    pop.style.top = `${next.top}px`;
    pop.style.left = `${next.left}px`;
    pop.style.visibility = '';
    setPos((prev) => (prev && prev.top === next.top && prev.left === next.left ? prev : next));
  }, []);

  useLayoutEffect(() => {
    if (!open) {
      setPos(null);
      return;
    }
    updatePos();
  }, [open, updatePos, q.windows.length, q.cooldowns.length, q.note, q.status?.error]);

  useEffect(() => {
    if (!open) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') close();
    };
    const onPointerDown = (e: PointerEvent) => {
      if (!wrapRef.current?.contains(e.target as Node)) close();
    };
    window.addEventListener('resize', updatePos);
    window.addEventListener('scroll', updatePos, { capture: true, passive: true });
    document.addEventListener('keydown', onKey);
    document.addEventListener('pointerdown', onPointerDown);
    return () => {
      window.removeEventListener('resize', updatePos);
      window.removeEventListener('scroll', updatePos, true);
      document.removeEventListener('keydown', onKey);
      document.removeEventListener('pointerdown', onPointerDown);
    };
  }, [open, close, updatePos]);

  const worst = q.rings.length > 0 ? tightest(q.rings) : null;

  return (
    <div
      ref={wrapRef}
      class="quota"
      onMouseEnter={() => setHovered(true)}
      onMouseLeave={() => setHovered(false)}
    >
      <button
        ref={triggerRef}
        type="button"
        class="quota-btn"
        aria-label={summary(q)}
        title={compact ? summary(q) : undefined}
        onFocus={() => setFocused(true)}
        onBlur={() => { setFocused(false); setPinned(false); }}
        onClick={() => setPinned(true)}
      >
        <Ring q={q} compact={compact} />
        {!compact && (
          <>
            <span class={`quota-pct${q.paused ? ' left-bad' : worst ? ` left-${tone(worst)}` : ''}`}>
              {q.paused ? 'pausa' : worst ? `${Math.round(left(worst))}%` : '—'}
            </span>
            <span class="quota-name">{q.short}</span>
          </>
        )}
      </button>
      {open && (
        <div
          ref={popRef}
          class="quota-pop"
          role="tooltip"
          style={{
            position: 'fixed',
            top: `${pos?.top ?? 0}px`,
            left: `${pos?.left ?? 0}px`,
            right: 'auto',
            bottom: 'auto',
            display: 'flex',
            zIndex: 35,
            width: 'min(248px, calc(100vw - 16px))',
            maxHeight: 'calc(100vh - 16px)',
            overflowY: 'auto',
            visibility: pos ? undefined : 'hidden',
          }}
        >
          <Details q={q} />
        </div>
      )}
    </div>
  );
}

/** Compact row for the sidebar; hovering, focusing or clicking a ring shows its windows. */
export function QuotaRings({ compact }: { compact?: boolean }) {
  return (
    <div class={`quotas${compact ? ' compact' : ''}`} role="group" aria-label="Cotas">
      {quotas().map((q) => <QuotaItem key={q.id} q={q} compact={compact} />)}
    </div>
  );
}

/** The statistics screen: one card per quota, with everything visible. */
export function QuotaCards() {
  return (
    <div class="stats-cols">
      {quotas(true).map((q) => (
        <div class="card quota-card" key={q.id}>
          <Ring q={q} />
          <div class="quota-detail"><Details q={q} /></div>
        </div>
      ))}
    </div>
  );
}
