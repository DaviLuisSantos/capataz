// The agents as a tree of cards, from top to bottom, joined by the curves of who waits for whom.
import { useState } from 'preact/hooks';
import { STATE_LABEL, agentName, agentWho, type AgentRow } from '../agents';
import { dur } from '../fmt';
import { t } from '../i18n';
import { Icon } from '../ui';
import { AgentMark, describe, passed, toneOf, useNow, type VisualProps } from './common';
import { litChain, treeLayout, type TreeCard, type TreeEdge, type TreeGroup } from './tree';

const running = (r: AgentRow): boolean => r.active || r.state === 'verifying';

/** Without `lit`, it lights by itself the chain of the selected agent, or else of the one under the pointer. */
export function TreeGraph(p: VisualProps & { width: number }) {
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set());
  const [hovered, setHovered] = useState<string | null>(null);
  const now = useNow(p.rows.some(running));
  const g = treeLayout(p.rows, p.width, open);
  const lit = p.lit !== undefined ? p.lit : litChain(p.rows, p.selected) ?? litChain(p.rows, hovered);

  const hover = (id: string | null) => {
    setHovered(id);
    p.onHover?.(id);
  };
  const toggle = (id: string) => {
    // The cards of the group may leave without telling that the pointer or the focus left them.
    hover(null);
    setOpen((cur) => {
      const next = new Set(cur);
      if (!next.delete(id)) next.add(id);
      return next;
    });
  };

  return (
    <div class="tree-scroll">
      <div class="tree-canvas" role="group" aria-label={t('shell.agentMap.label')} style={{ width: `${g.width}px`, height: `${g.height}px` }}>
        <svg class="tree-lines" width={g.width} height={g.height} aria-hidden="true">
          {g.edges.map((e) => <Edge key={e.key} edge={e} lit={lit} />)}
        </svg>
        {g.nodes.map((n) => (n.kind === 'group'
          ? <Group key={n.id} node={n} dim={!!lit && !n.ids.some((id) => lit.has(id))} onToggle={toggle} />
          : <Card key={n.id} node={n} now={now} selected={p.selected === n.id} dim={!!lit && !lit.has(n.id)}
              onSelect={p.onSelect} onHover={hover} />))}
      </div>
    </div>
  );
}

/** It takes the tone of who receives it, and is dashed until everyone behind it has finished. */
function Edge({ edge, lit }: { edge: TreeEdge; lit: ReadonlySet<string> | null }) {
  const end = edge.pairs.map(([, to]) => to).find((r) => r.active) ?? edge.pairs[0][1];
  const ahead = edge.pairs.some(([from]) => !passed(from));
  const dim = !!lit && !edge.pairs.some(([from, to]) => lit.has(from.id) && lit.has(to.id));
  return (
    <g class={`tree-link is-${toneOf(end)}${dim ? ' is-dim' : ''}`}>
      <path class={`tree-edge ${ahead ? 'is-ahead' : 'is-solid'}`} d={edge.d} pathLength={ahead ? undefined : 1} />
      {end.active && <circle class="tree-dot" r="3.5" style={{ offsetPath: `path('${edge.d}')` }} />}
    </g>
  );
}

const place = (n: TreeCard | TreeGroup) => ({ left: `${n.x}px`, top: `${n.y}px`, width: `${n.w}px`, height: `${n.h}px` });

function Card({ node, now, selected, dim, onSelect, onHover }: {
  node: TreeCard;
  now: number;
  selected: boolean;
  dim: boolean;
  onSelect: (id: string) => void;
  onHover: (id: string | null) => void;
}) {
  const { row } = node;
  const text = describe(row);
  const who = agentWho(row);
  const time = running(row) && row.startedAt ? Math.max(0, now - Date.parse(row.startedAt)) : row.durationMs;
  return (
    <button type="button" class={`tree-card is-${toneOf(row)}${row.role === 'lead' ? ' is-root' : ''}${dim ? ' is-dim' : ''}`}
      style={place(node)} title={text.join('\n')} aria-label={text.join(', ')} aria-pressed={selected}
      onClick={() => onSelect(row.id)}
      onMouseEnter={() => onHover(row.id)} onMouseLeave={() => onHover(null)}
      onFocus={() => onHover(row.id)} onBlur={() => onHover(null)}>
      <span class="tree-head">
        <AgentMark row={row} size={22} />
        <span class="tree-id">
          <b class="tree-name">{agentName(row)}</b>
          {who && <span class="tree-who">{who}</span>}
        </span>
        {time !== null && <span class="tree-time mono">{dur(time)}</span>}
      </span>
      <span class="tree-body"><span class="tree-title">{row.title}</span></span>
      <span class="tree-foot">{row.action || STATE_LABEL[row.state]}</span>
    </button>
  );
}

function Group({ node, dim, onToggle }: { node: TreeGroup; dim: boolean; onToggle: (id: string) => void }) {
  return (
    <button type="button" class={`tree-group${dim ? ' is-dim' : ''}`} style={place(node)} aria-expanded={node.open}
      title={node.ids.join(', ')} onClick={() => onToggle(node.id)}>
      <span class="tree-group-count">{t('shell.agentMap.group.done', { n: node.ids.length })}</span>
      <span class="tree-group-act">
        {t(node.open ? 'shell.agentMap.group.collapse' : 'shell.agentMap.group.expand')}
        <Icon name={node.open ? 'chevronDown' : 'chevron'} size={12} />
      </span>
    </button>
  );
}
