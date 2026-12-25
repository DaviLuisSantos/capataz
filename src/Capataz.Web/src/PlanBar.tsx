import { AgentMap } from './AgentMap';
import type { JobState } from './types';

/** The strip above the composer: who is working on the request. A question or a chat shows its single author while it runs. */
export function PlanBar({ k, job, onSelectSubtask }: {
  /** The pane, whose conversation holds the drawing the strip stands in for. */
  k: string;
  job: JobState | null;
  /** Receives the id of any agent of the strip: a subtask, `lead`, `tests` or `critic`. */
  onSelectSubtask?: (id: string) => void;
}) {
  if (!job) return null;
  // Keyed by job so the line of a new request starts at its beginning.
  return <AgentMap key={job.id} k={k} job={job} onSelect={onSelectSubtask} />;
}
