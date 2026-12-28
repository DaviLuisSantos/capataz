import { useEffect, useRef } from 'preact/hooks';
import { t } from '../i18n';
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
