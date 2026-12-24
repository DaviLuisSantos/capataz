import { describe, expect, it } from 'vitest';
import { attentionOf, summaryOf } from './derive';
import { groupSessions, sessionReason } from './sessionList';
import { FINALS } from './test/fixtures';
import type { AttentionKind, JobSummary, Thread, ThreadMetadata } from './types';

const no = () => false;
const summary = (key: string) => summaryOf(FINALS[key].job);
const attOf = (s: JobSummary, key: string) => attentionOf(s, () => key === 'merged', () => key === 'discarded');

const thread = (key: string, over: Partial<JobSummary> = {}): Thread => {
  const last = { ...summary(key), ...over };
  return { rootId: key, jobs: [last], last };
};
const attention = (threads: Thread[]) =>
  Object.fromEntries(threads.map((t) => [t.rootId, attentionOf(t.last, no, no)])) as Record<string, AttentionKind>;
const meta = (rootId: string, over: Partial<ThreadMetadata>): Record<string, ThreadMetadata> => ({
  [rootId]: { rootJobId: rootId, pinned: false, archived: false, createdAt: '', updatedAt: '', ...over },
});
const day = (n: number) => ({ createdAt: `2026-01-0${n}T00:00:00Z` });

describe('sessionReason', () => {
  const expected: Record<string, string> = {
    planned: 'plano', running: '', running3: '', approved: 'merge', unverified: 'merge', partial: 'parcial',
    stepLimited: 'aviso', failedTests: 'falhou', failedPlan: 'falhou', interrupted: 'parou', needsHuman: 'falhou',
    outOfCredit: 'falhou', cancelled: '', escalated: '', conflict: 'falhou', merged: '', discarded: '',
    question: '', noChanges: '', chat: '',
  };
  for (const key of Object.keys(FINALS)) {
    it(key, () => {
      const s = summary(key);
      const att = attOf(s, key);
      const want = expected[key] ?? (att === 'ready_merge' ? 'merge' : att === 'needs_attention' ? 'falhou' : '');
      expect(sessionReason(s, att)).toBe(want);
    });
  }

  it('puts a job with a pending question in the turn of the user', () => {
    const threads = [thread('running', { waitingInput: true })];
    const [group] = groupSessions(threads, {}, attention(threads));
    expect(group).toMatchObject({ id: 'turn', items: [{ reason: 'responder' }] });
  });

  it('says when a job waits for idle quota', () => {
    expect(sessionReason({ ...summary('running'), deferred: true }, 'running')).toBe('espera');
  });
});

describe('groupSessions', () => {
  it('puts each session in exactly one group', () => {
    const threads = Object.keys(FINALS).map((k) => thread(k));
    const ids = groupSessions(threads, {}, attention(threads)).flatMap((g) => g.items.map((e) => e.thread.rootId));
    expect(ids.sort()).toEqual(Object.keys(FINALS).sort());
  });

  it('sends needs_attention and ready_merge to turn, and drops empty groups', () => {
    const threads = [thread('planned'), thread('approved')];
    const groups = groupSessions(threads, {}, { planned: 'needs_attention', approved: 'ready_merge' });
    expect(groups.map((g) => [g.id, g.title, g.items.length])).toEqual([['turn', 'Sua vez', 2]]);
  });

  it('returns the groups in order', () => {
    const threads = [thread('question'), thread('chat'), thread('running'), thread('planned')];
    const groups = groupSessions(threads, meta('chat', { pinned: true }), attention(threads));
    expect(groups.map((g) => g.title)).toEqual(['Sua vez', 'Rodando', 'Fixadas', 'Recentes']);
  });

  it('leaves archived sessions out', () => {
    const threads = [thread('question')];
    expect(groupSessions(threads, meta('question', { archived: true }), attention(threads))).toEqual([]);
  });

  it('orders pinned first, then the newest', () => {
    const threads = [thread('failedTests', day(3)), thread('failedPlan', day(5)), thread('conflict', day(1))];
    const [turn] = groupSessions(threads, meta('conflict', { pinned: true }), attention(threads));
    expect(turn.items.map((e) => e.thread.rootId)).toEqual(['conflict', 'failedPlan', 'failedTests']);
  });

  it('moves a pinned session to turn or running when it needs that', () => {
    const threads = [thread('planned'), thread('running')];
    const m = { ...meta('planned', { pinned: true }), ...meta('running', { pinned: true }) };
    const groups = groupSessions(threads, m, attention(threads));
    expect(groups.map((g) => [g.id, g.items.map((e) => e.pinned)])).toEqual([['turn', [true]], ['running', [true]]]);
  });

  it('filters by title and by prompt', () => {
    const threads = [thread('question'), thread('chat')];
    const ids = (words: string[], m: Record<string, ThreadMetadata> = {}) =>
      groupSessions(threads, m, attention(threads), { words }).flatMap((g) => g.items.map((e) => e.thread.rootId));
    expect(ids(['FRETE'])).toEqual(['question']);
    expect(ids(['boletim'], meta('chat', { title: 'Boletim mensal' }))).toEqual(['chat']);
    expect(ids(['frete', 'inexistente'])).toEqual([]);
    const byOption = groupSessions(threads, {}, attention(threads), {
      words: ['especial'], title: (t) => (t.rootId === 'chat' ? 'Sessão especial' : ''),
    });
    expect(byOption.flatMap((g) => g.items.map((e) => e.thread.rootId))).toEqual(['chat']);
  });

  it('reads the reason and tone from the live summary', () => {
    const threads = [thread('running')];
    const [group] = groupSessions(threads, {}, { running: 'running' }, { live: (s) => ({ ...s, deferred: true }) });
    expect(group.items[0]).toMatchObject({ reason: 'espera', tone: 'run' });
  });
});
