import { workerShort } from '../fmt';
import type { PanelState } from '../panel';
import { jobData } from '../store';
import type { Thread } from '../types';

export function TeamTab({ thread, state }: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }) {
  const id = state.jobId ?? thread?.jobs.at(-1)?.id;
  const subtasks = (id ? jobData.value[id]?.j?.subtasks : undefined) ?? [];
  return (
    <ul>
      {subtasks.map((s) => <li key={s.id}>{s.id} {s.title} · {workerShort(s.worker)}</li>)}
    </ul>
  );
}
