import { useEffect } from 'preact/hooks';
import { callText, jobKey } from '../activity';
import { providerModelLabel, routeFor, secs, usd4 } from '../fmt';
import { openPanel, type PanelState } from '../panel';
import { ensureJob, jobData, loadHistory } from '../store';
import type { SubtaskState, Thread, Tone } from '../types';
import { Dot, Elapsed } from '../ui';
import { activityFilter, filterSlot, setActivityFilter } from './ActivityTab';

const STATE: Record<string, [string, Tone]> = {
  succeeded: ['aprovada', 'ok'], running: ['rodando', 'run'], verifying: ['verificando', 'run'], failed: ['falhou', 'bad'],
  skipped: ['ignorada', 'muted'], cancelled: ['cancelada', 'muted'], pending: ['aguardando', 'muted'], queued: ['na fila', 'muted'],
};

export function TeamTab({ k, thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const id = state.jobId ?? thread?.jobs.at(-1)?.id;
  const d = id ? jobData.value[id] : undefined;
  const job = d?.j;
  const missing = !!id && !job;
  useEffect(() => { if (missing) void ensureJob(id!); }, [id, missing]);
  // The last action of a finished request is only in its history.
  const needsHistory = !!job?.isTerminal && d?.history === 'none';
  useEffect(() => { if (needsHistory) void loadHistory(id!); }, [id, needsHistory]);

  if (!id || !job?.subtasks.length) return <p class="muted">Nenhuma subtarefa neste pedido.</p>;
  const selected = activityFilter.value[filterSlot(k, id)];

  const open = (sub: string) => {
    setActivityFilter(k, id, sub);
    openPanel(k, { ...state, jobId: id, tab: 'activity' });
  };

  const card = (s: SubtaskState) => {
    let [label, tone] = STATE[s.status] ?? [s.status, 'muted' as Tone];
    if (job.isTerminal && tone === 'run') [label, tone] = ['interrompida', 'muted'];
    const running = tone === 'run';
    const calls = d?.calls?.[jobKey(s.id)] ?? [];
    const last = calls.at(-1);
    const route = routeFor(job.routes, `subtask:${s.id}`);
    const who = route ? providerModelLabel(route.worker, route.model, route.effort) : providerModelLabel(s.worker);
    return (
      <li key={s.id}>
        <button type="button" class={`team-card b-${tone}`} aria-current={selected === s.id ? 'true' : undefined}
          title="Ver a atividade desta subtarefa" onClick={() => open(s.id)}>
          <span class="team-title"><span class="mono accent">{s.id}</span> {s.title}</span>
          <span class="team-who">{who}</span>
          <span class={`state t-${tone}`}><Dot tone={tone} /> {label}</span>
          {last && <span class="team-last">{callText(last)}</span>}
          <span class="team-meta mono">
            {running && calls[0] ? <span><Elapsed since={calls[0].at} /></span> : s.durationMs != null ? <span>{secs(s.durationMs)}</span> : null}
            {s.costUsd != null && <span>{usd4(s.costUsd)}</span>}
          </span>
        </button>
      </li>
    );
  };

  return <ul class="team-list" aria-label="Subtarefas do pedido">{job.subtasks.map(card)}</ul>;
}
