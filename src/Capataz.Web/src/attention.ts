// How many sessions wait for the user, counted the same way everywhere.
import type { AttentionKind, Thread, ThreadMetadata } from './types';

export interface YourTurn { needs: number; merge: number; total: number }

/** Counts sessions, not requests; archived ones are left out, as in the session list. */
export function yourTurn(
  threads: Thread[],
  meta: Record<string, ThreadMetadata>,
  att: Record<string, AttentionKind>,
): YourTurn {
  let needs = 0;
  let merge = 0;
  for (const t of threads) {
    if (meta[t.rootId]?.archived) continue;
    const kind = att[t.rootId];
    if (kind === 'needs_attention') needs++;
    else if (kind === 'ready_merge') merge++;
  }
  return { needs, merge, total: needs + merge };
}
