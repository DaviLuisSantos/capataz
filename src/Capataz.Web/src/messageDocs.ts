// Pure helpers for attachments, conversation export and document-like answers.
import { locale, t } from './i18n';

export interface Attachment { name: string; text: string }

export const ATTACH_EXT: readonly string[] = [
  '.md', '.txt', '.json', '.yaml', '.yml', '.csv', '.xml', '.sql', '.cs', '.ts', '.tsx', '.js', '.py', '.css', '.html',
];

/** Sum of all attachments, in characters. */
export const ATTACH_LIMIT = 40_000;

const TITLE_LIMIT = 60;
const DOC_MIN_CHARS = 1_200;
const DOC_MIN_HEADINGS = 2;

function extension(name: string): string {
  const dot = name.lastIndexOf('.');
  return dot < 0 ? '' : name.slice(dot).toLowerCase();
}

/** Returns why the file is refused, or null when it can be attached. */
export function canAttach(name: string, text: string): string | null {
  if (!ATTACH_EXT.includes(extension(name))) return t('session.docs.refusedType', { name });
  if (!text.trim()) return t('session.docs.empty', { name });
  // NUL, other control characters or replacement characters mean it was not text.
  if (/[\u0000-\u0008\u000E-\u001A\u001C-\u001F�]/.test(text)) return t('session.docs.notText', { name });
  if (text.length > ATTACH_LIMIT) {
    return t('session.docs.tooBig', { limit: ATTACH_LIMIT.toLocaleString(locale()), name });
  }
  return null;
}

/** Appends each attachment inside a code fence longer than any fence in its content. */
export function withAttachments(prompt: string, list: Attachment[]): string {
  if (list.length === 0) return prompt;
  const blocks = list.map(({ name, text }) => {
    const longest = Math.max(0, ...(text.match(/`+/g) ?? []).map((run) => run.length));
    const fence = '`'.repeat(Math.max(3, longest + 1));
    const body = text.endsWith('\n') ? text : `${text}\n`;
    return `${t('session.docs.attachment', { name })}\n\n${fence}${extension(name).slice(1)}\n${body}${fence}`;
  });
  return [prompt, ...blocks].filter(Boolean).join('\n\n');
}

/** Splits Markdown into the lines outside code fences and the fence left open at the end, if any. */
function scan(markdown: string): { outside: string[]; open: string | null } {
  const outside: string[] = [];
  let open: string | null = null;
  for (const line of markdown.split(/\r?\n/)) {
    if (open) {
      const close = /^ {0,3}(`{3,}|~{3,})\s*$/.exec(line)?.[1];
      if (close && close[0] === open[0] && close.length >= open.length) open = null;
      continue;
    }
    const start = /^ {0,3}(`{3,}(?=[^`]*$)|~{3,})/.exec(line)?.[1];
    if (start) open = start;
    else outside.push(line);
  }
  return { outside, open };
}

// An unterminated fence would swallow everything that follows it in the export.
function closed(markdown: string): string {
  const text = markdown.trim();
  const { open } = scan(text);
  return open ? `${text}\n${open}` : text;
}

function formatDate(at: string): string {
  const date = new Date(at);
  return Number.isNaN(date.getTime()) ? at : date.toLocaleString(locale());
}

export function exportThread(thread: {
  title: string;
  project?: string;
  turns: { prompt: string; answer: string; at: string }[];
}): string {
  const parts = [`# ${thread.title}`];
  if (thread.project) parts.push(t('session.docs.project', { name: thread.project }));
  thread.turns.forEach((turn, i) => {
    if (i > 0) parts.push('---');
    parts.push(`**${t('session.docs.request')}** (${formatDate(turn.at)})`, closed(turn.prompt));
    if (turn.answer.trim()) parts.push(`**${t('session.docs.answer')}**`, closed(turn.answer));
  });
  return `${parts.join('\n\n')}\n`;
}

const HEADING = /^ {0,3}#{1,6}[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*$/;

export function suggestTitle(answer: string): string {
  const { outside } = scan(answer);
  const heading = outside.map((line) => HEADING.exec(line)?.[1]).find(Boolean);
  const raw = heading ?? outside.find((line) => /[\p{L}\p{N}]/u.test(line)) ?? '';
  const title = raw
    .replace(/^\s*(?:>\s*|[-*+]\s+|\d+[.)]\s+)+/, '')
    .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/[*`~]+|__/g, '')
    .trim();
  if (!title) return t('session.docs.document');
  return title.length > TITLE_LIMIT ? `${title.slice(0, TITLE_LIMIT - 1).trimEnd()}…` : title;
}

export function isDocument(answer: string): boolean {
  return answer.length >= DOC_MIN_CHARS
    && scan(answer).outside.filter((line) => HEADING.test(line)).length >= DOC_MIN_HEADINGS;
}
