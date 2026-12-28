// The agents of a request in the team tab: the tree, or the plumb line when it has no room, and the details of one of them.
import { useEffect, useRef, useState } from 'preact/hooks';
import { STATE_LABEL, agentName, agentRows, agentWho, isOver, type AgentRow } from '../../agents';
import { providerModelLabel, routeFor } from '../../fmt';
import { t } from '../../i18n';
import { jobData } from '../../store';
import type { JobState } from '../../types';
import { passed, useNow, useWidth } from '../../visualizer/common';
import { PlumbLine } from '../../visualizer/PlumbLine';
import { bigOrbit, setBigOrbit, tooMany } from '../../visualizer/state';
import { litChain, treeLayout } from '../../visualizer/tree';
import { TreeGraph } from '../../visualizer/TreeGraph';
import { blockers, notesOf, stageOf, swarmLine, type TeamItem } from '../teamGraph';

interface Props {
  k: string;
  job: JobState;
  items: TeamItem[];
  onOpen: (id: string) => void;
  /** Inside the drawing that covers the conversation, which has its own header. */
  big?: boolean;
  onSelectTask?: (id: string) => void;
}

export function TeamGraph({ k, job, items, onOpen, big, onSelectTask }: Props) {
  const [hoveredId, setHoveredId] = useState<string | null>(null);
  const [pinnedId, setPinnedId] = useState<string | null>(null);
  const wrapRef = useRef<HTMLElement>(null);
  const boxRef = useRef<HTMLDivElement>(null);
  const width = useWidth(boxRef);
  const now = useNow(!isOver(job));
  const data = jobData.value[job.id];
  const rows = agentRows(job, data?.events ?? [], data?.calls ?? {}, now);
  const byRow = new Map(rows.map((r) => [r.id, r]));

  useEffect(() => {
    if (pinnedId && !byRow.has(pinnedId)) setPinnedId(null);
  }, [rows, pinnedId]);

  useEffect(() => {
    if (!pinnedId) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented || e.isComposing) return;
      // Under the big drawing this selection is out of sight, so the Esc is not for it.
      if (!big && bigOrbit.peek()[k]) return;
      const root = wrapRef.current;
      if (!root) return;
      const target = e.target as Element | null;
      const pane = target?.closest?.('.pane');
      if (pane && pane !== root.closest('.pane')) return;
      e.preventDefault();
      e.stopPropagation();
      setPinnedId(null);
    };
    document.addEventListener('keydown', onKey, true);
    return () => document.removeEventListener('keydown', onKey, true);
  }, [pinnedId, big, k]);

  if (rows.length === 0) return null;

  const activeId = pinnedId ?? hoveredId;
  const selected = activeId ? byRow.get(activeId) ?? null : null;
  // Before the box is measured there is nothing to decide between the two.
  const fits = width > 0 && !tooMany(rows) && treeLayout(rows, width).fits;
  const visual = {
    rows,
    selected: pinnedId,
    onSelect: (id: string) => { setPinnedId((cur) => (cur === id ? null : id)); onSelectTask?.(id); },
    lit: litChain(rows, activeId),
    onHover: setHoveredId,
  };

  return (
    <section ref={wrapRef} class="team-sec" aria-label={t('job.teamGraphView.title')}>
      {!big && (
        <>
          <div class="team-head">
            <h3>{t('job.teamGraphView.title')}</h3>
            <button type="button" class="btn btn-sm team-enlarge"
              onClick={() => { setPinnedId(null); setBigOrbit(k, true); }}>
              {t('job.teamGraphView.enlarge')}
            </button>
          </div>
          <p class="team-desc">{t('job.teamGraphView.desc')}</p>
          {swarmLine(job) && <p class="team-desc">{swarmLine(job)}</p>}
        </>
      )}

      <div ref={boxRef} class="team-orbit">
        {width > 0 && (fits
          ? <TreeGraph {...visual} width={width} />
          : <PlumbLine {...visual} />)}
      </div>
      <div class="team-chips">{job.plan?.subtasks.filter(task => task.kind || job.verdicts?.[task.id]).map(task =>
        <button key={task.id} class="team-chip" onClick={() => { setPinnedId(task.id); onSelectTask?.(task.id); }}>
          {task.id} <span class="badge">{task.kind}</span> <span class="badge">{job.verdicts?.[task.id]?.verdict}</span>
        </button>)}</div>

      {selected && <Detail job={job} items={items} row={selected} rows={rows} onOpen={onOpen} />}
    </section>
  );
}

/** A part is told with what the plan says about it; the other agents, with what their row says. */
function Detail({ job, items, row, rows, onOpen }: {
  job: JobState; items: TeamItem[]; row: AgentRow; rows: AgentRow[]; onOpen: (id: string) => void;
}) {
  const byRow = new Map(rows.map((r) => [r.id, r]));
  const item = row.role === 'worker' ? items.find((it) => it.id === row.id) : undefined;
  const route = item ? routeFor(job.routes, `subtask:${item.id}`) : null;
  const who = !item ? agentWho(row)
    : route ? providerModelLabel(route.worker, route.model, route.effort) : providerModelLabel(item.worker);
  const waits = item ? blockers(items, item.id) : row.dependsOn.filter((id) => byRow.has(id) && !passed(byRow.get(id)));
  const releases = (item ? items : rows).filter((x) => x.dependsOn.includes(row.id)).map((x) => x.id);
  const nameOf = (id: string) => {
    const other = byRow.get(id);
    return other ? agentName(other) : id;
  };
  const canOpen = item ? stageOf(item.status) !== 'wait'
    : row.role === 'lead' && !!jobData.value[job.id]?.calls.lead?.length;

  return (
    <div class="team-detail" aria-live="polite">
      <div class="team-detail-head">
        <span class="mono accent">{item ? item.id : agentName(row)}</span>
        <span>{item ? item.title : row.title}</span>
      </div>
      {who && <div class="team-detail-meta">{who}</div>}
      {item ? (
        <>
          {item.addedFor && <div class="team-detail-meta">{t('job.teamGraphView.addedFor', { id: item.addedFor })}</div>}
          {notesOf(item).map((note) => <div key={note} class="team-detail-meta">{note}</div>)}
        </>
      ) : (
        <div class="team-detail-meta">{[STATE_LABEL[row.state], row.action].filter(Boolean).join(' · ')}</div>
      )}
      {canOpen && (
        <button type="button" class="btn btn-sm" onClick={() => onOpen(row.id)}>{t('job.teamGraphView.viewActivity')}</button>
      )}
      <div class="team-detail-rel">
        <div>
          <strong>{t('job.teamGraphView.waitsFor')}</strong>{' '}
          {waits.length === 0 ? (
            t('job.teamGraphView.nothing')
          ) : (
            waits.map((id, idx) => {
              const failed = byRow.get(id)?.state === 'failed';
              return (
                <span key={id} class={failed ? 't-bad' : undefined}>
                  {idx > 0 ? ', ' : ''}
                  <span class="mono">{nameOf(id)}</span>
                  {failed ? ` (${t('job.teamGraphView.failed')})` : ''}
                </span>
              );
            })
          )}
        </div>
        <div>
          <strong>{t('job.teamGraphView.unblocks')}</strong>{' '}
          {releases.length === 0 ? (
            t('job.teamGraphView.noTask')
          ) : (
            releases.map((id, idx) => (
              <span key={id}>
                {idx > 0 ? ', ' : ''}
                <span class="mono">{nameOf(id)}</span>
              </span>
            ))
          )}
        </div>
      </div>
    </div>
  );
}
