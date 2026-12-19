// Pure logic of the activity timeline: no DOM, no store. Everything here takes plain data and returns plain data.
import { t, tn } from './i18n';
import type { JobEvent, LogLine, ToolCall, ToolCallKind } from './types';

// ---------------------------------------------------------------------------------------------------------------------
// Model

export interface CheckRun {
  key: string;
  kind: 'verify' | 'jobVerify' | 'dependencies';
  subtaskId: string | null;
  command: string;
  state: 'running' | 'ok' | 'error';
  at: string;
  durationMs?: number;
  exitCode?: number;
  timedOut?: boolean;
  lines: string[];
}

export type TimelineRow =
  | { type: 'reads'; key: string; calls: ToolCall[]; text: string }
  | { type: 'call'; key: string; call: ToolCall }
  | { type: 'check'; key: string; check: CheckRun }
  | { type: 'mark'; key: string; line: LogLine };

export interface TimelineGroup {
  key: string;
  subtaskId: string | null;
  startedAt: string;
  rows: TimelineRow[];
  calls: number;
  failures: number;
  active: ToolCall | null;
}

/** Key of `JobData.calls` and `JobData.live` for a subtask (`null` = the job itself). */
export const jobKey = (subtaskId: string | null | undefined): string => subtaskId ?? 'job';

// ---------------------------------------------------------------------------------------------------------------------
// Text of an action

/** Same logic as `shortWorktreePath` in store.ts (copied on purpose: this module does not import the store). */
function shortWorktreePath(p: string): string {
  const normalized = p.replace(/\\/g, '/');
  const marker = '/worktrees/';
  const idx = normalized.indexOf(marker);
  if (idx >= 0) {
    const after = normalized.slice(idx + marker.length);
    const slash = after.indexOf('/');
    if (slash >= 0) return after.slice(slash + 1);
  }
  return p;
}

function baseName(p: string): string {
  const parts = p.replace(/\\/g, '/').split('/').filter(Boolean);
  return parts.length ? parts[parts.length - 1] : p;
}

function oneLine(s: string | null | undefined): string {
  if (typeof s !== 'string') return '';
  return s.trimStart().split(/\r?\n/, 1)[0].trimEnd();
}

/** A target that is raw JSON is never shown outside the Console. */
function plainText(s: string | null | undefined): string {
  const line = oneLine(s);
  return line.startsWith('{') || line.startsWith('[') ? '' : line;
}

const READ_TOOLS = new Set(['read', 'read_file', 'readfile', 'view', 'view_file', 'open', 'open_file', 'cat', 'read_many_files',
  'readmanyfiles', 'notebookread', 'list_directory', 'list_dir', 'ls']);
const SEARCH_TOOLS = new Set(['grep', 'glob', 'search', 'search_file_content', 'grep_search', 'codebase_search', 'file_search',
  'find', 'find_by_name', 'ripgrep', 'rg']);
const EDIT_TOOLS = new Set(['edit', 'write', 'multiedit', 'multi_edit', 'notebookedit', 'apply_patch', 'applypatch', 'file_change',
  'filechange', 'replace', 'write_file', 'edit_file', 'create_file', 'replace_in_file', 'str_replace_editor', 'str_replace', 'patch']);
const COMMAND_TOOLS = new Set(['bash', 'shell', 'command_execution', 'run_shell_command', 'run_command', 'exec', 'exec_command',
  'powershell', 'terminal', 'local_shell']);
const WEB_TOOLS = new Set(['webfetch', 'web_fetch', 'websearch', 'web_search', 'google_web_search', 'fetch']);

/**
 * The kind the UI goes by. The server already classifies actions; when it left one as `other` the tool name decides.
 * A shell command is always a command, whatever the server said: it never counts as a read.
 */
export function effectiveKind(c: Pick<ToolCall, 'kind' | 'tool'>): ToolCallKind {
  const name = (c.tool ?? '').trim().toLowerCase();
  if (COMMAND_TOOLS.has(name)) return 'command';
  if (c.kind && c.kind !== 'other') return c.kind;
  if (READ_TOOLS.has(name)) return 'read';
  if (SEARCH_TOOLS.has(name)) return 'search';
  if (EDIT_TOOLS.has(name)) return 'edit';
  if (WEB_TOOLS.has(name)) return 'web';
  return 'other';
}

const VERBS: Record<Exclude<ToolCallKind, 'other'>, [string, string]> = {
  read: [t('session.activity.reading'), t('session.activity.read')],
  search: [t('session.activity.searching'), t('session.activity.searched')],
  edit: [t('session.activity.editing'), t('session.activity.edited')],
  command: [t('session.activity.running'), t('session.activity.ran')],
  web: [t('session.activity.accessing'), t('session.activity.accessed')],
};

function searchSubject(c: ToolCall): string {
  const target = plainText(c.target);
  const scope = plainText(c.scope);
  if (target && scope) return t('session.activity.searchIn', { target, scope: shortWorktreePath(scope) });
  return target || (scope ? shortWorktreePath(scope) : '');
}

/**
 * Recognises an MCP tool name in the Claude format (`mcp__<server>__<tool>`) and the similar `mcp:<server>:<tool>` and
 * `mcp/<server>/<tool>`. The tool is made human-readable: `_` and `-` become spaces. Returns `null` for anything else.
 */
export function mcpCallInfo(toolName: string | null | undefined): { server: string; tool: string } | null {
  const name = (toolName ?? '').trim();
  let rest: string;
  let sep: string;
  if (/^mcp__/i.test(name)) { rest = name.slice(5); sep = '__'; }
  else if (/^mcp:/i.test(name)) { rest = name.slice(4); sep = ':'; }
  else if (/^mcp\//i.test(name)) { rest = name.slice(4); sep = '/'; }
  else return null;
  const at = rest.indexOf(sep);
  if (at <= 0) return null;
  const server = rest.slice(0, at).trim();
  const tool = rest.slice(at + sep.length).trim().replace(/[_-]+/g, ' ').replace(/\s+/g, ' ').trim();
  return server && tool ? { server, tool } : null;
}

/** "Lendo src/A.cs" while it runs, "Leu src/A.cs" after. MCP calls: "[server] tool" and the target. Never JSON. */
export function callText(c: ToolCall): string {
  const target = plainText(c.target);
  const description = plainText(c.description);
  const mcp = mcpCallInfo(c.tool);
  if (mcp) return [`[${mcp.server}] ${mcp.tool}`, target || description].filter(Boolean).join(' ');
  const kind = effectiveKind(c);
  if (kind === 'other') return [c.tool, target || description].filter(Boolean).join(' ');
  const verb = VERBS[kind][c.state === 'running' ? 0 : 1];
  let subject: string;
  switch (kind) {
    case 'search': subject = searchSubject(c); break;
    case 'read':
    case 'edit': subject = target ? shortWorktreePath(target) : ''; break;
    default: subject = target; break;
  }
  return `${verb} ${subject || description || c.tool}`.trim();
}

/** "1 falha", "3 falhas" or '' when there are none. */
export function failuresLabel(n: number): string {
  return n <= 0 ? '' : tn('session.activity.failures', n);
}

// ---------------------------------------------------------------------------------------------------------------------
// Merging actions (SSE + HTTP)

const timeOf = (iso: string | null | undefined): number => {
  const t = iso ? Date.parse(iso) : NaN;
  return Number.isNaN(t) ? 0 : t;
};

/**
 * Merges `incoming` into `list`: per id the highest `seq` wins (an older or repeated line changes nothing). The result is in
 * order of start. Returns `list` itself when nothing changed, so memoised views are not redrawn.
 */
export function upsertCalls(list: ToolCall[], incoming: ToolCall[]): ToolCall[] {
  if (!incoming.length) return list;
  const byId = new Map<string, ToolCall>();
  for (const c of list) byId.set(c.id, c);
  let changed = false;
  for (const c of incoming) {
    const cur = byId.get(c.id);
    if (cur && cur.seq >= c.seq) continue;
    byId.set(c.id, cur ? { ...c, at: cur.at } : c); // the start time never moves
    changed = true;
  }
  if (!changed) return list;
  return [...byId.values()]
    .map((c, i) => ({ c, i }))
    .sort((a, b) => timeOf(a.c.at) - timeOf(b.c.at) || a.i - b.i)
    .map((x) => x.c);
}

/** Rule 5: an action still `running` in a subtask that already ended is shown as `unknown` (neutral, no check mark). */
export function settleCalls(calls: ToolCall[], ended: boolean): ToolCall[] {
  if (!ended || !calls.some((c) => c.state === 'running')) return calls;
  return calls.map((c) => (c.state === 'running' ? { ...c, state: 'unknown' } : c));
}

// ---------------------------------------------------------------------------------------------------------------------
// Test runs

const asLines = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);
const asNum = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);

/**
 * Builds the test, job-test and dependency runs out of the durable events (in event order).
 * `live` holds the live `verify.output` lines per `jobKey`; they feed the last test run of that key, otherwise (and for
 * dependencies) the lines come from the event's `outputTail`. The store should clear a key's live lines when a new run starts.
 */
export function checkRuns(events: JobEvent[], live: Record<string, string[]>): CheckRun[] {
  const runs: CheckRun[] = [];
  const open: Record<'verify' | 'jobVerify', Map<string, CheckRun>> = { verify: new Map(), jobVerify: new Map() };

  const start = (kind: 'verify' | 'jobVerify', e: JobEvent) => {
    const k = jobKey(e.subtaskId);
    const run: CheckRun = {
      key: `${kind}:${e.id}`, kind, subtaskId: e.subtaskId ?? null, command: String(e.payload?.command ?? ''),
      state: 'running', at: e.at, lines: [],
    };
    open[kind].set(k, run);
    runs.push(run);
  };

  const finish = (kind: 'verify' | 'jobVerify', e: JobEvent) => {
    const k = jobKey(e.subtaskId);
    let run = open[kind].get(k);
    if (!run) {
      run = { key: `${kind}:${e.id}`, kind, subtaskId: e.subtaskId ?? null, command: '', state: 'running', at: e.at, lines: [] };
      runs.push(run);
    }
    open[kind].delete(k);
    const p = e.payload ?? {};
    run.state = p.passed ? 'ok' : 'error';
    const exitCode = asNum(p.exitCode);
    if (exitCode !== undefined) run.exitCode = exitCode;
    if (p.timedOut) run.timedOut = true;
    const dur = asNum(p.durationMs) ?? (timeOf(e.at) && timeOf(run.at) ? Math.max(0, timeOf(e.at) - timeOf(run.at)) : undefined);
    if (dur !== undefined) run.durationMs = dur;
    run.lines = asLines(p.outputTail);
  };

  for (const e of events) {
    switch (e.type) {
      case 'verify.started': start('verify', e); break;
      case 'verify.finished': finish('verify', e); break;
      case 'job.verify.started': start('jobVerify', e); break;
      case 'job.verify.finished': finish('jobVerify', e); break;
      case 'dependencies.synced': {
        const p = e.payload ?? {};
        const dur = asNum(p.durationMs);
        const began = dur !== undefined && timeOf(e.at) ? new Date(timeOf(e.at) - dur).toISOString() : e.at;
        const run: CheckRun = {
          key: `dependencies:${e.id}`, kind: 'dependencies', subtaskId: e.subtaskId ?? null, command: String(p.command ?? ''),
          state: p.succeeded ? 'ok' : 'error', at: began, lines: asLines(p.outputTail),
        };
        if (dur !== undefined) run.durationMs = dur;
        const exitCode = asNum(p.exitCode);
        if (exitCode !== undefined) run.exitCode = exitCode;
        if (p.timedOut) run.timedOut = true;
        runs.push(run);
        break;
      }
    }
  }

  // Live lines belong to the last test run of each key.
  const last = new Map<string, CheckRun>();
  for (const r of runs) if (r.kind !== 'dependencies') last.set(jobKey(r.subtaskId), r);
  for (const [k, r] of last) {
    const lines = live[k];
    if (lines && lines.length) r.lines = lines;
  }
  return runs;
}

// ---------------------------------------------------------------------------------------------------------------------
// Group of a subtask

interface Item { time: number; rank: number; index: number; row: 'call' | 'check' | 'mark'; call?: ToolCall; check?: CheckRun; line?: LogLine }

const isReadLike = (c: ToolCall): boolean => {
  const k = effectiveKind(c);
  return (k === 'read' || k === 'search') && c.state !== 'error';
};

function readsText(calls: ToolCall[]): string {
  const kinds = new Set(calls.map(effectiveKind));
  const running = calls.some((c) => c.state === 'running');
  const [doing, done] = kinds.size > 1
    ? [t('session.activity.exploring'), t('session.activity.explored')]
    : VERBS[kinds.has('search') ? 'search' : 'read'];
  const verb = running ? doing : done;
  const names: string[] = [];
  for (const c of calls) {
    const target = plainText(c.target);
    const name = effectiveKind(c) === 'read'
      ? (target ? baseName(shortWorktreePath(target)) : plainText(c.description) || c.tool)
      : (searchSubject(c) || plainText(c.description) || c.tool);
    if (!names.includes(name)) names.push(name);
  }
  const shown = names.slice(0, 3).join(', ');
  return `${verb} ${shown}${names.length > 3 ? ` ${t('session.activity.andMore', { n: names.length - 3 })}` : ''}`;
}

/**
 * Rows of one subtask (`key` = `jobKey(subtaskId)`), in time order. Consecutive reads and searches become one row (rule 1);
 * a failed action never joins it (rule 3); edits, commands and test runs get their own row. `opts.ended` says the subtask is
 * over: actions still running turn `unknown` (rule 5).
 */
export function buildGroup(key: string, calls: ToolCall[], checks: CheckRun[], marks: LogLine[], opts: { ended?: boolean } = {}): TimelineGroup {
  const settled = settleCalls(calls, opts.ended === true);
  const items: Item[] = [
    ...settled.map((call, index): Item => ({ time: timeOf(call.at), rank: 0, index, row: 'call', call })),
    ...checks.map((check, index): Item => ({ time: timeOf(check.at), rank: 1, index, row: 'check', check })),
    ...marks.map((line, index): Item => ({ time: timeOf(line.at), rank: 2, index, row: 'mark', line })),
  ].sort((a, b) => a.time - b.time || a.rank - b.rank || a.index - b.index);

  const rows: TimelineRow[] = [];
  let run: ToolCall[] | null = null; // reads being collected, contiguous with the end of `rows`
  const flush = () => {
    if (!run) return;
    rows.push({ type: 'reads', key: `reads:${run[0].id}`, calls: run, text: readsText(run) });
    run = null;
  };

  for (const it of items) {
    if (it.row === 'call') {
      const call = it.call!;
      if (isReadLike(call)) { (run ??= []).push(call); continue; }
      flush();
      rows.push({ type: 'call', key: `call:${call.id}`, call });
    } else if (it.row === 'check') {
      flush();
      rows.push({ type: 'check', key: `check:${it.check!.key}`, check: it.check! });
    } else {
      flush();
      rows.push({ type: 'mark', key: `mark:${it.line!.key}`, line: it.line! });
    }
  }
  flush();

  let active: ToolCall | null = null;
  for (const c of settled) if (c.state === 'running') active = c;
  const failures = settled.filter((c) => c.state === 'error').length + checks.filter((c) => c.state === 'error').length;
  return {
    key, subtaskId: key === 'job' ? null : key,
    startedAt: items.length ? (items[0].call?.at ?? items[0].check?.at ?? items[0].line?.at ?? '') : '',
    rows, calls: settled.length, failures, active,
  };
}

/** Rule 4: the only row that opens by itself is the failed test or integration run that decided the result (the last one). */
export function decisiveCheck(rows: TimelineRow[]): string | null {
  for (let i = rows.length - 1; i >= 0; i--) {
    const r = rows[i];
    if (r.type === 'check' && r.check.state === 'error') return r.key;
  }
  return null;
}

// ---------------------------------------------------------------------------------------------------------------------
// Store support (pure): batching of live frames, merging of history, preferences

/** Console lines kept per request. */
export const RAW_MAX = 2000;
/** Live test-output lines kept per run (`jobKey`). */
export const LIVE_MAX = 200;

export type ActivityDetail = 'auto' | 'summary' | 'detailed';
export type ActivityView = 'activity' | 'console';
export type HistoryState = 'none' | 'loading' | 'ready' | 'error';

export const parseDetail = (v: string | null | undefined): ActivityDetail => (v === 'summary' || v === 'detailed' ? v : 'auto');
export const parseView = (v: string | null | undefined): ActivityView => (v === 'console' ? 'console' : 'activity');

/** The part of `JobData` that the live frames and the history feed. */
export interface ActivityState {
  raw: LogLine[];
  live: Record<string, string[]>;
  calls: Record<string, ToolCall[]>;
}

/** Frames received since the last redraw; applied together by `applyPending`. */
export interface Pending {
  raw: LogLine[];
  live: Record<string, string[]>;
  calls: ToolCall[];
}

export const emptyPending = (): Pending => ({ raw: [], live: {}, calls: [] });
export const isPendingEmpty = (p: Pending): boolean =>
  !p.raw.length && !p.calls.length && Object.keys(p.live).length === 0;

/** Appends `add` to `list` keeping the last `max`. Returns `list` itself when there is nothing to add. */
export function appendTail<T>(list: T[], add: T[], max: number): T[] {
  if (!add.length) return list;
  const next = list.concat(add);
  return next.length > max ? next.slice(next.length - max) : next;
}

/** Adds live lines per key, keeping the last `max` of each. */
export function appendLive(live: Record<string, string[]>, add: Record<string, string[]>, max = LIVE_MAX): Record<string, string[]> {
  const keys = Object.keys(add);
  if (!keys.length) return live;
  const next = { ...live };
  for (const k of keys) next[k] = appendTail(next[k] ?? [], add[k], max);
  return next;
}

/** Forgets the live lines of one key (a new run begins there). Returns `live` itself when the key has none. */
export function clearLive(live: Record<string, string[]>, key: string): Record<string, string[]> {
  if (!(key in live)) return live;
  const { [key]: _, ...rest } = live;
  return rest;
}

/** Events after which the lines of the previous run of that key are stale (a new test run starts). */
export const startsRun = (type: string): boolean => type === 'verify.started' || type === 'job.verify.started';

/** Events that are shown as a test card (`checkRuns`), so they are not marks of the timeline as well. */
export function isCheckEvent(type: string): boolean {
  return type === 'verify.started' || type === 'verify.finished' || type === 'job.verify.started'
    || type === 'job.verify.finished' || type === 'dependencies.synced';
}

/** Merges actions into the per-key map (key = `jobKey`). Returns `calls` itself when nothing changed. */
export function mergeCalls(calls: Record<string, ToolCall[]>, incoming: ToolCall[]): Record<string, ToolCall[]> {
  if (!incoming.length) return calls;
  const byKey = new Map<string, ToolCall[]>();
  for (const c of incoming) {
    const k = jobKey(c.subtaskId);
    const list = byKey.get(k);
    if (list) list.push(c); else byKey.set(k, [c]);
  }
  let next = calls;
  for (const [k, add] of byKey) {
    const cur = calls[k] ?? [];
    const merged = upsertCalls(cur, add);
    if (merged === cur && k in calls) continue;
    if (next === calls) next = { ...calls };
    next[k] = merged;
  }
  return next;
}

/** Applies the buffered frames in one step. Returns `d` itself when the buffer is empty. */
export function applyPending<D extends ActivityState>(d: D, p: Pending): D {
  if (isPendingEmpty(p)) return d;
  return {
    ...d,
    raw: appendTail(d.raw, p.raw, RAW_MAX),
    live: appendLive(d.live, p.live),
    calls: mergeCalls(d.calls, p.calls),
  };
}

/** Durable events by id, in order, without repeats. Returns `list` itself when nothing is new. */
export function mergeEvents(list: JobEvent[], incoming: JobEvent[]): JobEvent[] {
  if (!incoming.length) return list;
  const seen = new Set(list.map((e) => e.id));
  const add = incoming.filter((e) => !seen.has(e.id) && (seen.add(e.id), true));
  if (!add.length) return list;
  return [...list, ...add].sort((a, b) => a.id - b.id);
}

/** Marks by key, in order of time, without repeats. Returns `list` itself when nothing is new. */
export function mergeMarks(list: LogLine[], incoming: LogLine[]): LogLine[] {
  if (!incoming.length) return list;
  const seen = new Set(list.map((l) => l.key));
  const add = incoming.filter((l) => !seen.has(l.key) && (seen.add(l.key), true));
  if (!add.length) return list;
  const id = (l: LogLine) => Number(l.key.slice(1)) || 0;
  return [...list, ...add]
    .map((l, i) => ({ l, i }))
    .sort((a, b) => timeOf(a.l.at) - timeOf(b.l.at) || id(a.l) - id(b.l) || a.i - b.i)
    .map((x) => x.l);
}
