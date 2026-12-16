import { useState } from 'preact/hooks';
import { callText } from './activity';
import { pipeline, type StepState } from './derive';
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

const STEP_LABEL: Record<StepState, string> = {
  done: 'concluída',
  run: 'em andamento',
  bad: 'falhou',
  wait: 'aguardando',
  skip: 'não se aplica',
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

function StepIcon({ state }: { state: StepState }) {
  if (state === 'done') return <Icon name="check" size={13} />;
  if (state === 'bad') return <Icon name="close" size={12} />;
  return <i class={`plan-bar-mark m-${state}`} aria-hidden="true" />;
}

export function PlanBar({ job, onSelectSubtask }: {
  job: JobState | null;
  onSelectSubtask?: (id: string) => void;
}) {
  // Keyed by job so a new request starts with the list closed.
  const [openFor, setOpenFor] = useState<string | null>(null);

  if (!job || job.question || job.chat) return null;

  const steps = pipeline(job, jobData.value[job.id]?.events ?? []);
  const items: PlanItem[] = job.subtasks.length > 0
    ? job.subtasks.map((s) => ({ id: s.id, title: s.title, status: s.status }))
    : (job.plan?.subtasks ?? []).map((s) => ({ id: s.id, title: s.title, status: 'pending' as SubtaskStatus }));

  const firstRunning = items.find((s) => s.status === 'running');
  const headerLive = firstRunning ? liveActivity(job.id, firstRunning.id) : null;
  const headerLiveText = headerLive ? `${headerLive.text} · ${plural(headerLive.count, 'ação', 'ações')}` : '';

  const expanded = items.length > 0 && openFor === job.id;
  const cap = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);

  const strip = (
    <>
      <span class="plan-bar-steps">
        {steps.map((s, i) => (
          <span key={s.label} class={`plan-bar-step p-${s.state}`} title={`${cap(s.label)}: ${STEP_LABEL[s.state]}`}>
            {i > 0 && <span class="plan-bar-sep" aria-hidden="true" />}
            <StepIcon state={s.state} />
            <span>{cap(s.label)}</span>
            <span class="plan-bar-sr">: {STEP_LABEL[s.state]}. </span>
          </span>
        ))}
      </span>
      {headerLiveText && <span class="plan-bar-live mono" title={headerLiveText}>{headerLiveText}</span>}
    </>
  );

  return (
    <section class="plan-bar" aria-label="Etapas do pedido">
      {items.length > 0 ? (
        <button type="button" class="plan-bar-header" aria-expanded={expanded}
          title={expanded ? 'Recolher as subtarefas' : 'Ver as subtarefas'}
          onClick={() => setOpenFor(expanded ? null : job.id)}>
          {strip}
          <span class="plan-bar-chevron"><Icon name={expanded ? 'chevronDown' : 'chevron'} size={12} /></span>
        </button>
      ) : (
        <div class="plan-bar-header">{strip}</div>
      )}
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
