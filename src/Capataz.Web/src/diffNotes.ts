import { signal } from '@preact/signals';
import { t } from './i18n';
import type { DiffLine } from './types';

// Line comments on a diff, kept per request (job id) until they become an adjustment request.

export interface DiffNote {
  file: string;
  line: number;
  text: string;
  /** The line only exists in the old version, so `line` is its old number. */
  removed?: boolean;
}

export type NoteSpot = Omit<DiffNote, 'text'>;

export const diffNotes = signal<Record<string, DiffNote[] | undefined>>({});

export const sameSpot = (a: NoteSpot, b: NoteSpot) =>
  a.file === b.file && a.line === b.line && !a.removed === !b.removed;

/** Where a comment on this line lives; null for lines without a number (hunk headers, file metadata). */
export function noteSpot(file: string, l: DiffLine): NoteSpot | null {
  const removed = l.k === 'del';
  const line = removed ? l.oldNum : l.newNum;
  if (l.k === 'hunk' || line == null) return null;
  return removed ? { file, line, removed } : { file, line };
}

/** Adds or replaces the comment of a line; an empty text removes it. */
export function setNote(jobId: string, note: DiffNote): void {
  const list = diffNotes.value[jobId] ?? [];
  const text = note.text.trim();
  const at = list.findIndex((n) => sameSpot(n, note));
  if (!text && at < 0) return;
  const next = [...list];
  if (!text) next.splice(at, 1);
  else if (at < 0) next.push({ ...note, text });
  else next[at] = { ...note, text };
  diffNotes.value = { ...diffNotes.value, [jobId]: next };
}

export function clearNotes(jobId: string): void {
  if (!diffNotes.value[jobId]) return;
  const { [jobId]: _, ...rest } = diffNotes.value;
  diffNotes.value = rest;
}

/** The adjustment request made of the comments, ordered by file and line. */
export function followUpText(notes: readonly DiffNote[]): string {
  if (!notes.length) return '';
  const items = [...notes]
    .sort((a, b) => a.file.localeCompare(b.file) || a.line - b.line || Number(!!b.removed) - Number(!!a.removed))
    .map((n) => t(n.removed ? 'session.diffNotes.removedLine' : 'session.diffNotes.line',
      { file: n.file, line: n.line, text: n.text.trim().replace(/\r?\n/g, '\n  ') }));
  return t('session.diffNotes.request', { items: items.join('\n') });
}

/** Puts the request after whatever is already typed, never over it. */
export function appendToDraft(current: string, request: string): string {
  if (!request) return current;
  const typed = current.trimEnd();
  return typed ? `${typed}\n\n${request}` : request;
}
