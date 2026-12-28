// The drawing of the agents inside the conversation: a card between the request and its thread, one line when closed.
import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { STATE_LABEL, agentName, agentRows, agentWho, isOver, swapText, type AgentRow } from '../agents';
import { dur } from '../fmt';
import { t } from '../i18n';
import { panels } from '../panel';
import { jobData, loadHistory } from '../store';
import type { JobState } from '../types';
import { Elapsed, Icon } from '../ui';
import { AgentRetry } from './AgentRetry';
import { useWidth } from './common';
import { PlumbLine } from './PlumbLine';
import { progress, setViewChoice, setVisualInView, titleOf, tooMany, viewChoice } from './state';
import { treeLayout } from './tree';
import { TreeGraph } from './TreeGraph';

/** The element of the drawing of a request in a pane, for who wants to scroll to it. */
export const visualId = (k: string, jobId: string): string => `viz-${k}-${jobId}`;

/** It started, waits for a quota or waits for the user: before anyone does, there is nothing to draw. */
const underWay = (r: AgentRow): boolean => !!r.startedAt || r.active || r.needsYou || r.state !== 'waiting' || !!r.action;

export function JobVisualizer({ k, job, onSelect }: { k: string; job: JobState; onSelect: (id: string) => void }) {
  const data = jobData.value[job.id];
  // A question or a chat has one author and nothing to draw.
  const rows = job.question || job.chat ? [] : agentRows(job, data?.events ?? [], data?.calls ?? {}, Date.now());
  const over = isOver(job);
  const shown = rows.length > 0 && (over || rows.some(underWay));
  const team = panels.value[k]?.tab === 'team';
  // What the user chose for this request; opening or closing the team tab goes back to the default.
  const [choice, setChoice] = useState<boolean | null>(null);
  useLayoutEffect(() => { setChoice(null); }, [team]);
  const open = shown && (choice ?? (!over && !team));

  const unread = open && over && data?.history === 'none';
  useEffect(() => { if (unread) void loadHistory(job.id); }, [job.id, unread]);

  // The strip above the composer stands in for the drawing while it is scrolled out of the conversation.
  const root = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const el = root.current;
    if (!el) return;
    const watch = new IntersectionObserver(
      (entries) => setVisualInView(k, job.id, entries[entries.length - 1].isIntersecting),
      { root: el.closest('.pane-scroll') },
    );
    watch.observe(el);
    return () => {
      watch.disconnect();
      setVisualInView(k, job.id, null);
    };
  }, [k, job.id, shown]);

  if (!shown) return null;
  return (
    <div ref={root} id={visualId(k, job.id)} class="viz">
      {open ? <Card job={job} rows={rows} over={over} onSelect={onSelect} onClose={() => setChoice(false)} /> : (
        <button type="button" class="viz-line" aria-expanded={false} title={t('shell.agentMap.open')} onClick={() => setChoice(true)}>
          {over && (
            <span class={`viz-dot is-${job.status === 'failed' ? 'bad' : job.status === 'cancelled' ? 'idle' : 'ok'}`} aria-hidden="true" />
          )}
          <span class="viz-title">{titleOf(job, rows)}</span>
          <span class="viz-progress">{over ? '' : progress(rows)}</span>
          <Icon name="chevron" size={12} />
        </button>
      )}
    </div>
  );
}

/** A component of its own, so the box it measures mounts along with the measuring. */
function Card({ job, rows, over, onSelect, onClose }: {
  job: JobState;
  rows: AgentRow[];
  over: boolean;
  onSelect: (id: string) => void;
  onClose: () => void;
}) {
  const box = useRef<HTMLDivElement>(null);
  const width = useWidth(box);
  const [selected, setSelected] = useState<string | null>(null);
  // Not measured yet, a width of 0 would say the graph does not fit: no view is picked nor can one be chosen.
  const fits = width > 0 && !tooMany(rows) && treeLayout(rows, width).fits;
  const view = width === 0 ? null : fits ? viewChoice.value.fits : viewChoice.value.tight;
  const otherView = t(view === 'graph' ? 'shell.agentMap.view.thread' : 'shell.agentMap.view.graph');
  const pick = (id: string) => setSelected((cur) => (cur === id ? null : id));

  return (
    <section class="viz-card" aria-label={t('shell.agentMap.label')}>
      <div class="viz-head">
        <span class="viz-title">{titleOf(job, rows)}</span>
        <span class="viz-progress">{over ? '' : progress(rows)}</span>
        {view && (
          <button type="button" class="icon-btn viz-btn" title={otherView} aria-label={otherView}
            onClick={() => setViewChoice(fits, view === 'graph' ? 'thread' : 'graph')}>
            <Icon name={view === 'graph' ? 'menu' : 'gitMerge'} size={14} />
          </button>
        )}
        <button type="button" class="icon-btn viz-btn" aria-expanded={true} title={t('shell.agentMap.close')}
          aria-label={t('shell.agentMap.close')} onClick={onClose}>
          <Icon name="chevronDown" size={14} />
        </button>
      </div>
      <div ref={box} class="viz-body">
        {view === 'graph' && <TreeGraph rows={rows} width={width} selected={selected} onSelect={pick} />}
        {view === 'thread' && <PlumbLine rows={rows} selected={selected} onSelect={pick} />}
      </div>
      <Footer job={job} row={footerRow(rows, selected)} onSelect={onSelect} onPin={setSelected} />
    </section>
  );
}

const startedMs = (r: AgentRow): number => (r.startedAt ? Date.parse(r.startedAt) : 0);

/** The agent told about under the drawing: the selected one, or else who needs the user, who started working last, or who waits for something. */
function footerRow(rows: AgentRow[], selected: string | null): AgentRow {
  const latest = rows.filter((r) => r.active && r.role !== 'scout').sort((a, b) => startedMs(b) - startedMs(a))[0];
  return rows.find((r) => r.id === selected) ?? rows.find((r) => r.needsYou) ?? latest
    ?? rows.find((r) => r.state === 'waiting' && r.action) ?? rows[rows.length - 1];
}

function Footer({ job, row, onSelect, onPin }: {
  job: JobState;
  row: AgentRow;
  onSelect: (id: string) => void;
  onPin: (id: string) => void;
}) {
  const who = agentWho(row);
  // Only a subtask with an attempt going on can be redone, and never in a race.
  const retryable = !job.isTerminal && !job.raceSize && row.role === 'worker' && row.active;
  return (
    <div class="viz-foot">
      <p class="viz-who"><b>{agentName(row)}</b> <span>{row.title}</span></p>
      {row.action && <p class={`viz-action mono${row.active && !row.needsYou ? '' : ' is-idle'}`}>{row.action}</p>}
      <p class="viz-meta">
        {who && <span>{who}</span>}
        <span>{STATE_LABEL[row.state]}</span>
        <span class="mono">
          {row.active && row.startedAt ? <Elapsed since={row.startedAt} /> : row.durationMs != null ? dur(row.durationMs) : ''}
        </span>
      </p>
      {row.detail && <p class="viz-note">{row.detail}</p>}
      {row.swap && <p class="viz-note">{swapText(row.swap)}</p>}
      <div class="viz-acts">
        <button type="button" class="btn btn-sm viz-activity" onClick={() => onSelect(row.id)}>{t('shell.agentMap.activity')}</button>
        {/* Using the form holds on to its agent, or the footer could move to another one and drop it. */}
        {retryable && (
          <div key={row.id} class="viz-retry" onClickCapture={() => onPin(row.id)}>
            <AgentRetry jobId={job.id} row={row} />
          </div>
        )}
      </div>
    </div>
  );
}
