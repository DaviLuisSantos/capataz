import { describe, expect, it } from 'vitest';
import type { AgentRow } from '../agents';
import { labelHeight, orbitLayout } from './orbitLayout';

const row = (id: string, over: Partial<AgentRow> = {}): AgentRow => ({
  id, role: 'worker', title: id, provider: 'codex', model: null, state: 'waiting', active: false, needsYou: false, action: '',
  startedAt: null, durationMs: null, dependsOn: [], swap: null, ...over,
});

const running = { state: 'running', active: true } as const;
const ring = [
  row('T1', running), row('T2', running), row('T3'),
  row('tests', { role: 'tests', provider: null }), row('critic', { role: 'critic' }),
];
const all = [
  row('explorer', { role: 'scout', ...running }), row('explorer-2', { role: 'scout' }), row('explorer-3', { role: 'scout' }),
  row('lead', { role: 'lead', ...running }), ...ring,
];

/** What is wrong with a layout: agents out of the drawing, and labels over another label or a mark. */
function problems(rows: AgentRow[], width: number, big: boolean): string[] {
  const g = orbitLayout(rows, width, big);
  const found = g.fits ? [] : ['does not fit'];
  const boxes = rows.map((r) => ({ id: r.id, ...g.nodes[r.id].label, h: labelHeight(r.role, big) }));
  const circles = [
    ...rows.map((r) => ({ id: r.id, x: g.nodes[r.id].x, y: g.nodes[r.id].y, r: g.nodes[r.id].d / 2 })),
    { id: 'hub', ...g.hub },
  ];
  for (const b of boxes) {
    if (b.x < 0 || b.x + b.w > width || b.y < 0 || b.y + b.h > g.height) found.push(`${b.id}: label out`);
    for (const o of boxes) {
      if (o.id > b.id && b.x < o.x + o.w && o.x < b.x + b.w && b.y < o.y + o.h && o.y < b.y + b.h) {
        found.push(`${b.id}: label over the label of ${o.id}`);
      }
    }
    for (const c of circles) {
      const dx = c.x - Math.max(b.x, Math.min(c.x, b.x + b.w));
      const dy = c.y - Math.max(b.y, Math.min(c.y, b.y + b.h));
      if (Math.hypot(dx, dy) < c.r) found.push(`${b.id}: label over the mark of ${c.id}`);
    }
  }
  for (const c of circles) if (c.x - c.r < 0 || c.x + c.r > width) found.push(`${c.id}: mark out`);
  return found;
}

describe('orbitLayout', () => {
  const sizes = [[312, false], [500, false], [840, true]] as const;

  it.each(sizes)('fits explorers, lead, parts, tests and review in %i px', (width, big) => {
    expect(problems(all, width, big)).toEqual([]);
  });

  it.each(sizes)('fits without lead or explorers in %i px', (width, big) => {
    expect(problems(ring, width, big)).toEqual([]);
  });

  it('puts the lead on top and grows who works', () => {
    const g = orbitLayout(all, 500, false);
    expect([g.nodes.lead.x, g.nodes.lead.y < g.hub.y, g.nodes.explorer.y < g.nodes.lead.y]).toEqual([250, true, true]);
    expect([g.nodes.T1.d, g.nodes.T3.d, g.nodes.explorer.d, g.nodes['explorer-2'].d]).toEqual([50, 42, 30, 26]);
  });

  it('gives up over the limit of parts', () => {
    const parts = Array.from({ length: 9 }, (_, i) => row(`T${i + 1}`));
    expect(orbitLayout(parts, 840, true).fits).toBe(false);
  });
});
