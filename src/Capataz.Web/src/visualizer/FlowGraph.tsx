// The agents as a graph in the conversation: a circle each, joined by the curves of who waits for whom.
import { STATE_LABEL, agentName, agentWho, type AgentRow } from '../agents';
import { dur, workerShort } from '../fmt';
import { AgentMark, describe, passed, toneOf, type VisualProps } from './common';
import { flowLayout } from './flow';

/** How far from its circle a line starts and ends. */
const CLEAR = 3;

export function FlowGraph(p: VisualProps & { width: number }) {
  const g = flowLayout(p.rows, p.width);
  const byId = new Map(p.rows.map((r) => [r.id, r]));
  const dimmed = (id: string) => !!p.lit && !p.lit.has(id);

  const edges = p.rows.flatMap((r) => r.dependsOn.flatMap((id) => {
    const dep = byId.get(id);
    if (!dep) return [];
    // An explorer is sent out by who waits for it, so its line is drawn from there.
    const sent = dep.role === 'scout';
    const [start, end] = sent ? [r, dep] : [dep, r];
    const from = g.nodes[start.id], to = g.nodes[end.id];
    const side = to.x >= from.x ? 1 : -1;
    const x1 = from.x + side * (from.d / 2 + CLEAR), x2 = to.x - side * (to.d / 2 + CLEAR);
    const mid = (x2 - x1) * 0.5;
    return [{
      key: `${id}->${r.id}`,
      d: `M ${x1} ${from.y} C ${x1 + mid} ${from.y}, ${x2 - mid} ${to.y}, ${x2} ${to.y}`,
      tone: toneOf(end),
      ahead: sent ? dep.state === 'waiting' : !passed(dep),
      moving: end.active,
      back: sent && dep.state === 'done',
      dim: dimmed(id) || dimmed(r.id),
    }];
  }));

  return (
    <div class="flow-scroll">
      <div class="flow-canvas" style={{ width: `${g.width}px`, height: `${g.height}px` }}>
        <svg class="flow-lines" width={g.width} height={g.height} aria-hidden="true">
          {edges.map((e) => (
            <g key={e.key} class={`flow-link is-${e.tone}${e.dim ? ' is-dim' : ''}`}>
              <path class={`flow-edge ${e.ahead ? 'is-ahead' : 'is-solid'}`} d={e.d} pathLength={e.ahead ? undefined : 1} />
              {e.moving && <circle class="flow-dot" r="3.5" style={{ offsetPath: `path('${e.d}')` }} />}
              {e.back && <circle class="flow-back" r="3.5" style={{ offsetPath: `path('${e.d}')` }} />}
            </g>
          ))}
        </svg>
        {p.rows.map((r) => (
          <Node key={r.id} row={r} at={g.nodes[r.id]} width={g.labelW} selected={p.selected === r.id} dim={dimmed(r.id)}
            onSelect={p.onSelect} onHover={p.onHover} />
        ))}
      </div>
    </div>
  );
}

function Node({ row, at, width, selected, dim, onSelect, onHover }: {
  row: AgentRow;
  at: { x: number; y: number; d: number };
  width: number;
  selected: boolean;
  dim: boolean;
  onSelect: (id: string) => void;
  onHover?: (id: string | null) => void;
}) {
  const text = describe(row);
  const scout = row.role === 'scout';
  const name = [agentName(row), !scout && row.provider && workerShort(row.provider)].filter(Boolean).join(' · ');
  const second = scout ? agentWho(row) : row.model;
  const third = row.action
    || [STATE_LABEL[row.state], row.durationMs != null && !row.active ? dur(row.durationMs) : ''].filter(Boolean).join(' ');
  return (
    <button type="button" class={`flow-node is-${toneOf(row)}${dim ? ' is-dim' : ''}`}
      style={{ left: `${at.x - width / 2}px`, top: `${at.y - at.d / 2}px`, width: `${width}px` }}
      title={text.join('\n')} aria-label={text.join(', ')} aria-pressed={selected}
      onClick={() => onSelect(row.id)}
      onMouseEnter={() => onHover?.(row.id)} onMouseLeave={() => onHover?.(null)}
      onFocus={() => onHover?.(row.id)} onBlur={() => onHover?.(null)}>
      <AgentMark row={row} size={at.d} />
      <span class="flow-name">{name}</span>
      {second && <span class="flow-model">{second}</span>}
      {!scout && <span class="flow-action">{third}</span>}
    </button>
  );
}
