import { describe, expect, it } from 'vitest';
import type { AgentRow } from '../agents';
import { flowLayout } from './flow';

const row = (id: string, over: Partial<AgentRow> = {}): AgentRow => ({
  id, role: 'worker', title: id, provider: 'codex', model: null, state: 'waiting', active: false, needsYou: false, action: '',
  startedAt: null, durationMs: null, dependsOn: [], swap: null, ...over,
});

const request = (parts: number): AgentRow[] => {
  const scouts = ['explorer', 'explorer-2', 'explorer-3'];
  const ids = Array.from({ length: parts }, (_, i) => `T${i + 1}`);
  return [
    row('lead', { role: 'lead', dependsOn: scouts }),
    ...scouts.map((id) => row(id, { role: 'scout' })),
    ...ids.map((id) => row(id, { dependsOn: ['lead'] })),
    row('tests', { role: 'tests', dependsOn: ids }),
    row('critic', { role: 'critic', dependsOn: ['tests'] }),
  ];
};

describe('flowLayout', () => {
  it('fits a request with explorers and parts, the plan between them and no words over each other', () => {
    const g = flowLayout(request(3), 800);
    expect([g.fits, g.width]).toEqual([true, 800]);
    expect(g.nodes.explorer.x).toBeLessThan(g.nodes.lead.x);
    expect(g.nodes.lead.x).toBeLessThan(g.nodes.T1.x);
    // A circle and the three lines under it.
    const boxes = Object.values(g.nodes).map((n) => ({
      left: n.x - g.labelW / 2, right: n.x + g.labelW / 2, top: n.y - n.d / 2, bottom: n.y + n.d / 2 + 4 + 3 * 14,
    }));
    const over = boxes.flatMap((a, i) => boxes.slice(i + 1).filter((b) =>
      a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom));
    expect(over).toEqual([]);
    expect(boxes.every((b) => b.top >= 0 && b.bottom <= g.height && b.left >= 0 && b.right <= g.width)).toBe(true);
  });

  it('does not fit a narrow pane nor more parts than a graph can hold', () => {
    expect(flowLayout(request(3), 420).fits).toBe(false);
    expect(flowLayout(request(9), 1600).fits).toBe(false);
  });
});
