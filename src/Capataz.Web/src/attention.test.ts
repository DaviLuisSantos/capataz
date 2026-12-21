import { describe, expect, it } from 'vitest';
import { yourTurn } from './attention';
import { summaryOf } from './derive';
import { FINALS } from './test/fixtures';
import type { AttentionKind, Thread, ThreadMetadata } from './types';

const thread = (rootId: string): Thread => {
  const last = summaryOf(FINALS.planned.job);
  return { rootId, jobs: [last, last], last };
};

describe('yourTurn', () => {
  it('adds needs and merge per session, leaving archived ones out', () => {
    const threads = ['a', 'b', 'c', 'd', 'e'].map(thread);
    const att: Record<string, AttentionKind> = {
      a: 'needs_attention', b: 'ready_merge', c: 'needs_attention', d: 'running', e: 'idle',
    };
    const meta: Record<string, ThreadMetadata> = {
      c: { rootJobId: 'c', pinned: false, archived: true, createdAt: '', updatedAt: '' },
    };
    expect(yourTurn(threads, meta, att)).toEqual({ needs: 1, merge: 1, total: 2 });
  });
});
