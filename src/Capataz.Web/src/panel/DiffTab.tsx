import type { PanelState } from '../panel';
import { isDiscarded, liveSummary, openDiff } from '../store';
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
  const id = state.jobId ?? lastDelivered(thread)?.id;
  if (!id) return <p class="muted">Nenhuma alteração para mostrar.</p>;
  return (
    <div>
      <button type="button" class="btn btn-sm" onClick={() => openDiff(k, id, state.file)}>Abrir diff</button>
    </div>
  );
}
