import { api, getJson, sendJson } from './api';
import type { JobEvent, MemoryInjectedItem, MemoryItem, MemoryStatus } from './types';

export const MEMORY_STATUSES: MemoryStatus[] = ['candidate', 'active', 'superseded', 'rejected'];

/** Candidates first (they wait for a decision), then by status; inside one, the most recently confirmed first. */
export function sortMemories(list: MemoryItem[]): MemoryItem[] {
  const when = (m: MemoryItem) => Date.parse(m.lastConfirmedAt ?? m.createdAt) || 0;
  return [...list].sort((a, b) =>
    MEMORY_STATUSES.indexOf(a.status) - MEMORY_STATUSES.indexOf(b.status) || when(b) - when(a) || b.id - a.id);
}

/** The memories of the project and of its repository, each once. With neither, nothing is asked. */
export async function loadMemories(repoPath?: string | null, workspaceId?: string | null): Promise<MemoryItem[]> {
  // The server combines the two filters, so each scope is asked on its own.
  const scopes: [string, string][] = [];
  if (repoPath) scopes.push(['repoPath', repoPath]);
  if (workspaceId) scopes.push(['workspaceId', workspaceId]);
  const lists = await Promise.all(scopes.map(([key, value]) =>
    getJson<MemoryItem[]>(`/memory?${key}=${encodeURIComponent(value)}`)));
  return sortMemories([...new Map(lists.flat().map((m) => [m.id, m])).values()]);
}

export async function approveMemory(id: number): Promise<void> {
  await sendJson('POST', `/memory/${id}/approve`);
}

export async function rejectMemory(id: number): Promise<void> {
  await sendJson('POST', `/memory/${id}/reject`);
}

export async function editMemory(id: number, text: string): Promise<void> {
  await sendJson('PUT', `/memory/${id}`, { text });
}

export async function deleteMemory(id: number): Promise<void> {
  await api(`/memory/${id}`, { method: 'DELETE' });
}

/** Paths a memory is about: its files and the ones it cites. */
export function memoryFiles(m: MemoryItem): string[] {
  return [...new Set([...(m.files ?? []), ...(m.citations ?? []).map((c) => c.path)])];
}

/** What went into the prompts of a request, from its `memory.injected` events. */
export function injectedMemories(events: JobEvent[]): { items: (MemoryInjectedItem & { repair: boolean })[]; heldOut: boolean } {
  const given = events.filter((e) => e.type === 'memory.injected');
  return {
    items: given.flatMap((e) => ((e.payload.items ?? []) as MemoryInjectedItem[])
      .map((i) => ({ ...i, repair: e.payload.target === 'repair' }))),
    heldOut: given.some((e) => !!e.payload.heldOut),
  };
}
