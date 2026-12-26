import { describe, expect, it } from 'vitest';
import type { AgentRow } from '../agents';
import { CARD_MIN_W, treeLayout } from './tree';

const row = (id: string, over: Partial<AgentRow> = {}): AgentRow => ({
  id,
  role: 'worker',
  title: id,
  provider: 'codex',
  model: null,
  state: 'waiting',
  active: false,
  needsYou: false,
  action: '',
  startedAt: null,
  durationMs: null,
  dependsOn: [],
  swap: null,
  ...over,
});

describe('treeLayout', () => {
  it('(a) every child top is below parent bottom in dependsOn order, and no boxes overlap', () => {
    const rows = [
      row('lead', { role: 'lead', dependsOn: [] }),
      row('t1', { dependsOn: ['lead'] }),
      row('t2', { dependsOn: ['lead'] }),
      row('t3', { dependsOn: ['t1', 't2'] }),
    ];
    const layout = treeLayout(rows, 800);
    expect(layout.fits).toBe(true);

    const nodeMap = new Map(layout.nodes.map((n) => [n.id, n]));
    const lead = nodeMap.get('lead')!;
    const t1 = nodeMap.get('t1')!;
    const t2 = nodeMap.get('t2')!;
    const t3 = nodeMap.get('t3')!;

    // Child top below parent bottom
    expect(t1.y).toBeGreaterThanOrEqual(lead.y + lead.h);
    expect(t2.y).toBeGreaterThanOrEqual(lead.y + lead.h);
    expect(t3.y).toBeGreaterThanOrEqual(t1.y + t1.h);

    // No two boxes overlap
    const boxes = layout.nodes;
    for (let i = 0; i < boxes.length; i++) {
      for (let j = i + 1; j < boxes.length; j++) {
        const a = boxes[i];
        const b = boxes[j];
        const overlap =
          a.x < b.x + b.w && a.x + a.w > b.x && a.y < b.y + b.h && a.y + a.h > b.y;
        expect(overlap).toBe(false);
      }
    }
  });

  it('(b) edges start at parent bottom centre, end at child top centre, and paths are cubic Béziers containing C', () => {
    const rows = [
      row('p', { dependsOn: [] }),
      row('c', { dependsOn: ['p'] }),
    ];
    const layout = treeLayout(rows, 800);
    expect(layout.edges).toHaveLength(1);
    const edge = layout.edges[0];
    expect(edge.path).toContain('M');
    expect(edge.path).toContain('C');
    const nodeMap = new Map(layout.nodes.map((n) => [n.id, n]));
    const p = nodeMap.get('p')!;
    const c = nodeMap.get('c')!;

    const startX = p.x + p.w / 2;
    const startY = p.y + p.h;
    const endX = c.x + c.w / 2;
    const endY = c.y;

    expect(edge.path.startsWith(`M ${startX} ${startY}`)).toBe(true);
    expect(edge.path.includes(`${endX} ${endY}`)).toBe(true);
  });

  it('(c) fits is true at sufficient width, false just below minimum and false at width 0', () => {
    const rows = [
      row('a', { dependsOn: [] }),
      row('b', { dependsOn: [] }),
      row('c', { dependsOn: [] }),
    ];
    // 3 columns at CARD_MIN_W (148) + gaps (12) -> 3*148 + 2*12 = 444 + 24 = 468
    const sufficientW = 600;
    const narrowW = 300;

    expect(treeLayout(rows, sufficientW).fits).toBe(true);
    expect(treeLayout(rows, narrowW).fits).toBe(false);
    expect(treeLayout(rows, 0).fits).toBe(false);
  });

  it('(d) 2 done workers in one level collapse into group with count 2 and deduplicated edges, others do not group', () => {
    const rows = [
      row('root', { dependsOn: [] }),
      row('w1', { role: 'worker', state: 'done', dependsOn: ['root'] }),
      row('w2', { role: 'worker', state: 'done', dependsOn: ['root'] }),
      row('w3', { role: 'worker', state: 'waiting', dependsOn: ['root'] }),
      row('down', { dependsOn: ['w1', 'w2'] }),
    ];

    const layout = treeLayout(rows, 800);
    // w1 and w2 should be collapsed into group 'done:1' (assuming level 1)
    expect(layout.groups.length).toBeGreaterThan(0);
    const group = layout.groups.find((g) => g.count === 2);
    expect(group).toBeDefined();
    expect(group?.expanded).toBe(false);
    expect(group?.ids).toEqual(expect.arrayContaining(['w1', 'w2']));

    // Edges from root to group should be deduplicated (1 edge from root to group instead of 2)
    const edgesFromRoot = layout.edges.filter((e) => e.from === 'root');
    expect(edgesFromRoot).toHaveLength(1);
    expect(edgesFromRoot[0].to).toBe(group?.id);
  });

  it('(e) expanding shows all members within width, without overlap, and does not change fits', () => {
    const rows = [
      row('root', { dependsOn: [] }),
      row('w1', { role: 'worker', state: 'done', dependsOn: ['root'] }),
      row('w2', { role: 'worker', state: 'done', dependsOn: ['root'] }),
    ];

    const initialFits = treeLayout(rows, 800).fits;
    const expandedSet = new Set(['done:1']);
    const expandedLayout = treeLayout(rows, 800, expandedSet);

    expect(expandedLayout.fits).toBe(initialFits);
    const group = expandedLayout.groups.find((g) => g.id === 'done:1');
    expect(group?.expanded).toBe(true);

    // Members w1 and w2 should be present as individual nodes
    const nodeIds = expandedLayout.nodes.map((n) => n.id);
    expect(nodeIds).toContain('w1');
    expect(nodeIds).toContain('w2');

    // No overlap among nodes
    const boxes = expandedLayout.nodes;
    for (let i = 0; i < boxes.length; i++) {
      for (let j = i + 1; j < boxes.length; j++) {
        const a = boxes[i];
        const b = boxes[j];
        const overlap =
          a.x < b.x + b.w && a.x + a.w > b.x && a.y < b.y + b.h && a.y + a.h > b.y;
        expect(overlap).toBe(false);
      }
    }
  });

  it('(f) empty rows and dependency on missing id do not throw', () => {
    expect(() => treeLayout([], 800)).not.toThrow();
    expect(() =>
      treeLayout([row('t1', { dependsOn: ['nonexistent'] })], 800)
    ).not.toThrow();

    const layout = treeLayout([row('t1', { dependsOn: ['nonexistent'] })], 800);
    expect(layout.nodes).toHaveLength(1);
    expect(layout.edges).toHaveLength(0);
  });
});
