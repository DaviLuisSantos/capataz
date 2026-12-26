import { signal } from '@preact/signals';
import { useEffect } from 'preact/hooks';
import { t } from '../i18n';
import type { PanelState } from '../panel';
import { openPanel } from '../panel';
import { ensureJob, isDiscarded, jobData, liveSummary } from '../store';
import { Timeline } from '../Timeline';
import type { Thread } from '../types';

/** Subtask shown alone in the activity, per pane and request. The team tab chooses it. */
export const activityFilter = signal<Record<string, string | undefined>>({});

export const filterSlot = (k: string, jobId: string): string => `${k}|${jobId}`;

export function setActivityFilter(k: string, jobId: string, sub: string | undefined): void {
  activityFilter.value = { ...activityFilter.value, [filterSlot(k, jobId)]: sub };
}

export function ActivityTab({ k, thread, state, selectedTaskId, highlightedMemberId }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState; selectedTaskId?: string; highlightedMemberId?: string }) {
  const id = state.jobId ?? thread?.jobs.at(-1)?.id;
  const summary = thread?.jobs.find((s) => s.id === id);
  const job = (id ? jobData.value[id]?.j : null) ?? null;
  const missing = !!id && !job;
  useEffect(() => { if (missing) void ensureJob(id!); }, [id, missing]);

  if (!id || !summary) return <p class="muted">{t('job.activityTab.empty')}</p>;
  const sum = liveSummary(summary);
  const canDiff = !!job && job.status === 'completed' && !!job.integrationBranch && !job.question && !job.noChanges && !isDiscarded(id);
  return (
    <div class="panel-activity">
      <Timeline key={id} job={job} sum={sum} subtaskFilter={activityFilter.value[filterSlot(k, id)] ?? null}
        onClearFilter={() => setActivityFilter(k, id, undefined)}
        onOpenFile={canDiff ? (file) => openPanel(k, { tab: 'diff', jobId: id, file }) : undefined} chatMode={sum.chat === true} />
    </div>
  );
}
