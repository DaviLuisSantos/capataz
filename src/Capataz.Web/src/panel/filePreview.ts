import { Marked } from 'marked';
import { t } from '../i18n';
import type { Artifact } from './previewState';

// How the Preview tab reads the text files of a job. A model wrote them: nothing here is HTML except markdownPreview, whose
// result still goes through safeHtml.

/** What the browser reads of a file and puts on screen; the rest is a download away. */
export const MAX_BYTES = 512 * 1024;
export const MAX_CHARS = 100_000;
/** Longer Markdown is shown as text: some patterns take the parser a time that grows with the square of the length. */
export const MAX_MARKDOWN = 20_000;
/** The same for Markdown with more runs of `*`, `_` or `~`: each one that closes nothing is compared with all the others. */
export const MAX_EMPHASIS = 3_000;
export const MAX_ROWS = 500;
export const MAX_COLUMNS = 50;
export const MAX_CELL = 1_000;

export type TextKind = 'markdown' | 'table' | 'json' | 'text';

const KIND_OF: Record<string, TextKind> = { md: 'markdown', csv: 'table', tsv: 'table', json: 'json', txt: 'text' };

/** The view of a text file, by its extension (the server cannot tell text from its first bytes); null = only a download. */
export function textKind(name: string): TextKind | null {
  return KIND_OF[name.slice(name.lastIndexOf('.') + 1).toLowerCase()] ?? null;
}

/** UTF-8 as text, without the byte order mark. `cut` drops the character the limit left in half. */
export function decodeText(bytes: ArrayBuffer | Uint8Array, cut = false): string {
  return new TextDecoder('utf-8').decode(bytes, { stream: cut });
}

export interface LoadedText { text: string; cut: boolean }

/** The beginning of a file, up to MAX_BYTES. */
export async function readText(a: Pick<Artifact, 'size'>, url: string, get: typeof fetch = fetch): Promise<LoadedText> {
  const cut = a.size > MAX_BYTES;
  const r = await get(url, cut ? { headers: { Range: `bytes=0-${MAX_BYTES - 1}` } } : undefined);
  if (!r.ok) throw new Error(`HTTP ${r.status}`);
  return { text: decodeText(new Uint8Array(await r.arrayBuffer()).subarray(0, MAX_BYTES), cut), cut };
}

/** The first `max` characters, never half of a surrogate pair. */
export function firstChars(text: string, max: number): string {
  if (text.length <= max) return text;
  const last = text.charCodeAt(max - 1);
  return text.slice(0, last >= 0xd800 && last < 0xdc00 ? max - 1 : max);
}

const esc = (s: string) => s.replace(/[&<>"']/g, (c) => `&#${c.charCodeAt(0)};`);

const files = new Marked({
  gfm: true,
  renderer: {
    // Tags the file has are shown as text.
    html: ({ text, block }) => (block ? `<p>${esc(text)}</p>` : esc(text)),
    // By default marked leaves the text between two raw tags as it is; entities stay entities.
    text(token) {
      return 'tokens' in token && token.tokens ? this.parser.parseInline(token.tokens)
        : token.text.replace(/&(?!#?\w+;)|[<>"']/g, esc);
    },
    // An address loaded by itself tells its owner that the file was opened, and may carry data out.
    image: ({ text }) => `<em>${esc(t('job.previewTab.image', { alt: text }))}</em>`,
    link({ href, tokens }) {
      const label = this.parser.parseInline(tokens);
      return /^https?:\/\//i.test(href) ? `<a href="${esc(href)}">${label}</a>` : label;
    },
  },
});

/**
 * Markdown as HTML with no tag, image or unsafe link of the file's own; null when it is too long, has too many emphasis marks
 * or is nested too deep for the parser. Pass it through safeHtml before showing it.
 */
export function markdownPreview(text: string): string | null {
  if (text.length > MAX_MARKDOWN || (text.match(/([*_~])\1*/g)?.length ?? 0) > MAX_EMPHASIS) return null;
  try {
    return files.parse(text, { async: false });
  } catch {
    return null;
  }
}

export interface Table { header: string[]; rows: string[][]; moreRows: boolean; moreColumns: boolean; cutCells: boolean }

/** The first `max` records of a delimited text; a delimiter or a line break inside quotes belongs to the value. */
function records(text: string, delimiter: string, max: number): { rows: string[][]; more: boolean } {
  const rows: string[][] = [];
  let row: string[] = [];
  let at = 0;
  while (at < text.length) {
    if (rows.length === max) return { rows, more: true };
    let value = '';
    if (text[at] === '"') {
      for (at++; at < text.length;) {
        const end = text.indexOf('"', at);
        value += text.slice(at, end < 0 ? text.length : end);
        at = end < 0 ? text.length : end + 1;
        if (text[at] !== '"' || end < 0) break;
        value += '"';
        at++;
      }
    }
    const from = at;
    while (at < text.length && text[at] !== delimiter && text[at] !== '\n' && text[at] !== '\r') at++;
    row.push(value + text.slice(from, at));
    if (text[at] === delimiter) {
      at++;
      if (at < text.length) continue;
      row.push('');
    } else {
      at += text[at] === '\r' && text[at + 1] === '\n' ? 2 : 1;
    }
    if (row.length > 1 || row[0]) rows.push(row);
    row = [];
  }
  return { rows, more: false };
}

/** The delimiter that gives most of the first rows the columns of the header; among equals, the one with more columns. */
function delimiterOf(text: string): string {
  let best = { delimiter: ',', same: 0, columns: 1 };
  for (const delimiter of [',', ';', '\t', '|']) {
    const { rows } = records(text, delimiter, 50);
    const columns = rows[0]?.length ?? 0;
    if (columns < 2) continue;
    const same = rows.filter((r) => r.length === columns).length;
    if (same > best.same || (same === best.same && columns > best.columns)) best = { delimiter, same, columns };
  }
  return best.delimiter;
}

/** A CSV as a table, bounded in rows, columns and length of each value. `cut` drops the last record: it may be only a part. */
export function parseTable(source: string, cut = false): Table {
  let text = source.replace(/^\uFEFF/, '');
  // Excel's own way of naming the delimiter.
  const named = /^"?sep=([,;|\t])"?\r?\n/i.exec(text);
  if (named) text = text.slice(named[0].length);
  const { rows: all, more } = records(text, named?.[1] ?? delimiterOf(text), MAX_ROWS + 1);
  if (cut && !more && all.length > 1) all.pop();
  let cutCells = false;
  const moreColumns = all.some((r) => r.length > MAX_COLUMNS);
  const rows = all.map((r) => r.slice(0, MAX_COLUMNS).map((value) => {
    if (value.length <= MAX_CELL) return value;
    cutCells = true;
    return `${firstChars(value, MAX_CELL)}…`;
  }));
  return { header: rows[0] ?? [], rows: rows.slice(1), moreRows: more || cut, moreColumns, cutCells };
}

/**
 * JSON with one item per line, up to a little over `max` characters; null when it is not valid. Only the spaces change: read and
 * written again, a long number would lose digits and a repeated key would disappear.
 */
export function formatJson(source: string, max = MAX_CHARS): string | null {
  const text = source.replace(/^\uFEFF/, '');
  try {
    JSON.parse(text);
  } catch {
    return null;
  }
  let out = '';
  let depth = 0;
  const line = () => `\n${'  '.repeat(Math.min(depth, 50))}`;
  const tokens = text.match(/"(?:[^"\\]|\\.)*"|[{}[\],:]|[^\s"{}[\],:]+/g) ?? [];
  for (let i = 0; i < tokens.length && out.length <= max; i++) {
    const token = tokens[i];
    if (token === '{' || token === '[') {
      if (tokens[i + 1] === '}' || tokens[i + 1] === ']') out += token + tokens[++i];
      else { depth++; out += token + line(); }
    } else if (token === '}' || token === ']') { depth--; out += line() + token; }
    else if (token === ',') out += token + line();
    else out += token === ':' ? ': ' : token;
  }
  return out;
}
