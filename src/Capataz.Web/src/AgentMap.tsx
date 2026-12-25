// The agents of a request on one line, joined by the thread of the work: solid where it has passed, dashed ahead.
// It stands in for the drawing of the conversation while that one is out of sight.
import { useLayoutEffect, useRef } from 'preact/hooks';
import { STATE_LABEL, agentName, agentRows, agentWho, graphItems, isOver, speaks, type AgentRow } from './agents';
import { t } from './i18n';
import { levels } from './panel/teamGraph';
import { jobData } from './store';
import type { JobState } from './types';
import { Elapsed, Icon } from './ui';
import { AgentMark, describe, passed } from './visualizer/common';
import { visualId } from './visualizer/JobVisualizer';
import { visualInView } from './visualizer/state';

export function AgentMap({ k, job, onSelect }: { k: string; job: JobState; onSelect?: (id: string) => void }) {
  const data = jobData.value[job.id];
  const rows = agentRows(job, data?.events ?? [], data?.calls ?? {}, Date.now());
  if (rows.length === 0) return null;
  if (job.question || job.chat) return <Author row={rows[0]} onSelect={onSelect} />;
  // Unknown while the conversation has no drawing of the request: nobody has started yet.
  const inView = visualInView.value[`${k}:${job.id}`];
  if (isOver(job) || inView) return null;

  return (
    <section class="plan-bar agents" aria-label={t('shell.agentMap.label')}>
      <div class="agents-head">
        <Line rows={rows} onSelect={onSelect} />
        {inView === false && (
          <button type="button" class="agents-toggle" title={t('shell.agentMap.goTo')} aria-label={t('shell.agentMap.goTo')}
            onClick={() => document.getElementById(visualId(k, job.id))?.scrollIntoView({ block: 'nearest' })}>
            <Icon name="eye" size={14} />
          </button>
        )}
      </div>
    </section>
  );
}

/** A question or a chat: no thread and no map, only who is answering and what it is doing. */
function Author({ row, onSelect }: { row: AgentRow; onSelect?: (id: string) => void }) {
  const text = describe(row);
  return (
    <section class="plan-bar agents" aria-label={t('shell.agentMap.label')}>
      <div class="agents-head">
        <ol class="agents-line" style={{ '--marks': '34', '--acting': '1' }}>
          <li class="agents-stage">
            <button type="button" class="agent" title={text.join('\n')} aria-label={text.join(', ')} onClick={() => onSelect?.(row.id)}>
              <AgentMark row={row} />
              <span class="agent-name">{agentWho(row) || agentName(row)} · {STATE_LABEL[row.state]}</span>
              {row.action && <span class={`agent-action mono${row.active && !row.needsYou ? '' : ' is-idle'}`}>{row.action}</span>}
              {row.active && row.startedAt && <span class="agent-time mono"><Elapsed since={row.startedAt} /></span>}
            </button>
          </li>
        </ol>
      </div>
    </section>
  );
}

/** One line, always: only who has something to say carries a name, and what does not fit scrolls sideways. */
function Line({ rows, onSelect }: { rows: AgentRow[]; onSelect?: (id: string) => void }) {
  const line = useRef<HTMLOListElement>(null);
  // Agents that can work at the same time share a stage; the thread runs between stages.
  const level = levels(graphItems(rows));
  const byLevel: AgentRow[][] = [];
  for (const r of rows) (byLevel[level[r.id] ?? 0] ??= []).push(r);
  // A plan that waits for itself can leave a level empty.
  const stages = byLevel.filter(Boolean);
  const acting = rows.filter((r) => r.action).length;

  // The work moved to another agent: bring it into view when the line is longer than the pane.
  const focus = (rows.find((r) => r.needsYou) ?? rows.find((r) => r.active))?.id;
  useLayoutEffect(() => {
    const el = line.current;
    const agent = el?.querySelector<HTMLElement>('.is-focus');
    if (!el || !agent) return;
    const a = agent.getBoundingClientRect(), box = el.getBoundingClientRect();
    if (a.left < box.left || a.right > box.right) el.scrollLeft += a.left - box.left - 24;
  }, [focus]);

  return (
    <ol ref={line} class="agents-line"
      style={{ '--marks': String(rows.length * 34 + stages.length * 20), '--acting': String(Math.max(1, acting)) }}>
      {stages.map((stage, i) => (
        <li key={stage[0].id} class={`agents-stage${i > 0 && stages[i - 1].every(passed) ? ' is-reached' : ''}`}>
          {stage.map((r) => {
            const text = describe(r);
            return (
              <button key={r.id} type="button" class={`agent${r.id === focus ? ' is-focus' : ''}`}
                title={text.join('\n')} aria-label={text.join(', ')} onClick={() => onSelect?.(r.id)}>
                <AgentMark row={r} />
                {speaks(r) && <span class="agent-name">{agentName(r)}</span>}
                {r.action && <span class={`agent-action mono${r.active && !r.needsYou ? '' : ' is-idle'}`}>{r.action}</span>}
                {r.active && r.startedAt && <span class="agent-time mono"><Elapsed since={r.startedAt} /></span>}
              </button>
            );
          })}
        </li>
      ))}
    </ol>
  );
}
