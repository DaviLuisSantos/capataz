// The orbit of the agents: the hub with how far the request is and its time, and the agents around it.
import { STATE_LABEL, agentName, agentWho, type AgentRow } from '../agents';
import { dur, workerShort } from '../fmt';
import { t } from '../i18n';
import { AgentMark, describe, toneOf, type AgentTone, type VisualProps } from './common';
import { orbitLayout, type OrbitNode } from './orbitLayout';

/** The space between a link and what it joins. */
const GAP = 4;

/** The lines under a mark: name and provider, or in the big orbit also the model and what it does. */
function lines(row: AgentRow, big: boolean): string[] {
  const provider = row.provider ? workerShort(row.provider) : '';
  if (!big) return [agentName(row), provider];
  if (row.role === 'scout') return [agentName(row), agentWho(row)];
  const state = [STATE_LABEL[row.state], row.durationMs != null && !row.active ? dur(row.durationMs) : ''].filter(Boolean).join(' ');
  return [[agentName(row), provider].filter(Boolean).join(' · '), row.model ?? '', row.action || state];
}

function hubTone(rows: AgentRow[]): AgentTone {
  if (rows.some((r) => r.needsYou)) return 'wait';
  if (rows.some((r) => toneOf(r) === 'run')) return 'run';
  if (rows.some((r) => r.state === 'failed')) return 'bad';
  return rows.length > 0 && rows.every((r) => r.state === 'done' || r.state === 'skipped') ? 'ok' : 'idle';
}

/** The straight line between the edges of two circles, or null when they leave no room for one. */
function link(from: { x: number; y: number; r: number }, to: OrbitNode): string | null {
  const dx = to.x - from.x;
  const dy = to.y - from.y;
  const len = Math.hypot(dx, dy);
  const start = from.r + GAP;
  const end = len - to.d / 2 - GAP;
  if (end <= start) return null;
  const at = (n: number) => `${(from.x + (dx / len) * n).toFixed(1)} ${(from.y + (dy / len) * n).toFixed(1)}`;
  return `M${at(start)} L${at(end)}`;
}

export function Orbit(p: VisualProps & { width: number; big?: boolean; percent: number; time: string }) {
  const { rows, selected, onSelect, lit, onHover, width, percent, time } = p;
  const big = !!p.big;
  if (!width) return null;
  const g = orbitLayout(rows, width, big);
  const lead = g.nodes.lead;
  const done = Math.round(Math.min(100, Math.max(0, percent)));

  const links = rows.flatMap((row) => {
    const node = g.nodes[row.id];
    const from = row.role === 'scout' && lead ? { x: lead.x, y: lead.y, r: lead.d / 2 } : g.hub;
    const path = link(from, node);
    return path ? [{ row, path }] : [];
  });

  return (
    <div class={`orbit${big ? ' is-big' : ''}`} role="group" aria-label={t('shell.agentMap.label')}
      style={{ width: `${g.width}px`, height: `${g.height}px` }}>
      <svg class="orbit-links" width={g.width} height={g.height} aria-hidden="true">
        {links.map(({ row, path }) => {
          // Dashed while its agent has not started; once it does, the line grows.
          const ghost = row.state === 'waiting' && !row.active && toneOf(row) === 'idle';
          return (
            <g key={row.id} class={`orbit-t-${toneOf(row)}${lit && !lit.has(row.id) ? ' orbit-dim' : ''}`}>
              <path class={`orbit-link${ghost ? ' orbit-ghost' : ''}`} d={path} pathLength={ghost ? undefined : 1} />
              {row.active && <circle class="orbit-dot" r="3.5" style={`offset-path: path('${path}')`} />}
            </g>
          );
        })}
      </svg>
      <div class={`orbit-hub orbit-t-${hubTone(rows)}`} role="progressbar" aria-label={time}
        aria-valuemin={0} aria-valuemax={100} aria-valuenow={done}
        style={`left: ${g.hub.x - g.hub.r}px; top: ${g.hub.y - g.hub.r}px; width: ${2 * g.hub.r}px; height: ${2 * g.hub.r}px; --orbit-done: ${done}%`}>
        <span class="orbit-time">{time}</span>
      </div>
      {rows.map((row) => {
        const n = g.nodes[row.id];
        const left = n.x - n.d / 2;
        const top = n.y - n.d / 2;
        return (
          <button key={row.id} type="button"
            class={`orbit-node orbit-t-${toneOf(row)}${selected === row.id ? ' orbit-selected' : ''}${lit && !lit.has(row.id) ? ' orbit-dim' : ''}`}
            style={{ left: `${left}px`, top: `${top}px`, width: `${n.d}px`, height: `${n.d}px` }}
            aria-label={describe(row).join(', ')} aria-pressed={selected === row.id}
            onClick={() => onSelect(row.id)}
            onPointerEnter={() => onHover?.(row.id)} onPointerLeave={() => onHover?.(null)}
            onFocus={() => onHover?.(row.id)} onBlur={() => onHover?.(null)}>
            <AgentMark row={row} size={n.d} />
            {row.needsYou && <span class="orbit-you" aria-hidden="true">!</span>}
            <span class={`orbit-label is-${n.label.align}`}
              style={{ left: `${n.label.x - left}px`, top: `${n.label.y - top}px`, width: `${n.label.w}px` }}>
              {/* The first line is the name; the third, only in the big orbit, what it does. */}
              {lines(row, big).map((text, i) => text && (
                <span key={i} class={`orbit-line${i === 0 ? ' is-name' : i === 2 ? ' is-doing' : ''}`}>{text}</span>
              ))}
            </span>
          </button>
        );
      })}
    </div>
  );
}
