// The agents as a top-down tree graph with cards, vertical Bezier curves and collapsible groups.
import { STATE_LABEL, type AgentRow } from '../agents';
import { dur, workerShort } from '../fmt';
import { t } from '../i18n';
import { AgentMark, describe, toneOf, useNow, type VisualProps } from './common';
import { treeLayout } from './tree';

export function TreeGraph(
  p: VisualProps & { width: number; big?: boolean; percent?: number; time?: string }
) {
  const { rows, selected, onSelect, lit, onHover, width, big, percent, time } = p;
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());

  const toggleGroup = (groupId: string) => {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(groupId)) {
        next.delete(groupId);
      } else {
        next.add(groupId);
      }
      return next;
    });
  };

  const g = treeLayout(rows, width, big, expanded);
  const byId = new Map(rows.map((r) => [r.id, r]));

  const dimmed = (id: string) => !!lit && !lit.has(id);

  // Determine if group is dimmed: lit is active if any group member is in lit, or if group itself is in lit
  const groupDimmed = (nodeRows: AgentRow[]) => {
    if (!lit) return false;
    return !nodeRows.some((r) => lit.has(r.id));
  };

  return (
    <div class="tree-scroll" role="group" aria-label={t('shell.agentMap.label')}>
      <div class="tree-canvas" style={{ width: `${g.width}px`, height: `${g.height}px` }}>
        <svg class="tree-lines" width={g.width} height={g.height} aria-hidden="true">
          {g.edges.map((e) => {
            const fromAgent = byId.get(e.from);
            const toAgent = byId.get(e.to);
            const tone = toAgent ? toneOf(toAgent) : fromAgent ? toneOf(fromAgent) : 'idle';
            const dim =
              (e.from.startsWith('done:') ? false : dimmed(e.from)) ||
              (e.to.startsWith('done:') ? false : dimmed(e.to));
            return (
              <path
                key={`${e.from}->${e.to}`}
                class={`tree-edge is-${tone}${dim ? ' is-dim' : ''}`}
                d={e.path}
              />
            );
          })}
        </svg>

        {g.nodes.map((node) => {
          if (node.kind === 'group') {
            const isDim = groupDimmed(node.rows);
            const count = node.rows.length;
            const labelKey = node.expanded ? 'shell.agentMap.tree.collapse' : 'shell.agentMap.tree.expand';
            const label = t(labelKey, { count: String(count) });
            return (
              <button
                key={node.id}
                type="button"
                class={`tree-group${isDim ? ' is-dim' : ''}`}
                style={{
                  left: `${node.x}px`,
                  top: `${node.y}px`,
                  width: `${node.w}px`,
                  height: `${node.h}px`,
                }}
                aria-expanded={node.expanded}
                onClick={(e) => {
                  e.stopPropagation();
                  toggleGroup(node.id);
                }}
                onPointerEnter={() => onHover?.(node.id)}
                onPointerLeave={() => onHover?.(null)}
                onFocus={() => onHover?.(node.id)}
                onBlur={() => onHover?.(null)}
              >
                <span>{label}</span>
                <span aria-hidden="true">{node.expanded ? '▼' : '▶'}</span>
              </button>
            );
          }

          const r = node.row;
          const isDim = dimmed(r.id);
          const isSelected = selected === r.id;
          const tone = toneOf(r);
          const scout = r.role === 'scout';
          const name = [
            r.role === 'lead' && percent != null && time
              ? `${Math.round(Math.min(100, Math.max(0, percent)))}%`
              : agentName(r),
            !scout && r.provider && workerShort(r.provider),
          ]
            .filter(Boolean)
            .join(' · ');

          const activeElapsed = r.active && r.startedAt ? dur(useNow(r.active) - Date.parse(r.startedAt)) : '';
          const durationStr = activeElapsed || (r.durationMs != null ? dur(r.durationMs) : '');
          const footerText = r.action || STATE_LABEL[r.state] || '';

          const text = describe(r);

          return (
            <button
              key={r.id}
              type="button"
              class={`tree-card${node.root ? ' is-root' : ''}${isSelected ? ' is-selected' : ''}${
                isDim ? ' is-dim' : ''
              }`}
              style={{
                left: `${node.x}px`,
                top: `${node.y}px`,
                width: `${node.w}px`,
                height: `${node.h}px`,
              }}
              title={text.join('\n')}
              aria-label={text.join(', ')}
              aria-pressed={isSelected}
              onClick={() => onSelect(r.id)}
              onPointerEnter={() => onHover?.(r.id)}
              onPointerLeave={() => onHover?.(null)}
              onFocus={() => onHover?.(r.id)}
              onBlur={() => onHover?.(null)}
            >
              <div class="tree-head">
                <AgentMark row={r} size={20} />
                <span class="tree-name" title={name}>{name}</span>
                {durationStr && <span class="tree-dur">{durationStr}</span>}
              </div>
              <div class="tree-body">
                <p class="tree-title">{r.title}</p>
              </div>
              <div class={`tree-foot is-${tone}`}>
                <span class="tree-action" title={footerText}>{footerText}</span>
              </div>
            </button>
          );
        })}
      </div>
    </div>
  );
}

import { useState } from 'preact/hooks';
import { agentName } from '../agents';
import { useElapsed } from '../fmt';
