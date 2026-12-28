import { describe, expect, it } from 'vitest';
import type { AgentRow } from '../agents';
import teamGraphSource from '../panel/team/TeamGraph.tsx?raw';
import jobVisualizerSource from './JobVisualizer.tsx?raw';
import { tooMany } from './state';
import { litChain, treeLayout, type TreeLayout } from './tree';

const row = (id: string, over: Partial<AgentRow> = {}): AgentRow => ({
  id, role: 'worker', title: id, provider: 'codex', model: null, state: 'waiting', active: false, needsYou: false, action: '',
  startedAt: null, durationMs: null, dependsOn: [], swap: null, ...over,
});

/** The lead, one part per state given, and the tests after them. */
const request = (...states: AgentRow['state'][]): AgentRow[] => {
  const parts = states.map((state, i) => row(`T${i + 1}`, { state, dependsOn: ['lead'] }));
  return [
    row('lead', { role: 'lead', state: 'done' }),
    ...parts,
    row('tests', { role: 'tests', dependsOn: parts.map((r) => r.id) }),
  ];
};

const ids = (g: TreeLayout) => g.nodes.map((n) => n.id);
const node = (g: TreeLayout, id: string) => g.nodes.find((n) => n.id === id)!;
const overlaps = (g: TreeLayout) => g.nodes.flatMap((a, i) => g.nodes.slice(i + 1).filter((b) =>
  a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h));

describe('treeLayout', () => {
  it('puts each agent below who it waits for, with no card over another nor out of the canvas', () => {
    const g = treeLayout(request('running', 'waiting', 'failed'), 800);
    expect([g.fits, g.width]).toEqual([true, 800]);
    expect(node(g, 'T1').y).toBeGreaterThan(node(g, 'lead').y + node(g, 'lead').h);
    expect(node(g, 'tests').y).toBeGreaterThan(node(g, 'T1').y + node(g, 'T1').h);
    expect(overlaps(g)).toEqual([]);
    expect(g.nodes.every((n) => n.x >= 0 && n.y >= 0 && n.x + n.w <= g.width && n.y + n.h <= g.height)).toBe(true);
  });

  it('draws the curve from the bottom of who is waited for to the top of who waits', () => {
    const g = treeLayout(request('running', 'waiting'), 800);
    const from = node(g, 'lead'), to = node(g, 'T1');
    const x1 = from.x + from.w / 2, y1 = from.y + from.h, x2 = to.x + to.w / 2;
    const mid = (y1 + to.y) / 2;
    expect(g.edges.find((e) => e.key === 'lead->T1')?.d).toBe(`M ${x1} ${y1} C ${x1} ${mid}, ${x2} ${mid}, ${x2} ${to.y}`);
  });

  it('joins two or more finished parts of a level in one card, with one curve on each side', () => {
    const g = treeLayout(request('done', 'running', 'done'), 800);
    expect(ids(g)).toEqual(['lead', 'group:1', 'T2', 'tests']);
    expect(node(g, 'group:1')).toMatchObject({ kind: 'group', ids: ['T1', 'T3'], open: false });
    expect(g.edges.map((e) => e.key)).toEqual(['lead->group:1', 'lead->T2', 'group:1->tests', 'T2->tests']);
  });

  it('shows the finished parts of an open group, joined by themselves', () => {
    const g = treeLayout(request('done', 'running', 'done'), 800, new Set(['group:1']));
    expect(ids(g)).toEqual(['lead', 'group:1', 'T1', 'T2', 'T3', 'tests']);
    expect(g.edges.some((e) => e.key.includes('group:1'))).toBe(false);
    expect(overlaps(g)).toEqual([]);
  });

  it('groups neither a single finished part nor finished agents that are not parts', () => {
    expect(ids(treeLayout(request('done', 'running'), 800))).toEqual(['lead', 'T1', 'T2', 'tests']);
    const scouts = ['explorer', 'explorer-2'].map((id) => row(id, { role: 'scout', state: 'done' }));
    expect(ids(treeLayout(scouts, 800))).toEqual(['explorer', 'explorer-2']);
  });

  it('does not fit a narrow pane, and opening a group does not change whether it fits', () => {
    const narrow = treeLayout(request('running', 'running', 'running'), 340);
    expect(narrow.fits).toBe(false);
    expect(overlaps(narrow)).toEqual([]);
    const done = request('done', 'done', 'done');
    expect(treeLayout(done, 340).fits).toBe(true);
    const open = treeLayout(done, 340, new Set(['group:1']));
    expect(open.fits).toBe(true);
    expect(open.width).toBeGreaterThan(340);
  });

  it('survives an empty request and a plan that waits for itself', () => {
    expect(treeLayout([], 800)).toMatchObject({ nodes: [], edges: [], height: 0 });
    expect(ids(treeLayout([row('A', { dependsOn: ['B'] }), row('B', { dependsOn: ['A'] })], 800)).sort()).toEqual(['A', 'B']);
  });
});

describe('litChain', () => {
  it('has the agent, what it waits for and who waits for it', () => {
    expect([...litChain(request('running', 'waiting'), 'T1')!].sort()).toEqual(['T1', 'lead', 'tests']);
  });

  it('is null with no agent or one that left', () => {
    expect(litChain(request('running'), null)).toBeNull();
    expect(litChain(request('running'), 'T9')).toBeNull();
  });
});

describe('where the tree is drawn', () => {
  it.each([['TeamGraph', teamGraphSource], ['JobVisualizer', jobVisualizerSource]])('%s draws the tree, or the plumb line', (_, source) => {
    expect(source).toContain('<TreeGraph');
    expect(source).toContain('<PlumbLine');
    expect(source).toContain('!tooMany(rows)');
    expect(source).not.toMatch(/<(Orbit|FlowGraph)\b/);
  });

  it('treats more than 8 parts as tooMany', () => {
    const eight = request(...Array.from({ length: 8 }, () => 'running' as const));
    const nine = request(...Array.from({ length: 9 }, () => 'running' as const));
    expect(tooMany(eight)).toBe(false);
    expect(tooMany(nine)).toBe(true);
  });
});
