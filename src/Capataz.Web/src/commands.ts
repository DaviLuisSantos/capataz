/** Slash commands that still make sense in a chat: the rest are pipeline (plan, merge, diff, ...). */
export const CHAT_COMMANDS: ReadonlySet<string> = new Set(['novo', 'separar', 'cancelar', 'corrigir']);

/** The commands to offer in chat mode: only the conversational ones. */
export function filterChatCommands<T extends { name: string }>(cmds: readonly T[]): T[] {
  return cmds.filter((c) => CHAT_COMMANDS.has(c.name));
}

/** The commands of a session: without a folder only the conversational ones, with a folder all of them. */
export function sessionCommands<T extends { name: string }>(cmds: readonly T[], hasFolder: boolean): T[] {
  return hasFolder ? [...cmds] : filterChatCommands(cmds);
}

export type ParsedInput =
  | { kind: 'prompt'; text: string }
  | { kind: 'command'; name: string; arg: string }
  | { kind: 'unknown'; name: string };

/**
 * Decides what the text in the box means. Only a known command, or something that looks like a
 * mistyped command, is treated as one; paths such as /api/users and ordinary prompts that happen
 * to start with a slash stay prompts.
 */
export function parseInput(text: string, names: readonly string[]): ParsedInput {
  const t = text.trim();
  if (!t.startsWith('/')) return { kind: 'prompt', text: t };
  const m = /^\/(\S*)(?:\s+([\s\S]*))?$/.exec(t);
  const term = (m?.[1] ?? '').toLowerCase();
  const arg = (m?.[2] ?? '').trim();
  if (names.includes(term)) return { kind: 'command', name: term, arg };
  if (!term) return arg ? { kind: 'prompt', text: t } : { kind: 'unknown', name: '' };
  if (!/^[a-z-]+$/i.test(term)) return { kind: 'prompt', text: t };
  if (!arg) return { kind: 'unknown', name: term };
  return names.some((n) => n.startsWith(term) || term.startsWith(n))
    ? { kind: 'unknown', name: term }
    : { kind: 'prompt', text: t };
}
