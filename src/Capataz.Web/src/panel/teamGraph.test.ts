import { describe, expect, it } from 'vitest';
import type { JobState } from '../types';
import { blockers, byWorker, chain, counts, levels, mailboxCountForWorker, markOf, notesOf, stageOf, teamItems, type TeamItem } from './teamGraph';

const item = (id: string, dependsOn: string[] = [], status: TeamItem['status'] = 'pending', worker = 'codex'): TeamItem => ({
  id,
  title: `Task ${id}`,
  worker,
  dependsOn,
  status,
});

function baseJob(overrides: Partial<JobState> = {}): JobState {
  return {
    id: 'j1',
    status: 'planned',
    repoPath: '/repo',
    prompt: 'test',
    estimatedCostUsd: 0,
    durationMs: 0,
    createdAt: '2026-01-01T00:00:00Z',
    isTerminal: false,
    planAttempts: [],
    subtasks: [],
    tokens: { inputTokens: 0, outputTokens: 0, totalTokens: 0 },
    costByRole: { lead: 0, workers: 0, escalation: 0, repair: 0 },
    completedSubtasks: [],
    lastTestOutput: [],
    lastEventId: 0,
    ...overrides,
  };
}

describe('markOf', () => {
  it('shows a refused request before the origin and the merge', () => {
    const added = { ...item('t2'), addedBy: 'failure', addedFor: 't1', integrated: true };
    expect(markOf(added)).toBe('added');
    expect(notesOf(added)).toHaveLength(2);
    expect(notesOf(added)[0]).toContain('t1');
    expect(markOf({ ...added, blocked: 'limit' })).toBe('blocked');
    expect(markOf(item('t1'))).toBeNull();
  });
});

describe('levels', () => {
  it('assigns 0, 1, 2 for a linear chain t1 -> t2 -> t3', () => {
    const items = [item('t1'), item('t2', ['t1']), item('t3', ['t2'])];
    expect(levels(items)).toEqual({ t1: 0, t2: 1, t3: 2 });
  });

  it('assigns level 2 to the join node t4 in a diamond graph', () => {
    const items = [
      item('t1'),
      item('t2', ['t1']),
      item('t3', ['t1']),
      item('t4', ['t2', 't3']),
    ];
    expect(levels(items)).toEqual({ t1: 0, t2: 1, t3: 1, t4: 2 });
  });

  it('ignores non-existent dependsOn IDs and assigns level 0', () => {
    const items = [item('t1', ['missing'])];
    expect(levels(items)).toEqual({ t1: 0 });
  });

  it('terminates without infinite loop on a cycle t1 <-> t2', () => {
    const items = [item('t1', ['t2']), item('t2', ['t1'])];
    const res = levels(items);
    expect(Object.keys(res)).toEqual(['t1', 't2']);
    expect(res.t1).toBeGreaterThanOrEqual(0);
    expect(res.t2).toBeGreaterThanOrEqual(0);
  });
});

describe('chain', () => {
  it('returns up={t1} and down={t4} for t2 in a diamond graph', () => {
    const items = [
      item('t1'),
      item('t2', ['t1']),
      item('t3', ['t1']),
      item('t4', ['t2', 't3']),
    ];
    const c = chain(items, 't2');
    expect(c.up).toEqual(new Set(['t1']));
    expect(c.down).toEqual(new Set(['t4']));
  });

  it('does not include the node itself even on cycles', () => {
    const items = [item('t1', ['t2']), item('t2', ['t1'])];
    const c = chain(items, 't1');
    expect(c.up.has('t1')).toBe(false);
    expect(c.down.has('t1')).toBe(false);
  });
});

describe('blockers', () => {
  it('returns only direct prerequisites that are not done', () => {
    const items = [
      item('t1', [], 'succeeded'),
      item('t2', [], 'running'),
      item('t3', [], 'failed'),
      item('t4', ['t1', 't2', 't3', 'missing'], 'pending'),
    ];
    expect(blockers(items, 't4')).toEqual(['t2', 't3']);
  });
});

describe('counts', () => {
  it('counts total, done, running, waiting and bad', () => {
    const items = [
      item('t1', [], 'succeeded'),
      item('t2', [], 'running'),
      item('t3', [], 'verifying'),
      item('t4', [], 'pending'),
      item('t5', [], 'queued'),
      item('t6', [], 'planned'),
      item('t7', [], 'failed'),
      item('t8', [], 'skipped'),
      item('t9', [], 'cancelled'),
    ];
    expect(counts(items)).toEqual({
      total: 9,
      done: 1,
      running: 2,
      waiting: 3,
      bad: 1,
    });
  });
});

describe('stageOf', () => {
  it('maps statuses to stages', () => {
    expect(stageOf('succeeded')).toBe('done');
    expect(stageOf('running')).toBe('run');
    expect(stageOf('verifying')).toBe('run');
    expect(stageOf('failed')).toBe('bad');
    expect(stageOf('skipped')).toBe('skip');
    expect(stageOf('cancelled')).toBe('skip');
    expect(stageOf('pending')).toBe('wait');
    expect(stageOf('queued')).toBe('wait');
    expect(stageOf('planned')).toBe('wait');
  });
});

describe('teamItems', () => {
  it('falls back to plan.subtasks with status planned when subtasks is empty', () => {
    const job = baseJob({
      subtasks: [],
      plan: {
        subtasks: [
          { id: 's1', title: 'First', worker: 'codex' },
          { id: 's2', title: 'Second', worker: 'dsh', dependsOn: ['s1'] },
        ],
      },
    });
    expect(teamItems(job)).toEqual([
      { id: 's1', title: 'First', worker: 'codex', dependsOn: [], status: 'planned' },
      { id: 's2', title: 'Second', worker: 'dsh', dependsOn: ['s1'], status: 'planned' },
    ]);
  });
});

describe('byWorker', () => {
  it('groups items by worker in appearance order and counts done', () => {
    const items = [
      item('t1', [], 'succeeded', 'codex'),
      item('t2', [], 'running', 'dsh'),
      item('t3', [], 'pending', 'codex'),
    ];
    expect(byWorker(items)).toEqual([
      { worker: 'codex', items: [items[0], items[2]], done: 1 },
      { worker: 'dsh', items: [items[1]], done: 0 },
    ]);
  });
});

describe('mailboxCountForWorker', () => {
  it('counts pending questions for a worker', () => {
    const items = [
      item('t1', [], 'pending', 'codex'),
      item('t2', [], 'running', 'dsh'),
      item('t3', [], 'pending', 'codex'),
    ];
    const job: JobState = {
      id: 'j1',
      status: 'planned',
      repoPath: '/repo',
      prompt: 'test',
      estimatedCostUsd: 0,
      durationMs: 0,
      createdAt: '2026-01-01T00:00:00Z',
      isTerminal: false,
      planAttempts: [],
      subtasks: [],
      tokens: { inputTokens: 0, outputTokens: 0, totalTokens: 0 },
      costByRole: { lead: 0, workers: 0, escalation: 0, repair: 0 },
      completedSubtasks: [],
      lastTestOutput: [],
      lastEventId: 0,
      pendingQuestions: [
        { questionId: 'q1', subtaskId: 't1', question: '?' },
        { questionId: 'q2', subtaskId: 't3', question: '??' },
        { questionId: 'q3', subtaskId: 't2', question: '???' },
      ],
    };
    expect(mailboxCountForWorker('codex', items, job.pendingQuestions)).toBe(2);
    expect(mailboxCountForWorker('dsh', items, job.pendingQuestions)).toBe(1);
    expect(mailboxCountForWorker('unknown', items, job.pendingQuestions)).toBe(0);
  });

  it('returns 0 when there are no pending questions', () => {
    const items = [
      item('t1', [], 'pending', 'codex'),
    ];
    const job: JobState = {
      id: 'j1',
      status: 'planned',
      repoPath: '/repo',
      prompt: 'test',
      estimatedCostUsd: 0,
      durationMs: 0,
      createdAt: '2026-01-01T00:00:00Z',
      isTerminal: false,
      planAttempts: [],
      subtasks: [],
      tokens: { inputTokens: 0, outputTokens: 0, totalTokens: 0 },
      costByRole: { lead: 0, workers: 0, escalation: 0, repair: 0 },
      completedSubtasks: [],
      lastTestOutput: [],
      lastEventId: 0,
    };
    expect(mailboxCountForWorker('codex', items, job.pendingQuestions)).toBe(0);
  });
});
