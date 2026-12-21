// Usage rings, drawn from the server's list (GET /usage): the arc is what is left, the outer ring the longest window.
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { usage, workers } from './store';
import { whenAhead, whenLong, workerShort } from './fmt';
import { locale, t, tn } from './i18n';
import { hasReading, iconPrefs, iconStates, looseWorkers, type IconState } from './usageIcons';
import { deltaShort, deltaText, normalDelta, normalMark } from './quotaHistory';
import type { UsageAmount, UsageEntry, UsageWindow, WorkerInfo } from './types';

const WARN_USED = 75;
const BAD_USED = 90;
const FORCED_NOTE = t('boards.quotas.forced');

type Mark = UsageEntry['mark'];

interface Quota {
  id: string;
  name: string;
  short: string;
  mark: Mark;
  color?: string | null;
  /** Null for the card of the paused workers that no entry owns. */
  entry: UsageEntry | null;
  /** Workers of this card whose circuit is open: paused until a given moment. */
  cooldowns: string[];
  /** Nothing can run here now. */
  paused: boolean;
  /** Hidden by the user, shown anyway because it is stopped. */
  forced: boolean;
}

const left = (w: UsageWindow) => Math.min(100, Math.max(0, 100 - w.usedPercent));
const tone = (w: UsageWindow) => (w.usedPercent >= BAD_USED ? 'bad' : w.usedPercent >= WARN_USED ? 'warn' : 'ok');
/** The window closest to running out: the one that blocks first. */
const tightest = (ws: UsageWindow[]) => ws.reduce((a, b) => (b.usedPercent > a.usedPercent ? b : a));
/** Outer then inner ring; the server sends the longest window first. */
const ringsOf = (q: Quota) => (q.entry?.windows ?? []).filter((w) => w.ring).slice(0, 2);

function number(n: number, min: number, max: number): string {
  return new Intl.NumberFormat(locale(), { minimumFractionDigits: min, maximumFractionDigits: max }).format(n);
}

/** The whole amount, e.g. "US$ 3,50". */
export function amountText(a: UsageAmount): string {
  if (!a.currency) return number(a.amount, 0, 2);
  try {
    return new Intl.NumberFormat(locale(), { style: 'currency', currency: a.currency }).format(a.amount);
  } catch {
    return `${a.currency} ${number(a.amount, 2, 2)}`;
  }
}

/** The amount as it fits under a ring, e.g. "$3,50" or "¥1,2k". */
function amountShort(a: UsageAmount): string {
  let symbol = '';
  if (a.currency) {
    try {
      symbol = new Intl.NumberFormat(locale(), { style: 'currency', currency: a.currency, currencyDisplay: 'narrowSymbol' })
        .formatToParts(0).find((p) => p.type === 'currency')?.value ?? '';
    } catch { /* not an ISO code: the number alone */ }
  }
  const n = Math.abs(a.amount);
  if (n >= 999_500) return `${symbol}${number(a.amount / 1e6, 0, 1)}M`;
  if (n >= 999.5) return `${symbol}${number(a.amount / 1e3, 0, n < 99_950 ? 1 : 0)}k`;
  if (n >= 99.95 || !a.currency) return `${symbol}${number(a.amount, 0, n < 10 ? 2 : 0)}`;
  return n < 9.995 ? `${symbol}${number(a.amount, 2, 2)}` : `${symbol}${number(a.amount, 0, 1)}`;
}

const callsText = (calls: number) => tn('boards.quotas.calls', calls);

const cooldownText = (w: WorkerInfo) => 
  t('boards.quotas.pausedUntil', { worker: workerShort(w.name), when: whenAhead(w.circuitOpenUntil!) });

function cardOf(s: IconState): Quota {
  const e = s.entry;
  return {
    id: e.id, name: e.name, short: e.short, mark: e.mark, color: e.color, entry: e,
    cooldowns: s.pausedWorkers.map(cooldownText), paused: s.stopped, forced: s.forced,
  };
}

/** Paused workers without an entry of their own share one card. */
function looseCard(entries: UsageEntry[], now: number): Quota[] {
  const loose = looseWorkers(entries, workers.value, now);
  if (loose.length === 0) return [];
  return [{
    id: 'circuit', name: t('boards.quotas.pausedWorkers'), short: t('boards.quotas.pause'), mark: 'thirdparty', entry: null,
    cooldowns: loose.map(cooldownText), paused: true, forced: false,
  }];
}

/** The sidebar and the rail: the icons the preferences leave visible. */
function ringQuotas(): Quota[] {
  const entries = usage.value ?? [];
  const now = Date.now();
  const states = iconStates(entries, iconPrefs.value, workers.value, now);
  return [...states.filter((s) => s.visible).map(cardOf), ...looseCard(entries, now)];
}

/** The statistics screen: every entry, the stats-only ones too, except those that are off and have nothing to tell. */
function statsQuotas(): Quota[] {
  const entries = usage.value ?? [];
  const now = Date.now();
  const listed = entries.filter((e) => e.active || hasReading(e)).map((e) => ({ ...e, statsOnly: false }));
  const states = iconStates(listed, iconPrefs.value, workers.value, now);
  return [...states.map((s) => ({ ...cardOf(s), forced: false })), ...looseCard(entries, now)];
}

function MarkIcon({ mark, short }: { mark: Mark; short: string }) {
  const common = { x: 14, y: 14, width: 16, height: 16, viewBox: '0 0 24 24', 'aria-hidden': true } as const;
  const line = { fill: 'none', stroke: 'currentColor', 'stroke-width': '2.200', 'stroke-linecap': 'round', 'stroke-linejoin': 'round' } as const;
  switch (mark) {
    case 'gemini':
      return <svg {...common}><path fill="currentColor" d="M12 1c.8 6 5 10.2 11 11-6 .8-10.2 5-11 11-.8-6-5-10.2-11-11C7 11.200 11.200 7 12 1Z" /></svg>;
    case 'money':
      return <svg {...common} {...line}><path d="M12 2v20M17 6.500c-1-1.500-2.700-2-5-2-3 0-5 1.300-5 3.500 0 5 10 2.500 10 7.500 0 2.200-2 3.500-5 3.500-2.300 0-4.200-.7-5.500-2.200" /></svg>;
    case 'codex':
      return <svg {...common} {...line}><path d="M12 2l8.700 5v10L12 22l-8.700-5V7Z M12 7.500l4 2.250v4.500l-4 2.250-4-2.250v-4.500Z" /></svg>;
    case 'openrouter':
      return <svg {...common} {...line}><path d="M2 12h4c4 0 5-6 10-6h5M6 12c4 0 5 6 10 6h5M18 3l3 3-3 3M18 15l3 3-3 3" /></svg>;
    case 'deepseek':
      // A whale's fluke.
      return <svg {...common} {...line}><path d="M12 22v-9M12 13C6 14 2.500 10 2.500 4c6 0 9.500 3 9.500 9ZM12 13c6 1 9.500-3 9.500-9-6 0-9.500 3-9.500 9Z" /></svg>;
    case 'letter':
      return (
        <svg {...common}>
          <text x="12" y="12.500" text-anchor="middle" dominant-baseline="central" font-size="21" font-weight="700" fill="currentColor">
            {(Array.from(short.trim())[0] ?? '?').toLocaleUpperCase(locale())}
          </text>
        </svg>
      );
    default:
      // Claude, and the Claude/GPT group of Antigravity in another colour.
      return <svg {...common} {...line} stroke-width="2.400"><path d="M12 2v20M2 12h20M5 5l14 14M19 5 5 19" /></svg>;
  }
}

function Ring({ q, compact }: { q: Quota; compact?: boolean }) {
  const rings = ringsOf(q);
  // Compact has room for one arc only: the window that blocks first. Without a window, only the track is drawn.
  const arcs = rings.length === 0 ? [null] : compact ? [tightest(rings)] : rings;
  const color = q.color && /^#[0-9a-f]{6}$/i.test(q.color) ? q.color : undefined;
  return (
    <svg class={`ring mark-${q.mark}`} style={color ? { color } : undefined}
      width={compact ? 28 : 40} height={compact ? 28 : 40} viewBox="0 0 44 44" aria-hidden="true">
      {arcs.map((w, i) => {
        const r = i === 0 ? 20 : 15;
        return (
          <g key={i} transform="rotate(-90 22 22)">
            <circle class="ring-track" cx="22" cy="22" r={r} />
            {w && left(w) > 0 && (
              <circle class="ring-arc" cx="22" cy="22" r={r} pathLength={100} stroke-dasharray={`${left(w)} 100`} />
            )}
            {w && normalMark(w) != null && (
              <line class="ring-normal" x1={22 + r - 2} y1="22" x2={22 + r + 1.5} y2="22" transform={`rotate(${normalMark(w)! * 3.6} 22 22)`} />
            )}
          </g>
        );
      })}
      {compact && q.paused
        ? <path class="ring-pause" d="M18 15v14M26 15v14" />
        : <MarkIcon mark={q.mark} short={q.short} />}
    </svg>
  );
}

/** Said when the entry has neither a window nor a balance; null when the pauses already say it. */
function emptyText(q: Quota): string | null {
  const e = q.entry;
  if (!e || hasReading(e)) return null;
  if (q.cooldowns.length > 0) return e.note || null;
  return e.error || e.note || (e.checking ? t('boards.quotas.checking') : t('boards.quotas.unavailable'));
}

function Details({ q, stats }: { q: Quota; stats?: boolean }) {
  const e = q.entry;
  const empty = emptyText(q);
  return (
    <>
      <strong>{q.name}</strong>
      {q.forced && <small>{FORCED_NOTE}</small>}
      {empty && <small>{empty}</small>}
      {q.cooldowns.map((c) => <small key={c} class="left-bad">{c}</small>)}
      {e?.windows.map((w, i) => (
        <div class="usage" key={`${i}:${w.label}`}>
          <div class="foot-line"><span>{w.label}</span><span class={`mono left-${tone(w)}`}>{t('boards.quotas.free', { percent: Math.round(left(w)) })}</span></div>
          <div class="quota-bar">
            <div class="bar" role="meter" aria-label={t('boards.quotas.freeAria', { name: q.name, window: w.label })} aria-valuemin={0} aria-valuemax={100} aria-valuenow={left(w)}>
              <div class={`bar-fill ${tone(w) === 'bad' ? 'full' : tone(w) === 'warn' ? 'warn' : ''}`} style={{ width: `${left(w)}%` }} />
            </div>
            {normalMark(w) != null && <span class="quota-normal" style={{ left: `${normalMark(w)}%` }} aria-hidden="true" />}
          </div>
          {normalDelta(w) != null
            ? <small>{deltaText(normalDelta(w)!)}</small>
            : stats && e.kind === 'subscription' && <small>{t('boards.quotas.noHistory')}</small>}
          {w.detail && <small>{w.detail}</small>}
          {w.resetsAt && <small>{t('boards.quotas.resets', { when: whenAhead(w.resetsAt) })}</small>}
        </div>
      ))}
      {e?.balance && (
        <div class="foot-line"><span>{e.balance.label}</span><span class="mono quota-amount">{amountText(e.balance)}</span></div>
      )}
      {e && e.breakdown.length > 0 && (
        <div class="usage">
          {e.breakdown.map((item, i) => (
            <div class="foot-line" key={`${i}:${item.label}`}>
              <span>{item.label}{item.calls != null && ` (${callsText(item.calls)})`}</span>
              <span class="mono quota-amount">{amountText(item)}</span>
            </div>
          ))}
        </div>
      )}
      {e?.note && (hasReading(e) || (e.error && q.cooldowns.length === 0)) && <small>{e.note}</small>}
      {e?.error && hasReading(e) && <small>{e.fetchedAt ? t('boards.quotas.lastReading', { when: whenLong(e.fetchedAt) }) : ''}{e.error}</small>}
    </>
  );
}

function windowSummary(w: UsageWindow): string {
  const delta = normalDelta(w);
  const extra = [delta != null && deltaText(delta), w.detail, w.resetsAt && t('boards.quotas.resets', { when: whenAhead(w.resetsAt) })].filter(Boolean);
  return [t('boards.quotas.windowFree', { window: w.label, percent: Math.round(left(w)) }), ...extra].join(', ');
}

/** What a screen reader hears: the entry, then each window with its free share and reset, or the balance. */
function summary(q: Quota): string {
  const e = q.entry;
  const parts = (e?.windows ?? []).map(windowSummary);
  if (e?.balance) parts.push(`${e.balance.label} ${amountText(e.balance)}`);
  const empty = emptyText(q);
  if (empty) parts.push(empty);
  parts.push(...q.cooldowns);
  if (q.forced) parts.push(FORCED_NOTE);
  return `${q.name}: ${q.paused ? t('boards.quotas.pausedPrefix') : ''}${parts.join('; ')}`;
}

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
  }, [open, updatePos, q.entry, q.cooldowns.length, q.forced]);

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

  const rings = ringsOf(q);
  const worst = rings.length > 0 ? tightest(rings) : null;
  const balance = q.entry?.balance;
  const delta = worst ? normalDelta(worst) : null;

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
              {q.paused ? t('boards.quotas.pause') : worst ? `${Math.round(left(worst))}%` : balance ? amountShort(balance) : '—'}
            </span>
            <span class="quota-name">{q.short}</span>
            {delta != null && <span class="quota-delta">{deltaShort(delta)}</span>}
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
  const list = ringQuotas();
  if (list.length === 0) return null;
  return (
    <div class={`quotas${compact ? ' compact' : ''}`} role="group" aria-label={t('boards.quotas.group')}>
      {list.map((q) => <QuotaItem key={q.id} q={q} compact={compact} />)}
    </div>
  );
}

/** Whether any window has a normal to compare with. */
export const hasNormal = () => (usage.value ?? []).some((e) => e.windows.some((w) => normalMark(w) != null));

/** The statistics screen: one card per quota, with everything visible. */
export function QuotaCards() {
  return (
    <div class="stats-cols">
      {statsQuotas().map((q) => (
        <div class="card quota-card" key={q.id}>
          <Ring q={q} />
          <div class="quota-detail"><Details q={q} stats /></div>
        </div>
      ))}
    </div>
  );
}
