import { DiffContent } from '../DiffView';
import { t } from '../i18n';
import type { PanelState } from '../panel';
import { isDiscarded, liveSummary } from '../store';
import type { Thread } from '../types';

/** The newest request of the conversation with a delivery to compare. */
export function lastDelivered(thread: Thread | null) {
  for (let i = (thread?.jobs.length ?? 0) - 1; i >= 0; i--) {
    const s = liveSummary(thread!.jobs[i]);
    if (s.status === 'completed' && s.integrationBranch && !isDiscarded(s.id)) return s;
  }
  return null;
}

export function DiffTab({ k, thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  // The panel may point at a request (picked in another tab) that delivered nothing to compare.
  const named = state.jobId ? thread?.jobs.find((j) => j.id === state.jobId) : undefined;
  const id = named && !liveSummary(named).integrationBranch ? lastDelivered(thread)?.id : state.jobId ?? lastDelivered(thread)?.id;
  if (!id) return <p class="muted">{t('job.diffTab.empty')}</p>;
  return <DiffContent key={`${k}:${id}`} paneKey={k} id={id} file={state.file} line={state.line} />;
}
