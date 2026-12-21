import { signal, type Signal } from '@preact/signals';
import { t } from './i18n';

// The document beside a conversation, one per pane (keyed by the pane key). No I/O here: the calls come in `DocIo`.

/** Where a document lives in a project once saved; `hash` is the SHA-256 the server last gave for its text. */
export interface DocFile { workspaceId: string; itemId: string; hash?: string }

export interface DocState {
  name: string;
  /** What is shown and edited. */
  text: string;
  /** The text last read from or written to the project (or the answer it came from). */
  base: string;
  file?: DocFile;
  /** The project file changed since it was read: saving over it is refused. */
  conflict?: boolean;
}

export type PutResult = { ok: true; hash: string } | { ok: false; conflict: boolean; error: string };

export interface DocIo {
  put(workspaceId: string, itemId: string, content: string, expectedHash: string): Promise<PutResult>;
  upload(workspaceId: string, name: string, content: string): Promise<{ id: string } | null>;
  read(workspaceId: string, itemId: string): Promise<{ content: string; hash?: string } | null>;
}

export type SaveResult = 'saved' | 'conflict' | 'error' | 'no-project';

export const docs: Signal<Record<string, DocState | undefined>> = signal<Record<string, DocState | undefined>>({});

const patch = (k: string, change: Partial<DocState>) => {
  const d = docs.value[k];
  if (d) docs.value = { ...docs.value, [k]: { ...d, ...change } };
};

/** A file name for a title: no accents, lower case, dashes, `.md`. */
export function docName(title: string): string {
  const slug = title.normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase()
    .replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 60).replace(/-+$/, '');
  return `${slug || t('session.docState.defaultName')}.md`;
}

/** The name of a copy: `plano.md` becomes `plano-2.md`, `plano-2.md` becomes `plano-3.md`. */
export function copyName(name: string): string {
  const m = /^(.*?)(?:-(\d+))?(\.[^.]+)?$/.exec(name);
  const stem = m?.[1] || t('session.docState.defaultName');
  const n = m?.[2] ? Number(m[2]) + 1 : 2;
  return `${stem}-${n}${m?.[3] ?? '.md'}`;
}

/** Edits that would be lost by closing or replacing the document. */
export function isDirty(d: DocState | null | undefined): boolean {
  return !!d && d.text !== d.base;
}

/** What "Implementar aqui" and "Em nova sessão" put in the composer: only the document. */
export function implementPrompt(d: Pick<DocState, 'name' | 'text'>): string {
  return t('session.docState.implement', { name: d.name, text: d.text.trim() });
}

export function openDoc(k: string, d: { name: string; text: string; file?: DocFile }): void {
  docs.value = { ...docs.value, [k]: { name: d.name, text: d.text, base: d.text, ...(d.file ? { file: d.file } : {}) } };
}

export function setDocText(k: string, text: string): void {
  patch(k, { text });
}

export function closeDoc(k: string): void {
  if (!docs.value[k]) return;
  const { [k]: _, ...rest } = docs.value;
  docs.value = rest;
}

/** A draft becomes a session: its document follows the new key. */
export function moveDoc(from: string, to: string): void {
  const d = docs.value[from];
  if (from === to || !d) return;
  const { [from]: _, ...rest } = docs.value;
  docs.value = { ...rest, [to]: d };
}

/**
 * Saves the document: over its project file with the hash last seen, or as a new file of `workspaceId` the first
 * time. A file changed meanwhile is never overwritten: the document is marked in conflict and nothing is written.
 */
export async function saveDoc(k: string, io: DocIo, workspaceId?: string | null): Promise<SaveResult> {
  const d = docs.value[k];
  if (!d) return 'error';
  const sent = d.text;

  if (d.file) {
    const { workspaceId: ws, itemId } = d.file;
    let hash = d.file.hash;
    if (!hash) {
      // The hash was not known after creating the file: take it only if the file still has what was written.
      const now = await io.read(ws, itemId).catch(() => null);
      if (!now?.hash) return 'error';
      if (now.content !== d.base) { patch(k, { conflict: true }); return 'conflict'; }
      hash = now.hash;
    }
    const res = await io.put(ws, itemId, sent, hash).catch((e: Error): PutResult => ({ ok: false, conflict: false, error: e.message }));
    if (!res.ok) {
      if (res.conflict) patch(k, { conflict: true });
      return res.conflict ? 'conflict' : 'error';
    }
    // What was typed while saving stays as an edit.
    patch(k, { base: sent, file: { workspaceId: ws, itemId, hash: res.hash }, conflict: false });
    return 'saved';
  }

  if (!workspaceId) return 'no-project';
  const created = await io.upload(workspaceId, d.name, sent).catch(() => null);
  if (!created) return 'error';
  const read = await io.read(workspaceId, created.id).catch(() => null);
  patch(k, { base: sent, file: { workspaceId, itemId: created.id, hash: read?.hash }, conflict: false });
  return 'saved';
}

/** Takes the project's version of the file, dropping the local edits. */
export async function reloadDoc(k: string, io: DocIo): Promise<boolean> {
  const d = docs.value[k];
  if (!d?.file) return false;
  const now = await io.read(d.file.workspaceId, d.file.itemId).catch(() => null);
  if (!now) return false;
  patch(k, { text: now.content, base: now.content, file: { ...d.file, hash: now.hash }, conflict: false });
  return true;
}

/** Keeps the local text as another file of the same project, leaving the changed one alone. */
export async function saveDocAsNew(k: string, io: DocIo): Promise<SaveResult> {
  const d = docs.value[k];
  if (!d?.file) return 'error';
  const ws = d.file.workspaceId;
  const prev = d;
  docs.value = { ...docs.value, [k]: { name: copyName(d.name), text: d.text, base: d.base } };
  const res = await saveDoc(k, io, ws);
  // A copy that could not be written leaves the document as it was, conflict included.
  if (res !== 'saved') docs.value = { ...docs.value, [k]: { ...prev, text: docs.value[k]?.text ?? prev.text } };
  return res;
}
