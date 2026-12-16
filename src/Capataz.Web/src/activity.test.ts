import { describe, expect, it } from 'vitest';
import { buildGroup, callText, checkRuns, decisiveCheck, effectiveKind, failuresLabel, mcpCallInfo, settleCalls, upsertCalls } from './activity';
import type { JobEvent, LogLine, ToolCall } from './types';

let n = 0;
function call(over: Partial<ToolCall> = {}): ToolCall {
  n++;
  return {
    id: `t:1:c${n}`, seq: n, taskId: 't', subtaskId: 's1', source: 'worker', kind: 'read', tool: 'Read', target: `src/F${n}.cs`,
    state: 'ok', at: new Date(Date.UTC(2026, 0, 1, 0, 0, n)).toISOString(), ...over,
  };
}

let evId = 0;
function ev(type: string, payload: Record<string, any>, at: string, subtaskId: string | null = 's1'): JobEvent {
  return { id: ++evId, type, at, subtaskId, payload };
}
const iso = (sec: number) => new Date(Date.UTC(2026, 0, 1, 0, 0, sec)).toISOString();

describe('callText', () => {
  it('uses the present tense while running and the past after', () => {
    expect(callText(call({ state: 'running', target: 'src/A.cs' }))).toBe('Lendo src/A.cs');
    expect(callText(call({ state: 'ok', target: 'src/A.cs' }))).toBe('Leu src/A.cs');
  });

  it('knows the tool names of every worker', () => {
    for (const tool of ['Read', 'read', 'view_file']) {
      const c = call({ tool, kind: 'other', target: 'src/A.cs' });
      expect(effectiveKind(c)).toBe('read');
      expect(callText(c)).toBe('Leu src/A.cs');
    }
    const cmd = call({ tool: 'command_execution', kind: 'other', target: 'npm test' });
    expect(effectiveKind(cmd)).toBe('command');
    expect(callText(cmd)).toBe('Executou npm test');
    const edit = call({ tool: 'file_change', kind: 'other', target: 'src/A.cs', state: 'running' });
    expect(effectiveKind(edit)).toBe('edit');
    expect(callText(edit)).toBe('Editando src/A.cs');
  });

  it('never treats a shell command as a read, even if the server said so', () => {
    expect(effectiveKind(call({ tool: 'command_execution', kind: 'read' }))).toBe('command');
    expect(effectiveKind(call({ tool: 'Bash', kind: 'read' }))).toBe('command');
  });

  it('makes paths relative to the worktree', () => {
    const c = call({ kind: 'edit', tool: 'Edit', target: 'C:\\data\\worktrees\\job1\\src\\A.cs' });
    expect(callText(c)).toBe('Editou src/A.cs');
  });

  it('shows name and target of an unknown tool, never JSON (rule 7)', () => {
    expect(callText(call({ tool: 'MysteryTool', kind: 'other', target: 'abc' }))).toBe('MysteryTool abc');
    expect(callText(call({ tool: 'MysteryTool', kind: 'other', target: '{"a":1}' }))).toBe('MysteryTool');
    expect(callText(call({ tool: 'MysteryTool', kind: 'other', target: null, description: 'does a thing' }))).toBe('MysteryTool does a thing');
  });

  it('formats MCP calls as "[server] tool" in every format, never JSON', () => {
    expect(callText(call({ tool: 'mcp__vault__buscar_nota', kind: 'other', target: 'abc' }))).toBe('[vault] buscar nota abc');
    expect(callText(call({ tool: 'mcp:vault:buscar-nota', kind: 'other', target: 'abc' }))).toBe('[vault] buscar nota abc');
    expect(callText(call({ tool: 'mcp/vault/buscar_nota', kind: 'other', target: 'abc' }))).toBe('[vault] buscar nota abc');
    expect(callText(call({ tool: 'mcp__vault__buscar_nota', kind: 'other', target: '{"a":1}' }))).toBe('[vault] buscar nota');
    expect(callText(call({ tool: 'mcp__vault__buscar_nota', kind: 'other', target: null, description: 'busca uma nota' })))
      .toBe('[vault] buscar nota busca uma nota');
  });

  it('shows the search scope', () => {
    expect(callText(call({ tool: 'Grep', kind: 'search', target: 'TODO', scope: 'src' }))).toBe('Buscou TODO em src');
  });
});

describe('mcpCallInfo', () => {
  it('parses the three MCP formats', () => {
    expect(mcpCallInfo('mcp__vault__buscar_nota')).toEqual({ server: 'vault', tool: 'buscar nota' });
    expect(mcpCallInfo('mcp:vault:buscar_nota')).toEqual({ server: 'vault', tool: 'buscar nota' });
    expect(mcpCallInfo('mcp/vault/buscar_nota')).toEqual({ server: 'vault', tool: 'buscar nota' });
  });

  it('turns underscores and hyphens of the tool into spaces', () => {
    expect(mcpCallInfo('mcp__vault__buscar-nota_rapida')).toEqual({ server: 'vault', tool: 'buscar nota rapida' });
  });

  it('returns null for names that are not MCP or are incomplete', () => {
    expect(mcpCallInfo(null)).toBeNull();
    expect(mcpCallInfo(undefined)).toBeNull();
    expect(mcpCallInfo('')).toBeNull();
    expect(mcpCallInfo('Read')).toBeNull();
    expect(mcpCallInfo('mcp__vault')).toBeNull();
    expect(mcpCallInfo('mcp__vault__')).toBeNull();
    expect(mcpCallInfo('mcp:vault')).toBeNull();
    expect(mcpCallInfo('mcp/')).toBeNull();
  });
});

describe('upsertCalls', () => {
  it('keeps the highest seq per id and does not duplicate', () => {
    const a = call({ state: 'running' });
    const done = { ...a, seq: a.seq + 100, state: 'ok' as const };
    const merged = upsertCalls([a], [done]);
    expect(merged).toHaveLength(1);
    expect(merged[0].state).toBe('ok');
    // the stale line arrives later and changes nothing
    const again = upsertCalls(merged, [a]);
    expect(again).toBe(merged);
  });

  it('returns the same list when the same item arrives twice (SSE + HTTP)', () => {
    const a = call();
    const list = upsertCalls([], [a]);
    expect(upsertCalls(list, [a])).toBe(list);
  });

  it('keeps the order of start', () => {
    const a = call();
    const b = call();
    const c = call();
    expect(upsertCalls([a, c], [b]).map((x) => x.id)).toEqual([a.id, b.id, c.id]);
  });

  it('a later update does not move the action', () => {
    const a = call({ state: 'running' });
    const b = call();
    const list = upsertCalls([], [a, b]);
    const out = upsertCalls(list, [{ ...a, seq: 999, state: 'ok', at: iso(500) }]);
    expect(out.map((x) => x.id)).toEqual([a.id, b.id]);
    expect(out[0].at).toBe(a.at);
  });
});

describe('buildGroup', () => {
  it('groups consecutive reads and searches in one row with up to 3 names (rule 1)', () => {
    const calls = [
      call({ target: 'src/A.cs' }), call({ target: 'src/B.cs' }), call({ tool: 'Grep', kind: 'search', target: 'foo' }),
      call({ target: 'src/D.cs' }), call({ target: 'src/E.cs' }),
    ];
    const g = buildGroup('s1', calls, [], []);
    expect(g.rows).toHaveLength(1);
    const row = g.rows[0];
    expect(row.type).toBe('reads');
    if (row.type === 'reads') {
      expect(row.calls).toHaveLength(5);
      expect(row.text).toBe('Consultou A.cs, B.cs, foo e mais 2');
    }
    expect(g.calls).toBe(5);
  });

  it('shows only file names in a reads row and the present tense while running', () => {
    const g = buildGroup('s1', [call({ target: 'C:/x/worktrees/j/src/deep/A.cs' }), call({ state: 'running', target: 'src/B.cs' })], [], []);
    const row = g.rows[0];
    expect(row.type === 'reads' && row.text).toBe('Lendo A.cs, B.cs');
  });

  it('an edit, a command and a test run each get their own row and break the reads (rule 2)', () => {
    const calls = [
      call({ target: 'src/A.cs', at: iso(1) }),
      call({ tool: 'command_execution', kind: 'read', target: 'dir', at: iso(2) }),
      call({ target: 'src/B.cs', at: iso(3) }),
      call({ tool: 'Edit', kind: 'edit', target: 'src/B.cs', at: iso(4) }),
      call({ target: 'src/C.cs', at: iso(6) }),
    ];
    const checks = checkRuns([
      ev('verify.started', { command: 'dotnet test' }, iso(5)),
      ev('verify.finished', { passed: true, exitCode: 0, durationMs: 1000, outputTail: [] }, iso(5)),
    ], {});
    const g = buildGroup('s1', calls, checks, []);
    expect(g.rows.map((r) => r.type)).toEqual(['reads', 'call', 'reads', 'call', 'check', 'reads']);
    const command = g.rows[1];
    expect(command.type === 'call' && command.call.tool).toBe('command_execution');
  });

  it('a failed action never joins the reads and counts as a failure (rule 3)', () => {
    const calls = [call({ target: 'src/A.cs' }), call({ target: 'src/missing.cs', state: 'error', error: 'ENOENT' }), call({ target: 'src/B.cs' })];
    const g = buildGroup('s1', calls, [], []);
    expect(g.rows.map((r) => r.type)).toEqual(['reads', 'call', 'reads']);
    expect(g.failures).toBe(1);
    expect(failuresLabel(g.failures)).toBe('1 falha');
    expect(failuresLabel(2)).toBe('2 falhas');
    expect(failuresLabel(0)).toBe('');
  });

  it('counts the failed test runs among the failures and opens only the deciding one (rule 4)', () => {
    const checks = checkRuns([
      ev('verify.started', { command: 'npm test' }, iso(1)),
      ev('verify.finished', { passed: false, exitCode: 1, durationMs: 10, outputTail: ['boom'] }, iso(2)),
      ev('verify.started', { command: 'npm test' }, iso(3)),
      ev('verify.finished', { passed: false, exitCode: 2, durationMs: 10, outputTail: ['boom2'] }, iso(4)),
    ], {});
    const g = buildGroup('s1', [call({ tool: 'Edit', kind: 'edit', at: iso(2) })], checks, []);
    expect(g.failures).toBe(2);
    const key = decisiveCheck(g.rows);
    const second = g.rows.find((r) => r.type === 'check' && r.check.exitCode === 2);
    expect(key).toBe(second?.key);
    expect(decisiveCheck(buildGroup('s1', [], [], []).rows)).toBeNull();
  });

  it('turns an action still running in a finished subtask into unknown (rule 5)', () => {
    const calls = [call({ state: 'running', tool: 'Bash', kind: 'command', target: 'npm i' })];
    const live = buildGroup('s1', calls, [], []);
    expect(live.active?.id).toBe(calls[0].id);
    const done = buildGroup('s1', calls, [], [], { ended: true });
    expect(done.active).toBeNull();
    const row = done.rows[0];
    expect(row.type === 'call' && row.call.state).toBe('unknown');
    expect(done.failures).toBe(0);
    expect(settleCalls(calls, false)).toBe(calls);
  });

  it('puts the active action as the last running one', () => {
    const a = call({ state: 'running' });
    const b = call({ state: 'running' });
    expect(buildGroup('s1', [a, b], [], []).active?.id).toBe(b.id);
  });

  it('orders marks and calls by time and uses the job as null subtask', () => {
    const mark: LogLine = { key: 'm1', at: iso(2), subtaskId: null, tag: 'plano', tone: 'info', text: 'plano aprovado' };
    const g = buildGroup('job', [call({ at: iso(1) }), call({ at: iso(3), tool: 'Edit', kind: 'edit' })], [], [mark]);
    expect(g.rows.map((r) => r.type)).toEqual(['reads', 'mark', 'call']);
    expect(g.subtaskId).toBeNull();
    expect(g.startedAt).toBe(iso(1));
    expect(buildGroup('s9', [], [], []).subtaskId).toBe('s9');
  });

  it('keeps a stable key for the reads row while it grows', () => {
    const a = call();
    const k1 = buildGroup('s1', [a], [], []).rows[0].key;
    const k2 = buildGroup('s1', [a, call()], [], []).rows[0].key;
    expect(k1).toBe(k2);
  });

  it('shows an unknown tool as its own row with name and target (rule 7)', () => {
    const g = buildGroup('s1', [call({ tool: 'MysteryTool', kind: 'other', target: 'x' })], [], []);
    const row = g.rows[0];
    expect(row.type).toBe('call');
    expect(row.type === 'call' && callText(row.call)).toBe('MysteryTool x');
  });
});

describe('checkRuns', () => {
  it('pairs two verifications in a row in the same subtask', () => {
    const runs = checkRuns([
      ev('verify.started', { command: 'dotnet test' }, iso(1)),
      ev('verify.finished', { passed: false, exitCode: 1, timedOut: false, durationMs: 4000, outputTail: ['fail A'] }, iso(5)),
      ev('verify.started', { command: 'dotnet test' }, iso(10)),
      ev('verify.finished', { passed: true, exitCode: 0, timedOut: false, durationMs: 2000, outputTail: ['ok'] }, iso(12)),
    ], {});
    expect(runs).toHaveLength(2);
    expect(runs.map((r) => r.state)).toEqual(['error', 'ok']);
    expect(runs[0]).toMatchObject({ kind: 'verify', subtaskId: 's1', command: 'dotnet test', exitCode: 1, durationMs: 4000, lines: ['fail A'] });
    expect(runs[1].lines).toEqual(['ok']);
    expect(new Set(runs.map((r) => r.key)).size).toBe(2);
  });

  it('keeps a started verification running and separates subtasks', () => {
    const runs = checkRuns([
      ev('verify.started', { command: 'a' }, iso(1), 's1'),
      ev('verify.started', { command: 'b' }, iso(2), 's2'),
      ev('verify.finished', { passed: true, exitCode: 0, durationMs: 1, outputTail: [] }, iso(3), 's2'),
    ], {});
    expect(runs.find((r) => r.subtaskId === 's1')?.state).toBe('running');
    expect(runs.find((r) => r.subtaskId === 's2')?.state).toBe('ok');
  });

  it('handles the job-level verification, computing the duration from the events', () => {
    const runs = checkRuns([
      ev('job.verify.started', { command: 'npm test', commit: 'abc' }, iso(10), null),
      ev('job.verify.finished', { passed: false, exitCode: 1, timedOut: true, outputTail: ['x'] }, iso(17), null),
    ], {});
    expect(runs).toHaveLength(1);
    expect(runs[0]).toMatchObject({ kind: 'jobVerify', subtaskId: null, state: 'error', durationMs: 7000, timedOut: true });
  });

  it('turns dependencies.synced into one finished run', () => {
    const runs = checkRuns([
      ev('dependencies.synced', { directory: '.', command: 'npm ci', succeeded: false, exitCode: 1, timedOut: false, durationMs: 3000, outputTail: ['e'] }, iso(20)),
    ], {});
    expect(runs[0]).toMatchObject({ kind: 'dependencies', command: 'npm ci', state: 'error', durationMs: 3000, exitCode: 1, lines: ['e'] });
    expect(Date.parse(runs[0].at)).toBe(Date.parse(iso(17)));
  });

  it('prefers the live lines for the last run of the subtask and falls back to outputTail', () => {
    const events = [
      ev('verify.started', { command: 't' }, iso(1)),
      ev('verify.finished', { passed: true, exitCode: 0, durationMs: 1, outputTail: ['tail1'] }, iso(2)),
      ev('verify.started', { command: 't' }, iso(3)),
    ];
    const withLive = checkRuns(events, { s1: ['live1', 'live2'] });
    expect(withLive[0].lines).toEqual(['tail1']);
    expect(withLive[1].lines).toEqual(['live1', 'live2']);
    expect(checkRuns(events, {})[0].lines).toEqual(['tail1']);
    expect(checkRuns(events, { other: ['z'] })[1].lines).toEqual([]);
  });

  it('feeds the job verification from the job key', () => {
    const runs = checkRuns([ev('job.verify.started', { command: 'x' }, iso(1), null)], { job: ['l'] });
    expect(runs[0].lines).toEqual(['l']);
  });
});
