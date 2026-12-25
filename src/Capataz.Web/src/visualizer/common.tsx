// What the drawings of the agents share: the props, the tone of a state, the words and the mark of an agent.
import type { RefObject } from 'preact';
import { useEffect, useLayoutEffect, useState } from 'preact/hooks';
import { STATE_LABEL, agentName, agentWho, swapText, type AgentRow, type AgentState } from '../agents';
import { dur } from '../fmt';
import { ProviderMark } from '../ProviderMark';
import { Icon } from '../ui';

export interface VisualProps {
  rows: AgentRow[];
  selected: string | null;
  /** Called with the agent clicked; the parent decides whether it selects or clears. */
  onSelect: (id: string) => void;
  /** When set, agents out of it are dimmed. */
  lit?: ReadonlySet<string> | null;
  onHover?: (id: string | null) => void;
}

export type AgentTone = 'run' | 'ok' | 'wait' | 'bad' | 'idle';

export function toneOf(r: AgentRow): AgentTone {
  if (r.needsYou) return 'wait';
  if (r.active || r.state === 'verifying') return 'run';
  if (r.state === 'done') return 'ok';
  if (r.state === 'failed') return 'bad';
  // Swapped and standing still, or waiting for something it can name, as a quota.
  if (r.state === 'swapped' || (r.state === 'waiting' && r.action)) return 'wait';
  return 'idle';
}

/** Nothing else is expected from it, so the work goes on to who waits for it. */
export const passed = (r: AgentRow | undefined): boolean => r?.state === 'done' || r?.state === 'skipped';

export function describe(r: AgentRow): string[] {
  return [
    `${agentName(r)}: ${r.title}`,
    agentWho(r),
    [STATE_LABEL[r.state], r.durationMs != null && !r.active ? dur(r.durationMs) : ''].filter(Boolean).join(' '),
    r.action,
    r.detail ?? '',
    r.swap ? swapText(r.swap) : '',
  ].filter(Boolean);
}

/** The sign on the corner of a mark, so the state does not depend on its colour. Waiting and running are told by the ring. */
const SIGN: Partial<Record<AgentState, string>> = {
  done: 'M5 13l5 5L19 7',
  failed: 'M6 6l12 12M18 6 6 18',
  skipped: 'M5 12h14',
  verifying: 'M10 4a6 6 0 1 0 0 12 6 6 0 0 0 0-12ZM15 15l5 5',
};

export function AgentMark({ row, size = 24 }: { row: AgentRow; size?: number }) {
  const sign = SIGN[row.state];
  const icon = Math.round((size * 13) / 24);
  return (
    <span class={`agent-mark s-${row.state}${row.active ? ' is-active' : ''}`} aria-hidden="true">
      {row.swap && <span class="agent-old"><ProviderMark worker={row.swap.from.provider} size={icon - 1} /></span>}
      {/* At the default size the stylesheet decides, which the compact map narrows. */}
      <span class="agent-ring" style={size === 24 ? undefined : { width: `${size}px`, height: `${size}px` }}>
        {row.provider ? <ProviderMark worker={row.provider} size={icon} />
          : <Icon name={row.role === 'tests' ? 'flask' : row.role === 'critic' ? 'eye' : 'spark'} size={icon} />}
        {sign && (
          <svg class="agent-sign" viewBox="0 0 24 24"><path d={sign} /></svg>
        )}
      </span>
    </span>
  );
}

/** The current time, renewed every second only while `active`. */
export function useNow(active: boolean): number {
  const [, setTick] = useState(0);
  useEffect(() => {
    if (!active) return;
    const timer = setInterval(() => setTick((n) => n + 1), 1000);
    return () => clearInterval(timer);
  }, [active]);
  return Date.now();
}

/** The width of an element, followed as it changes; 0 before it is measured. */
export function useWidth(ref: RefObject<HTMLElement>): number {
  const [width, setWidth] = useState(0);
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    setWidth(el.clientWidth);
    const watch = new ResizeObserver(() => setWidth(el.clientWidth));
    watch.observe(el);
    return () => watch.disconnect();
  }, [ref.current]);
  return width;
}
