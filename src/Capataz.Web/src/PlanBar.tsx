import { AgentMap } from './AgentMap';
import type { JobState } from './types';

/** The strip above the composer: who is working on the request. A question or a chat has a single author and no strip. */
export function PlanBar({ job, onSelectSubtask }: {
  job: JobState | null;
  /** Receives the id of any agent of the strip: a subtask, `lead`, `tests` or `critic`. */
  onSelectSubtask?: (id: string) => void;
}) {
  if (!job || job.question || job.chat) return null;
  // Keyed by job so a new request starts with the map closed.
  return <AgentMap key={job.id} job={job} onSelect={onSelectSubtask} />;
}
