// What the screen remembers about the drawings of the agents, and the sentences that sum them up.
import { signal } from '@preact/signals';
import { isOver, type AgentRow } from '../agents';
import { dur } from '../fmt';
import { t, tn } from '../i18n';
import type { JobState } from '../types';

export type AgentView = 'graph' | 'thread';

const FITS_KEY = 'capataz.agentView';
const TIGHT_KEY = 'capataz.agentViewTight';

const stored = (key: string, fallback: AgentView): AgentView => {
  try {
    const v = localStorage.getItem(key);
    return v === 'graph' || v === 'thread' ? v : fallback;
  } catch { return fallback; }
};

/** The choice of the user, one for when the graph fits and one for when it does not. Defaults: graph, thread. */
export const viewChoice = signal<{ fits: AgentView; tight: AgentView }>({
  fits: stored(FITS_KEY, 'graph'),
  tight: stored(TIGHT_KEY, 'thread'),
});

export function setViewChoice(fits: boolean, view: AgentView): void {
  viewChoice.value = { ...viewChoice.value, [fits ? 'fits' : 'tight']: view };
  try { localStorage.setItem(fits ? FITS_KEY : TIGHT_KEY, view); } catch { /* private mode */ }
}

export const MAX_PARTS = 8;

export const tooMany = (rows: AgentRow[]): boolean => rows.filter((r) => r.role === 'worker').length > MAX_PARTS;

/** E.g. "8 agentes, 4 provedores, 3m31s". The tests are not an agent. */
export const summary = (rows: AgentRow[], durationMs: number): string => {
  const agents = rows.filter((r) => r.role !== 'tests');
  const providers = new Set(agents.flatMap((r) => (r.provider ? [r.provider.toLowerCase()] : [])));
  return t('shell.agentMap.summary', {
    agents: tn('shell.agentMap.agents', agents.length),
    providers: tn('shell.agentMap.providers', providers.size),
    time: dur(durationMs),
  });
};

/** How many work; with nobody working, who the request waits for, or the user before a quota. */
export const headline = (rows: AgentRow[]): string => {
  const working = rows.filter((r) => !r.needsYou && (r.active || r.state === 'verifying')).length;
  if (working > 0) return tn('shell.agentMap.working', working);
  const held = rows.find((r) => r.needsYou && r.action) ?? rows.find((r) => r.state !== 'done' && r.state !== 'failed' && r.action);
  if (held) return held.action;
  return t(rows.some((r) => r.role !== 'scout' && r.startedAt) ? 'shell.agentMap.between' : 'shell.agentMap.opening');
};

/** What the drawing is called: the sum of a request that ended, or what it is doing. */
export const titleOf = (job: JobState, rows: AgentRow[]): string =>
  isOver(job) ? summary(rows, job.durationMs) : headline(rows);

/** E.g. "2 de 6 prontos", explorers aside; empty while there are no parts. */
export const progress = (rows: AgentRow[]): string => {
  if (!rows.some((r) => r.role === 'worker')) return '';
  const counted = rows.filter((r) => r.role !== 'scout');
  return t('shell.agentMap.count', { done: counted.filter((r) => r.state === 'done').length, total: counted.length });
};

/** Whether the visual of a request is on screen, by `${paneKey}:${jobId}`. */
export const visualInView = signal<Record<string, boolean>>({});

/** Null forgets the request. */
export function setVisualInView(k: string, jobId: string, value: boolean | null): void {
  const key = `${k}:${jobId}`;
  const current = visualInView.peek();
  if (value === null ? !(key in current) : current[key] === value) return;
  const next = { ...current };
  if (value === null) delete next[key];
  else next[key] = value;
  visualInView.value = next;
}

/** Panes whose orbit covers the conversation. */
export const bigOrbit = signal<Record<string, boolean>>({});

export function setBigOrbit(k: string, on: boolean): void {
  const current = bigOrbit.peek();
  if (!!current[k] === on) return;
  const next = { ...current };
  if (on) next[k] = true;
  else delete next[k];
  bigOrbit.value = next;
}
