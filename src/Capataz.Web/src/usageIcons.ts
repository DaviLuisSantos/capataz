// Which usage icons are shown, and in which order. Preferences are saved in localStorage.
import { signal } from '@preact/signals';
import type { UsageEntry, WorkerInfo } from './types';

export type IconMode = 'auto' | 'always' | 'never';
export interface IconPrefs { order: string[]; modes: Record<string, IconMode> }

const KEY = 'capataz.usageIcons';
const lsGet = (k: string) => { try { return localStorage.getItem(k); } catch { return null; } };
const lsSet = (k: string, v: string) => { try { localStorage.setItem(k, v); } catch { /* private mode */ } };

export function parseIconPrefs(raw: string | null): IconPrefs {
  try {
    const value: unknown = JSON.parse(raw ?? '');
    if (!value || typeof value !== 'object' || Array.isArray(value)) return { order: [], modes: {} };
    const { order, modes } = value as { order?: unknown; modes?: unknown };
    return {
      order: Array.isArray(order) ? [...new Set(order.filter((id): id is string => typeof id === 'string'))] : [],
      modes: modes && typeof modes === 'object' && !Array.isArray(modes)
        ? Object.fromEntries(Object.entries(modes).filter((e): e is [string, IconMode] => e[1] === 'always' || e[1] === 'never'))
        : {},
    };
  } catch {
    return { order: [], modes: {} };
  }
}

export const iconPrefs = signal<IconPrefs>(parseIconPrefs(lsGet(KEY)));

function save(prefs: IconPrefs): void {
  iconPrefs.value = prefs;
  lsSet(KEY, JSON.stringify(prefs));
}

export function setIconMode(id: string, mode: IconMode): void {
  const modes = { ...iconPrefs.value.modes };
  if (mode === 'auto') delete modes[id];
  else modes[id] = mode;
  save({ ...iconPrefs.value, modes });
}

/** `ids` is the order on screen; the whole order is saved. */
export function moveIcon(id: string, delta: -1 | 1, ids: string[]): void {
  const from = ids.indexOf(id);
  const to = from + delta;
  if (from < 0 || to < 0 || to >= ids.length) return;
  const order = [...ids];
  [order[from], order[to]] = [order[to], order[from]];
  save({ ...iconPrefs.value, order });
}

export function resetIcons(): void {
  save({ order: [], modes: {} });
}

/** Saved ids first, in the saved order; new entries follow in the server order. */
export function orderEntries(entries: UsageEntry[], prefs: IconPrefs): UsageEntry[] {
  const rank = new Map(prefs.order.map((id, i) => [id, i]));
  const at = (e: UsageEntry) => rank.get(e.id) ?? prefs.order.length;
  return [...entries].sort((a, b) => at(a) - at(b));
}

export function hasReading(e: UsageEntry): boolean {
  return e.windows.length > 0 || e.balance != null;
}

export function isSpent(e: UsageEntry): boolean {
  return e.blocked || e.windows.some((w) => w.ring && w.usedPercent >= 100);
}

export function pausedWorkers(workers: WorkerInfo[], now: number): WorkerInfo[] {
  return workers.filter((w) => !!w.circuitOpenUntil && Date.parse(w.circuitOpenUntil) > now);
}

export interface IconState { entry: UsageEntry; mode: IconMode; pausedWorkers: WorkerInfo[]; stopped: boolean; visible: boolean; forced: boolean }

export function iconStates(entries: UsageEntry[], prefs: IconPrefs, workers: WorkerInfo[], now: number): IconState[] {
  const paused = pausedWorkers(workers, now);
  return orderEntries(entries.filter((e) => !e.statsOnly), prefs).map((entry) => {
    const mode = prefs.modes[entry.id] ?? 'auto';
    const own = paused.filter((w) => entry.workers.includes(w.name));
    const stopped = isSpent(entry)
      || (entry.workers.length > 0 && entry.workers.every((name) => own.some((w) => w.name === name)));
    const shown = mode === 'always' || (mode === 'auto' && entry.active && hasReading(entry));
    const forced = !shown && entry.active && stopped;
    return { entry, mode, pausedWorkers: own, stopped, visible: shown || forced, forced };
  });
}

/** Paused workers that no icon entry owns. */
export function looseWorkers(entries: UsageEntry[], workers: WorkerInfo[], now: number): WorkerInfo[] {
  const owned = new Set(entries.filter((e) => !e.statsOnly).flatMap((e) => e.workers));
  return pausedWorkers(workers, now).filter((w) => !owned.has(w.name));
}
