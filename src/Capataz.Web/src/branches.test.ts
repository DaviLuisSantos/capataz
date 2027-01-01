// The versions of a conversation: which line of requests a session shows and where the next message goes.
import { describe, expect, it } from 'vitest';
import { buildThreads, threadView } from './derive';
import type { JobSummary } from './types';

const job = (n: number, over: Partial<JobSummary> = {}): JobSummary => ({
  id: 'j' + n, status: 'completed', repoPath: '', prompt: 'p' + n, estimatedCostUsd: 0, durationMs: 1, isTerminal: true,
  createdAt: `2026-01-01T10:00:0${n}Z`, ...over,
});
const ids = (v: { jobs: JobSummary[] }) => v.jobs.map((j) => j.id);

describe('versions of a conversation', () => {
  // j1 → j2 → j3, then j2 redone as j4.
  const thread = () => {
    const { threads } = buildThreads([job(1), job(2, { continuesFrom: 'j1' }), job(3, { continuesFrom: 'j2' }), job(4, { continuesFrom: 'j1' })]);
    expect(threads).toHaveLength(1);
    return threads[0];
  };

  it('shows one line at a time, the newest first, and every version stays reachable', () => {
    const t = thread();
    expect(ids(t)).toEqual(['j1', 'j2', 'j3', 'j4']);
    const now = threadView(t);
    expect(ids(now)).toEqual(['j1', 'j4']);
    expect(now.versions).toEqual({ j4: ['j2', 'j4'] });
    // Going back to a version brings what was said after it.
    expect(ids(threadView(t, { id: 'j2' }))).toEqual(['j1', 'j2', 'j3']);
    expect(ids(threadView(t, { id: 'j1' }))).toEqual(['j1', 'j4']);
    expect(ids(threadView(t, { id: 'gone' }))).toEqual(['j1', 'j4']);
  });

  it('stops at the request to branch from', () => {
    expect(ids(threadView(thread(), { id: 'j2', cut: true }))).toEqual(['j1', 'j2']);
  });

  it('keeps the versions of the first request in the same conversation', () => {
    const { threads } = buildThreads([
      job(1), job(2, { continuesFrom: 'j1' }), job(3, { versionOf: 'j1' }), job(4, { versionOf: 'j3' }), job(5, { versionOf: 'not-loaded' }),
    ]);
    const t = threads.find((x) => x.rootId === 'j1')!;
    expect(threads.map((x) => x.rootId).sort()).toEqual(['j1', 'j5']);
    expect(ids(threadView(t))).toEqual(['j4']);
    expect(threadView(t).versions).toEqual({ j4: ['j1', 'j3', 'j4'] });
    expect(ids(threadView(t, { id: 'j1' }))).toEqual(['j1', 'j2']);
  });
});
