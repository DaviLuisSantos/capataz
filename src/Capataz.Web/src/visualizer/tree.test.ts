import { describe, expect, it } from 'vitest';
import type { AgentRow } from '../agents';
import { treeLayout } from './tree';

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
  it('places a child below its parent and draws vertical Bezier edges from parent bottom center to child top center', () => {
    const rows = [
      row('lead', { role: 'lead' }),
      row('worker1', { dependsOn: ['lead'] }),
    ];
    const layout = treeLayout(rows, 800);
    expect(layout.fits).toBe(true);

    const leadNode = layout.nodes.find((n) => n.id === 'lead');
    const workerNode = layout.nodes.find((n) => n.id === 'worker1');

    expect(leadNode).toBeDefined();
    expect(workerNode).toBeDefined();
    expect(leadNode?.kind === 'agent' && leadNode.root).toBe(true);
    expect(workerNode?.kind === 'agent' && workerNode.root).toBe(false);

    // Child is below parent
    expect(workerNode!.y).toBeGreaterThan(leadNode!.y + leadNode!.h);

    const edge = layout.edges.find((e) => e.from === 'lead' && e.to === 'worker1');
    expect(edge).toBeDefined();

    const x1 = leadNode!.x + leadNode!.w / 2;
    const y1 = leadNode!.y + leadNode!.h;
    const x2 = workerNode!.x + workerNode!.w / 2;
    const y2 = workerNode!.y;
    const my = (y1 + y2) / 2;
    const expectedPath = `M ${x1} ${y1} C ${x1} ${my}, ${x2} ${my}, ${x2} ${y2}`;
    expect(edge!.path).toBe(expectedPath);
  });

  it('ensures no two nodes overlap', () => {
    const rows = [
      row('lead', { role: 'lead' }),
      row('w1', { dependsOn: ['lead'] }),
      row('w2', { dependsOn: ['lead'] }),
      row('w3', { dependsOn: ['w1'] }),
    ];
    const layout = treeLayout(rows, 800);
    const boxes = layout.nodes.map((n) => ({
      left: n.x,
      right: n.x + n.w,
      top: n.y,
      bottom: n.y + n.h,
    }));

    const overlaps = boxes.flatMap((a, i) =>
      boxes.slice(i + 1).filter(
        (b) =>
          a.left < b.right &&
          b.left < a.right &&
          a.top < b.bottom &&
          b.top < a.bottom
      )
    );
    expect(overlaps).toEqual([]);
  });

  it('marks only role lead as root', () => {
    const rows = [
      row('lead', { role: 'lead' }),
      row('scout', { role: 'scout', dependsOn: ['lead'] }),
      row('worker', { role: 'worker', dependsOn: ['lead'] }),
    ];
    const layout = treeLayout(rows, 800);
    const leadNode = layout.nodes.find((n) => n.id === 'lead');
    const scoutNode = layout.nodes.find((n) => n.id === 'scout');
    const workerNode = layout.nodes.find((n) => n.id === 'worker');

    expect(leadNode?.kind === 'agent' && leadNode.root).toBe(true);
    expect(scoutNode?.kind === 'agent' && scoutNode.root).toBe(false);
    expect(workerNode?.kind === 'agent' && workerNode.root).toBe(false);
  });

  it('groups 2+ worker nodes with state done in the same level while 1 done worker, non-workers or workers in different levels do not', () => {
    const rows = [
      row('lead', { role: 'lead' }),
      row('w1', { role: 'worker', state: 'done', dependsOn: ['lead'] }),
      row('w2', { role: 'worker', state: 'done', dependsOn: ['lead'] }),
      row('w3', { role: 'worker', state: 'waiting', dependsOn: ['lead'] }),
      row('test1', { role: 'tests', state: 'done', dependsOn: ['w1'] }), // non-worker done
      row('w4', { role: 'worker', state: 'done', dependsOn: ['test1'] }), // different level done
    ];

    const layout = treeLayout(rows, 1000);
    // Level 1 should have w1 and w2 grouped into 'done:1' (since there are 2 done workers) and w3.
    const groupNode = layout.nodes.find((n) => n.kind === 'group' && n.id === 'done:1');
    expect(groupNode).toBeDefined();
    if (groupNode && groupNode.kind === 'group') {
      expect(groupNode.rows).toHaveLength(2);
      expect(groupNode.expanded).toBe(false);
    }

    // w4 is alone in its level, so no group node for level 3
    const group3 = layout.nodes.find((n) => n.kind === 'group' && n.id === 'done:3');
    expect(group3).toBeUndefined();
  });

  it('redirects collapsed edges without duplicates and handles expansion correctly', () => {
    const rows = [
      row('lead', { role: 'lead' }),
      row('w1', { role: 'worker', state: 'done', dependsOn: ['lead'] }),
      row('w2', { role: 'worker', state: 'done', dependsOn: ['lead'] }),
      row('critic', { role: 'critic', dependsOn: ['w1', 'w2'] }),
    ];

    // Collapsed (default)
    const collapsedLayout = treeLayout(rows, 1000);
    const groupEdge = collapsedLayout.edges.find((e) => e.from === 'lead' && e.to === 'done:1');
    const criticEdge = collapsedLayout.edges.find((e) => e.from === 'done:1' && e.to === 'critic');
    expect(groupEdge).toBeDefined();
    expect(criticEdge).toBeDefined();
    // No duplicate edges from lead to done:1
    const leadToGroupEdges = collapsedLayout.edges.filter((e) => e.from === 'lead' && e.to === 'done:1');
    expect(leadToGroupEdges).toHaveLength(1);

    // Expanded
    const expandedLayout = treeLayout(rows, 1000, false, new Set(['done:1']));
    const groupNode = expandedLayout.nodes.find((n) => n.kind === 'group');
    expect(groupNode?.expanded).toBe(true);
    expect(expandedLayout.nodes.some((n) => n.id === 'w1')).toBe(true);
    expect(expandedLayout.nodes.some((n) => n.id === 'w2')).toBe(true);
  });

  it('ignores unknown dependsOn IDs and gives an empty layout for empty rows', () => {
    const rows = [row('w1', { dependsOn: ['unknown-id'] })];
    const layout = treeLayout(rows, 800);
    expect(layout.nodes).toHaveLength(1);
    expect(layout.edges).toHaveLength(0);

    const emptyLayout = treeLayout([], 800);
    expect(emptyLayout.nodes).toHaveLength(0);
    expect(emptyLayout.edges).toHaveLength(0);
  });

  it('correctly sets fits to true in wide box and false in narrow box', () => {
    const rows = Array.from({ length: 5 }, (_, i) => row(`w${i}`, { dependsOn: i > 0 ? [`w${i - 1}`] : [] }));
    const wideLayout = treeLayout(rows, 2000);
    expect(wideLayout.fits).toBe(true);

    const narrowLayout = treeLayout(rows, 100);
    expect(narrowLayout.fits).toBe(false);
  });
});
