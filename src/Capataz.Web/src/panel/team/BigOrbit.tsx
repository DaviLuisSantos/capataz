// The orbit over the whole conversation, opened from the team tab of the side panel.
import { useEffect, useRef } from 'preact/hooks';
import { agentRows, isOver } from '../../agents';
import { t } from '../../i18n';
import { openPanel, panels, type PanelState } from '../../panel';
import { activeDiff, focused, jobData } from '../../store';
import type { Thread } from '../../types';
import { bigOrbit, progress, setBigOrbit, titleOf } from '../../visualizer/state';
import { setActivityFilter } from '../ActivityTab';
import { teamItems } from '../teamGraph';
import { TeamGraph } from './TeamGraph';

export function BigOrbit({ k, thread }: { k: string; thread: Thread | null }) {
  const state = panels.value[k];
  const on = !!bigOrbit.value[k];

  // Leaving the team tab or closing the panel undoes it.
  useEffect(() => { if (on && state?.tab !== 'team') setBigOrbit(k, false); }, [k, on, state?.tab]);

  if (!on || state?.tab !== 'team') return null;
  return <Cover k={k} thread={thread} state={state} />;
}

function Cover({ k, thread, state }: { k: string; thread: Thread | null; state: PanelState }) {
  const ref = useRef<HTMLElement>(null);
  const reduce = useRef<HTMLButtonElement>(null);

  // The focus comes in with the orbit and goes back to the button that opened it.
  useEffect(() => {
    const pane = ref.current?.closest('.pane');
    reduce.current?.focus();
    return () => pane?.querySelector<HTMLElement>('.team-enlarge')?.focus();
  }, []);

  useEffect(() => {
    // Captured on the document: the side panel, under the orbit, would close with the same Esc.
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented || e.isComposing) return;
      const root = ref.current;
      if (!root) return;
      if (activeDiff.value || document.querySelector('.side.open, .modal-back, .menu-pop, .topbar-pop, .quota-pop, .thread-menu')) return;
      const pane = (e.target as Element | null)?.closest?.('.pane');
      if (pane ? pane !== root.closest('.pane') : focused.value !== k) return;
      // A selection is let go first, by the graph's own handler.
      if (root.querySelector('[aria-pressed="true"]')) return;
      e.preventDefault();
      e.stopPropagation();
      setBigOrbit(k, false);
    };
    document.addEventListener('keydown', onKey, true);
    return () => document.removeEventListener('keydown', onKey, true);
  }, [k]);

  const id = state.jobId ?? thread?.jobs.at(-1)?.id;
  const data = id ? jobData.value[id] : undefined;
  const job = data?.j;
  const rows = job ? agentRows(job, data?.events ?? [], data?.calls ?? {}, Date.now()) : [];
  const done = job && !isOver(job) ? progress(rows) : '';

  const onOpen = (sub: string) => {
    setActivityFilter(k, id!, sub);
    openPanel(k, { ...state, jobId: id, tab: 'activity' });
  };

  return (
    <section ref={ref} class="team-big" aria-label={t('job.teamGraphView.title')}>
      <div class="team-big-head">
        <strong>{job ? titleOf(job, rows) : ''}</strong>
        {done && <span class="team-big-count">{done}</span>}
        <button ref={reduce} type="button" class="btn btn-sm" onClick={() => setBigOrbit(k, false)}>
          {t('job.teamGraphView.reduce')}
        </button>
      </div>
      <div class="team-big-body">
        {job && <TeamGraph key={job.id} k={k} job={job} items={teamItems(job)} onOpen={onOpen} big />}
      </div>
    </section>
  );
}
