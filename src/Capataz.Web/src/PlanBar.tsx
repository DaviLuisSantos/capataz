import { useEffect, useRef, useState } from 'preact/hooks';
import { callText } from './activity';
import { plural } from './fmt';
import { jobData } from './store';
import type { JobState, SubtaskStatus, Tone } from './types';
import { Dot, Icon } from './ui';

const SUB_TONE: Record<SubtaskStatus, Tone> = {
  succeeded: 'ok',
  running: 'run',
  verifying: 'run',
  failed: 'bad',
  pending: 'muted',
  queued: 'muted',
  skipped: 'muted',
  cancelled: 'muted',
};

const SUB_LABEL: Record<SubtaskStatus, string> = {
  succeeded: 'aprovada',
  running: 'rodando',
  verifying: 'verificando',
  failed: 'falhou',
  pending: 'aguardando',
  queued: 'na fila',
  skipped: 'ignorada',
  cancelled: 'cancelada',
};

interface PlanItem {
  id: string;
  title: string;
  status: SubtaskStatus;
}

/** Latest tool call (running preferred, else most recent completed) and total count for a subtask. */
function liveActivity(jobId: string, subtaskId: string): { text: string; count: number } | null {
  const list = jobData.value[jobId]?.calls[subtaskId];
  if (!list || list.length === 0) return null;
  const current = [...list].reverse().find((c) => c.state === 'running') ?? list[list.length - 1];
  return current ? { text: callText(current), count: list.length } : null;
}

/** Default expansion per job status: open while there is work to follow, collapsed once done. */
function defaultExpanded(job: JobState): boolean {
  return job.status !== 'completed' && job.status !== 'cancelled';
}

export function PlanBar({ job, onSelectSubtask }: {
  job: JobState | null;
  onSelectSubtask?: (id: string) => void;
}) {
  // Manual toggle wins (`null` = follow the status-derived default).
  const [override, setOverride] = useState<boolean | null>(null);
  const prev = useRef<{ id: string | null; status: string | null }>({ id: null, status: null });

  const jobId = job?.id ?? null;
  const status = job?.status ?? null;
  useEffect(() => {
    const p = prev.current;
    if (p.id !== jobId) {
      prev.current = { id: jobId, status };
      setOverride(null);
    } else if (p.status !== status) {
      prev.current = { id: jobId, status };
      // Finishing/re-planning moves the bar on its own; the user may still toggle afterwards.
      if (status === 'completed' || status === 'cancelled') setOverride(false);
      else if (status === 'running' || status === 'planning') setOverride(null);
    }
  }, [jobId, status]);

  if (!job) return null;

  const items: PlanItem[] = job.subtasks.length > 0
    ? job.subtasks.map((s) => ({ id: s.id, title: s.title, status: s.status }))
    : (job.plan?.subtasks ?? []).map((s) => ({ id: s.id, title: s.title, status: 'pending' as SubtaskStatus }));
  if (items.length === 0) return null;

  const total = items.length;
  const done = items.filter((s) => s.status === 'succeeded').length;
  const running = items.filter((s) => s.status === 'running').length;
  const verifying = items.filter((s) => s.status === 'verifying').length;
  const failed = items.filter((s) => s.status === 'failed').length;

  const summary: string[] = [];
  if (running) summary.push(plural(running, 'rodando', 'rodando'));
  if (verifying) summary.push(plural(verifying, 'verificando', 'verificando'));
  if (failed) summary.push(plural(failed, 'falhou', 'falharam'));
  if (summary.length === 0) {
    if (job.status === 'planning') summary.push('planejando');
    else if (job.status === 'preparing') summary.push('preparando');
    else if (job.status === 'completed') summary.push('concluído');
    else if (job.status === 'failed') summary.push('falhou');
    else if (job.status === 'planned') summary.push('aguardando execução');
  }

  const firstRunning = items.find((s) => s.status === 'running');
  const headerLive = firstRunning ? liveActivity(job.id, firstRunning.id) : null;
  const headerLiveText = headerLive ? `${headerLive.text} · ${plural(headerLive.count, 'ação', 'ações')}` : '';

  const expanded = override ?? defaultExpanded(job);

  return (
    <section class="plan-bar" aria-label="Progresso do plano">
      <button type="button" class="plan-bar-header" aria-expanded={expanded}
        aria-label={expanded ? 'Recolher o plano' : 'Expandir o plano'}
        onClick={() => setOverride(!expanded)}>
        <span class="plan-bar-title">Plano · {done}/{total} {done === 1 ? 'concluída' : 'concluídas'}</span>
        {summary.length > 0 && <span class="plan-bar-summary">{summary.join(' · ')}</span>}
        {headerLiveText && <span class="plan-bar-live mono" title={headerLiveText}>{headerLiveText}</span>}
        <span class="plan-bar-chevron"><Icon name={expanded ? 'chevronDown' : 'chevron'} size={12} /></span>
      </button>
      {expanded && (
        <ul class="plan-bar-list">
          {items.map((s) => {
            const tone = SUB_TONE[s.status];
            const act = s.status === 'running' ? liveActivity(job.id, s.id) : null;
            const actText = act ? `${act.text} · ${plural(act.count, 'ação', 'ações')}` : '';
            return (
              <li key={s.id}>
                <button type="button" class="plan-bar-item" title={`${s.id} — ${s.title}: ${SUB_LABEL[s.status]}${actText ? ` (${actText})` : ''}`}
                  onClick={() => onSelectSubtask?.(s.id)}>
                  <Dot tone={tone} />
                  <span class="mono plan-bar-item-id">{s.id}</span>
                  <span class="plan-bar-item-title">{s.title}</span>
                  {actText && <span class="plan-bar-item-live mono" title={actText}>{actText}</span>}
                  <span class={`plan-bar-item-state t-${tone}`}>{SUB_LABEL[s.status]}</span>
                </button>
              </li>
            );
          })}
        </ul>
      )}
    </section>
  );
}
