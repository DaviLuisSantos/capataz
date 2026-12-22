import { sendJson } from './api';

/** The server keeps a warmed process for 120 s; asking again within this time with the same settings adds nothing. */
export const WARMUP_EVERY_MS = 60_000;

/** What the first message of a new chat conversation will use; absent means "what the server decides". */
export interface WarmupTarget {
  workspaceId?: string | null;
  mcpServers?: string[];
  model?: string;
  effort?: string;
}

const askedAt = new Map<string, number>();

/** One key per workspace + MCP servers + model + effort (the order of the servers does not matter). */
export function warmupKey(target: WarmupTarget): string {
  return JSON.stringify([
    target.workspaceId ?? '',
    target.mcpServers === undefined ? null : [...target.mcpServers].sort(),
    target.model?.trim() ?? '',
    target.effort ?? '',
  ]);
}

/**
 * Asks the server to start the Claude process of the next first message, at most once per combination every
 * WARMUP_EVERY_MS. Fire and forget: a failure is ignored and never shown. True when a request was sent.
 */
export function warmChat(
  target: WarmupTarget,
  now: number = Date.now(),
  send: (body: Record<string, unknown>) => Promise<unknown> = (body) => sendJson('POST', '/chat/warmup', body),
): boolean {
  const key = warmupKey(target);
  const last = askedAt.get(key);
  if (last !== undefined && now - last < WARMUP_EVERY_MS) return false;
  askedAt.set(key, now);
  const body: Record<string, unknown> = {};
  if (target.workspaceId) body.workspaceId = target.workspaceId;
  if (target.mcpServers !== undefined) body.mcpServers = target.mcpServers;
  if (target.model?.trim()) body.model = target.model.trim();
  if (target.effort) body.effort = target.effort;
  try {
    send(body).catch(() => {});
  } catch {
    /* only a hint */
  }
  return true;
}

/** For tests: forgets what was asked. */
export function resetWarmups(): void {
  askedAt.clear();
}
