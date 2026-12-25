// The agents on a plumb line: one row each, the trunk dropping as far as the work has reached.
import { STATE_LABEL, agentName, type AgentRow } from '../agents';
import { dur, workerShort } from '../fmt';
import { AgentMark, describe, passed, toneOf, useNow, type VisualProps } from './common';

/** Where the trunk runs, and where the marks of the agents that branch off it sit. */
const TRUNK = 22;
const BRANCH = 62;
/** Height of the bend of a branch, above the middle of its row. */
const BEND = 12;

const branches = (r: AgentRow): boolean => r.role === 'scout' || r.role === 'worker';
const running = (r: AgentRow): boolean => r.active || r.state === 'verifying';
/** The trunk goes down to every branch, and to the tests and the critic only once their turn came. */
const reached = (r: AgentRow): boolean => branches(r) || (r.state !== 'waiting' && r.state !== 'skipped');

export function PlumbLine({ rows, selected, onSelect, lit, onHover }: VisualProps) {
  const now = useNow(rows.some(running));

  const startOf = (r: AgentRow): number | null => (r.startedAt ? Date.parse(r.startedAt) : null);
  const lengthOf = (r: AgentRow): number | null => {
    const start = startOf(r);
    return running(r) && start !== null ? Math.max(0, now - start) : r.durationMs;
  };
  const starts = rows.flatMap((r) => startOf(r) ?? []);
  const first = starts.length > 0 ? Math.min(...starts) : now;
  const end = rows.some(running) ? now
    : Math.max(first, ...rows.map((r) => (startOf(r) ?? first) + (r.durationMs ?? 0)));
  const span = Math.max(1, end - first);

  let reach = -1;
  // How many rows, from the top, have nothing left to do.
  let finished = 0;
  rows.forEach((r, i) => {
    if (reached(r)) reach = i;
    if (finished === i && passed(r)) finished = i + 1;
  });

  return (
    <ol class="plumb">
      {rows.map((r, i) => {
        const branch = branches(r);
        const x = branch ? BRANCH : TRUNK;
        const d = r.role === 'scout' ? 28 : 36;
        // The last branch: the trunk stops where its bend starts.
        const turns = branch && i === reach;
        const curve = `M${TRUNK} ${-BEND}Q${TRUNK} 0 ${TRUNK + BEND} 0H${BRANCH - d / 2 - 2}`;
        const start = startOf(r);
        const length = lengthOf(r);
        const provider = r.provider ? workerShort(r.provider) : '';
        const who = (where: string) => provider && (
          <span class={`plumb-who ${where}`}>
            <span class="plumb-provider">{provider}</span>
            {r.model && <span class="plumb-model">{r.model}</span>}
          </span>
        );
        const cls = [
          'plumb-row', `plumb-t-${toneOf(r)}`,
          r.id === selected ? 'is-selected' : '',
          lit && !lit.has(r.id) ? 'is-dim' : '',
        ].filter(Boolean).join(' ');

        return (
          <li key={r.id} class={cls}>
            <svg class="plumb-lines" aria-hidden="true">
              {i > 0 && i <= reach && (turns ? (
                // Shifted up as a whole, so it ends above the middle of a row of any height.
                <svg key="in-turn" y={-BEND} width="100%" height="50%">
                  <line class={`plumb-line${finished >= i ? ' is-ok' : ''}`} x1={TRUNK} y1="0" x2={TRUNK} y2="100%" pathLength="1" />
                </svg>
              ) : (
                <line key="in" class={`plumb-line${finished >= i ? ' is-ok' : ''}`} x1={TRUNK} y1="0" x2={TRUNK} y2="50%" pathLength="1" />
              ))}
              {i < reach && (
                <line key="out" class={`plumb-line${finished > i ? ' is-ok' : ''}`} x1={TRUNK} y1="50%" x2={TRUNK} y2="100%" pathLength="1" />
              )}
              {branch && (
                <svg key="branch" y="50%" overflow="visible">
                  <path class="plumb-line is-branch" d={curve} pathLength="1" />
                </svg>
              )}
            </svg>
            <button
              type="button"
              class={`plumb-agent${branch ? ' is-branch' : ''}`}
              aria-label={describe(r).join(', ')}
              aria-pressed={r.id === selected}
              onClick={() => onSelect(r.id)}
              onMouseEnter={() => onHover?.(r.id)}
              onMouseLeave={() => onHover?.(null)}
              onFocus={() => onHover?.(r.id)}
              onBlur={() => onHover?.(null)}
            >
              <span class="plumb-mark" style={{ left: `${x - d / 2}px`, width: `${d}px`, height: `${d}px` }}>
                <AgentMark row={r} size={d} />
              </span>
              <span class="plumb-text">
                <span class="plumb-top">
                  <b class="plumb-name">{agentName(r)}</b>
                  {who('is-narrow')}
                  <span class="plumb-title">{r.title}</span>
                </span>
                <span class="plumb-bottom mono">
                  {who('is-wide')}
                  <span class="plumb-action">{r.action || STATE_LABEL[r.state]}</span>
                </span>
              </span>
              <span class="plumb-track" aria-hidden="true">
                {start !== null && (
                  <span
                    class="plumb-bar"
                    style={{
                      left: `${Math.min(100, Math.max(0, ((start - first) / span) * 100))}%`,
                      width: `${Math.min(100, ((length ?? 0) / span) * 100)}%`,
                    }}
                  />
                )}
              </span>
              <span class="plumb-time mono">{start !== null && length !== null ? dur(length) : ''}</span>
            </button>
            {r.active && (branch || i > 0) && (
              <span class="plumb-walk" aria-hidden="true">
                <span class="plumb-dot" style={{ offsetPath: `path('${branch ? curve : `M${TRUNK} -29V${-d / 2}`}')` }} />
              </span>
            )}
          </li>
        );
      })}
    </ol>
  );
}
