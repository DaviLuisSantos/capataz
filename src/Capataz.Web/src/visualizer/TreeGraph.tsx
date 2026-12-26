// The agents as a tree from top to bottom: a card each, joined by the curves of who waits for whom.
import { useState } from 'preact/hooks';
import { STATE_LABEL, agentName, graphItems, type AgentRow } from '../agents';
import { dur, workerShort } from '../fmt';
import { t } from '../i18n';
import { chain } from '../panel/teamGraph';
import { Elapsed } from '../ui';
import { AgentMark, describe, toneOf, type VisualProps } from './common';
import { treeLayout, type TreeGroup, type TreeNode } from './tree';

/** The size of the mark in the head of a card. */
const MARK = 20;

export function TreeGraph({ rows, selected, onSelect, lit, onHover, width }: VisualProps & { width: number }) {
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set());
  const [hovered, setHovered] = useState<string | null>(null);
  if (!width) return null;

  const g = treeLayout(rows, width, expanded);
  const byId = new Map(rows.map((r) => [r.id, r]));

  // Undefined: the graph follows its own hover or selection; null: nothing is dimmed.
  const focus = hovered ?? selected;
  let chosen: ReadonlySet<string> | null = null;
  if (lit !== undefined) chosen = lit;
  else if (focus && byId.has(focus)) {
    const { up, down } = chain(graphItems(rows), focus);
    chosen = new Set([focus, ...up, ...down]);
  }
  const on = chosen;
  const isLit = (ids: string[]) => on !== null && ids.some((id) => on.has(id));
  const dimmed = (ids: string[]) => on !== null && !isLit(ids);

  const hover = (id: string | null) => {
    setHovered(id);
    onHover?.(id);
  };
  const toggle = (id: string) => setExpanded((prev) => {
    const next = new Set(prev);
    if (!next.delete(id)) next.add(id);
    return next;
  });

  // The agents that a collapsed group stands for have no card of their own.
  const hidden = new Set(g.groups.filter((x) => !x.expanded).flatMap((x) => x.ids));

  return (
    <div class="tree" role="group" aria-label={t('shell.agentMap.label')}>
      <div class="tree-canvas" style={{ width: `${g.width}px`, height: `${g.height}px` }}>
        <svg class="tree-edges" width={g.width} height={g.height} aria-hidden="true">
          {g.edges.map((e) => {
            const end = byId.get(e.toIds[0]);
            const tone = end ? toneOf(end) : 'idle';
            const state = !on ? '' : isLit(e.fromIds) && isLit(e.toIds) ? ' is-lit' : ' is-dim';
            const moving = e.toIds.some((id) => byId.get(id)?.active);
            return (
              <path key={`${e.from}->${e.to}`} class={`tree-edge t-${tone}${moving ? ' is-moving' : ''}${state}`} d={e.path} />
            );
          })}
        </svg>
        {g.nodes.filter((n) => !hidden.has(n.id)).map((n) => (
          <Card key={n.id} node={n} selected={selected === n.id} lit={isLit([n.id])} dim={dimmed([n.id])}
            onSelect={onSelect} onHover={hover} />
        ))}
        {g.groups.map((x) => (
          <Group key={x.id} group={x} selected={!!selected && x.ids.includes(selected)}
            lit={isLit(x.ids)} dim={dimmed(x.ids)} onToggle={toggle} />
        ))}
      </div>
    </div>
  );
}

function Card({ node, selected, lit, dim, onSelect, onHover }: {
  node: TreeNode;
  selected: boolean;
  lit: boolean;
  dim: boolean;
  onSelect: (id: string) => void;
  onHover: (id: string | null) => void;
}) {
  const { row } = node;
  const text = describe(row);
  const who = [row.provider && workerShort(row.provider), row.model].filter(Boolean).join(' · ');
  const classes = ['tree-card', `t-${toneOf(row)}`];
  if (row.role === 'lead') classes.push('is-root');
  if (selected) classes.push('is-selected');
  if (lit) classes.push('is-lit');
  if (dim) classes.push('is-dim');
  return (
    <button type="button" class={classes.join(' ')}
      style={{ left: `${node.x}px`, top: `${node.y}px`, width: `${node.w}px`, height: `${node.h}px` }}
      title={text.join('\n')} aria-label={text.join(', ')} aria-pressed={selected}
      onClick={() => onSelect(row.id)}
      onMouseEnter={() => onHover(row.id)} onMouseLeave={() => onHover(null)}
      onFocus={() => onHover(row.id)} onBlur={() => onHover(null)}>
      <span class="tree-head">
        <AgentMark row={row} size={MARK} />
        <span class="tree-who">
          <span class="tree-name">{agentName(row)}</span>
          {who && <span class="tree-model">{who}</span>}
        </span>
        <Time row={row} />
      </span>
      <span class="tree-title">{row.title}</span>
      <span class="tree-foot">
        <span class="tree-sign" aria-hidden="true" />
        <span class="tree-action">{row.action || STATE_LABEL[row.state]}</span>
      </span>
    </button>
  );
}

/** The time it has been running, or what it took; nothing when it is not known. */
function Time({ row }: { row: AgentRow }) {
  if (row.active && row.startedAt) return <span class="tree-time"><Elapsed since={row.startedAt} /></span>;
  if (row.durationMs != null) return <span class="tree-time">{dur(row.durationMs)}</span>;
  return null;
}

function Group({ group, selected, lit, dim, onToggle }: {
  group: TreeGroup;
  selected: boolean;
  lit: boolean;
  dim: boolean;
  onToggle: (id: string) => void;
}) {
  const classes = ['tree-group', 't-ok'];
  if (group.expanded) classes.push('is-open');
  if (selected) classes.push('is-selected');
  if (lit) classes.push('is-lit');
  if (dim) classes.push('is-dim');
  return (
    <button type="button" class={classes.join(' ')} aria-expanded={group.expanded}
      style={{ left: `${group.x}px`, top: `${group.y}px`, width: `${group.w}px`, height: `${group.h}px` }}
      onClick={() => onToggle(group.id)}>
      {t(group.expanded ? 'shell.agentMap.doneCollapse' : 'shell.agentMap.doneExpand', { n: group.count })}
    </button>
  );
}
