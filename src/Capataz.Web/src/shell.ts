// State of the app shell (session list and zen mode). All saved in localStorage, except zen.
import { signal } from '@preact/signals';

const lsGet = (k: string) => { try { return localStorage.getItem(k); } catch { return null; } };
const lsSet = (k: string, v: string) => { try { localStorage.setItem(k, v); } catch { /* private mode */ } };

function readFolded(saved: string | null): Record<string, boolean> {
  try {
    const value: unknown = JSON.parse(saved || '{}');
    if (!value || typeof value !== 'object' || Array.isArray(value)) return {};
    return Object.fromEntries(Object.entries(value).filter((e): e is [string, boolean] => typeof e[1] === 'boolean'));
  } catch {
    return {};
  }
}

export const listMode = signal<'state' | 'project'>(lsGet('capataz.listMode') === 'project' ? 'project' : 'state');
export function setListMode(m: 'state' | 'project'): void {
  listMode.value = m;
  lsSet('capataz.listMode', m);
}

export const listDetails = signal<boolean>(lsGet('capataz.listDetails') === 'true');
export function setListDetails(v: boolean): void {
  listDetails.value = v;
  lsSet('capataz.listDetails', String(v));
}

export const foldedGroups = signal<Record<string, boolean>>(readFolded(lsGet('capataz.foldedGroups')));
export function toggleGroup(id: string): void {
  foldedGroups.value = { ...foldedGroups.value, [id]: !foldedGroups.value[id] };
  lsSet('capataz.foldedGroups', JSON.stringify(foldedGroups.value));
}

export const zen = signal(false);
export function toggleZen(): void {
  zen.value = !zen.value;
}
