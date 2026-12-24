// Groups the sessions for the session list, by what they need from the user.
import { statusOf } from './derive';
import { stepLimited } from './fmt';
import { t } from './i18n';
import type { AttentionKind, JobSummary, Thread, ThreadMetadata, Tone } from './types';

export type SessionGroupId = 'turn' | 'running' | 'pinned' | 'recent';

export interface SessionEntry {
  thread: Thread;
  group: SessionGroupId;
  reason: string;
  tone: Tone;
  pinned: boolean;
}

export interface SessionGroup {
  id: SessionGroupId;
  title: string;
  items: SessionEntry[];
}

const GROUPS: readonly { id: SessionGroupId; title: string }[] = [
  { id: 'turn', title: t('session.sessions.groupTurn') },
  { id: 'running', title: t('session.sessions.groupRunning') },
  { id: 'pinned', title: t('session.sessions.groupPinned') },
  { id: 'recent', title: t('session.sessions.groupRecent') },
];

/** One word on why the session is where it is; empty when there is nothing to say. */
export function sessionReason(last: JobSummary, att: AttentionKind | undefined): string {
  if (!last.isTerminal) return last.waitingApproval ? 'aprovar' : last.waitingInput ? 'responder' : last.deferred ? 'espera' : '';
  if (last.status === 'planned') return 'plano';
  if (last.status === 'failed' && !last.escalatedTo) return /^interrupted/.test(last.reason || '') ? 'parou' : 'falhou';
  if (last.partial) return 'parcial';
  if (stepLimited(last.warning)) return 'aviso';
  if (att === 'ready_merge') return 'merge';
  return '';
}

function groupOf(last: JobSummary, att: AttentionKind | undefined, pinned: boolean): SessionGroupId {
  if (att === 'needs_attention' || att === 'ready_merge') return 'turn';
  if (att === 'running' || (!att && !last.isTerminal)) return 'running';
  return pinned ? 'pinned' : 'recent';
}

export function groupSessions(
  threads: Thread[],
  meta: Record<string, ThreadMetadata>,
  att: Record<string, AttentionKind>,
  opts: { words?: string[]; live?: (s: JobSummary) => JobSummary; title?: (t: Thread) => string } = {},
): SessionGroup[] {
  const words = (opts.words ?? []).map((w) => w.toLowerCase()).filter(Boolean);
  const entries: SessionEntry[] = [];
  for (const thread of threads) {
    const m = meta[thread.rootId];
    if (m?.archived) continue;
    if (words.length) {
      const title = opts.title ? opts.title(thread) : m?.title || '';
      const hay = [title, ...thread.jobs.map((j) => j.prompt)].join('\n').toLowerCase();
      if (!words.every((w) => hay.includes(w))) continue;
    }
    const last = opts.live ? opts.live(thread.last) : thread.last;
    const kind = att[thread.rootId];
    const pinned = !!m?.pinned;
    entries.push({
      thread, pinned,
      group: groupOf(last, kind, pinned),
      reason: sessionReason(last, kind),
      tone: statusOf(last).tone,
    });
  }
  entries.sort((a, b) => Number(b.pinned) - Number(a.pinned) || Date.parse(b.thread.last.createdAt) - Date.parse(a.thread.last.createdAt));
  return GROUPS
    .map((g) => ({ ...g, items: entries.filter((e) => e.group === g.id) }))
    .filter((g) => g.items.length > 0);
}
