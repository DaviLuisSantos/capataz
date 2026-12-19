import { useEffect, useRef } from 'preact/hooks';
import { integrationInfo, pipeline, testInfo } from '../derive';
import { t } from '../i18n';
import { jobData } from '../store';
import type { JobState, JobSummary } from '../types';
import { Timeline } from '../Timeline';

export function ActivityPanel({
  job, sum, open, onToggle, subtaskFilter, onClearFilter, onOpenFile, chatMode,
}: {
  job: JobState;
  sum: JobSummary;
  open: boolean;
  onToggle: (v: boolean) => void;
  subtaskFilter: string | null;
  onClearFilter: () => void;
  onOpenFile?: (file: string) => void;
  chatMode?: boolean;
}) {
  const running = !job.isTerminal;
  const succeeded = job.status === 'completed';
  const wasRunning = useRef(running);
  // The reader's own choice is never undone: the panel only opens and closes by itself until the reader touches it.
  const touched = useRef(false);

  useEffect(() => {
    if (!touched.current) {
      if (!wasRunning.current && running) onToggle(true);
      else if (wasRunning.current && !running && succeeded) onToggle(false);
    }
    wasRunning.current = running;
  }, [running, succeeded]);

  return (
    <div class="activity-wrap">
      <div class="activity-bar">
        <button type="button" class="link-btn" aria-expanded={open} onClick={() => { touched.current = true; onToggle(!open); }}>
          {open ? t('job.activity.hide') : t('job.activity.show')}
        </button>
      </div>
      {open && <Timeline job={job} sum={sum} subtaskFilter={subtaskFilter} onClearFilter={onClearFilter} onOpenFile={onOpenFile} chatMode={chatMode} />}
    </div>
  );
}

export type DetailKind = 'plan' | 'integration' | 'tests' | 'review';

export function Pipeline({ j, detail, onToggle }: { j: JobState; detail: DetailKind | null; onToggle: (k: DetailKind) => void }) {
  const evs = jobData.value[j.id]?.events ?? [];
  const steps = pipeline(j, evs);
  // By position, not by label: the labels follow the interface language. See pipeline() for the order.
  const keyOf = (i: number): DetailKind | null => {
    if (j.question) return null;
    if (i === 0) return j.skipPlan ? null : 'plan';
    if (j.noChanges) return null;
    if (i === 2 && integrationInfo(j, evs)) return 'integration';
    if (i === 3 && testInfo(j, evs)) return 'tests';
    if (i === 4 && (j.reviewResult || j.reviewSkipped)) return 'review';
    return null;
  };
  return (
    <ol class="pipeline" aria-label={t('job.activity.steps')}>
      {steps.map((s, i) => {
        const dk = keyOf(i);
        const text = s.state === 'done' ? `${s.label} ✓` : s.label;
        return (
          <li key={s.label} class={`step s-${s.state}`}>
            {dk ? (
              <button type="button" class={`step-btn${detail === dk ? ' active' : ''}`} aria-pressed={detail === dk}
                title={t('job.activity.stepDetails')} onClick={() => onToggle(dk)}>
                {text}
              </button>
            ) : <span>{text}</span>}
            {i < steps.length - 1 && <i aria-hidden="true" />}
          </li>
        );
      })}
    </ol>
  );
}
