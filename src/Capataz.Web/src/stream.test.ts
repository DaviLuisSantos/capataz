import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

class FakeEventSource {
  static instances: FakeEventSource[] = [];
  url: string;
  closed = false;
  onopen: ((e: Event) => void) | null = null;
  onerror: ((e: Event) => void) | null = null;
  private listeners = new Map<string, Array<(e: MessageEvent) => void>>();

  constructor(url: string) {
    this.url = url;
    FakeEventSource.instances.push(this);
  }

  addEventListener(type: string, cb: (e: MessageEvent) => void) {
    const list = this.listeners.get(type) ?? [];
    list.push(cb);
    this.listeners.set(type, list);
  }

  emit(type: string, data: unknown) {
    const ev = { data: JSON.stringify(data) } as MessageEvent;
    for (const cb of this.listeners.get(type) ?? []) cb(ev);
  }

  close() {
    this.closed = true;
  }
}

describe('SSE stream lifecycle on plan execution and replay', () => {
  beforeEach(() => {
    FakeEventSource.instances = [];
    vi.resetModules();
    const noop = () => undefined;
    const storage: Record<string, string> = {};
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => storage[k] ?? null,
      setItem: (k: string, v: string) => { storage[k] = v; },
      removeItem: noop,
    });
    vi.stubGlobal('document', { hidden: false, getElementById: () => null, documentElement: { dataset: {} }, addEventListener: noop });
    vi.stubGlobal('location', { hash: '', pathname: '/', search: '' });
    vi.stubGlobal('history', { replaceState: noop, pushState: noop });
    vi.stubGlobal('window', { addEventListener: noop, setTimeout, clearTimeout, focus: noop });
    vi.stubGlobal('EventSource', FakeEventSource as unknown as typeof EventSource);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('keeps stream open across planOnly completion and historical terminal replay, then closes on real completion', async () => {
    let currentJob = {
      id: 'j1',
      status: 'running',
      isTerminal: false,
      prompt: 'test',
      repoPath: 'C:\\repo',
      createdAt: '2026-01-01T00:00:00Z',
      estimatedCostUsd: 0,
      durationMs: 0,
      lastEventId: 10,
      planAttempts: [],
      subtasks: [],
      tokens: { inputTokens: 0, outputTokens: 0, totalTokens: 0 },
      costByRole: { lead: 0, workers: 0, escalation: 0, repair: 0 },
      completedSubtasks: [],
      lastTestOutput: [],
    };

    vi.stubGlobal('fetch', vi.fn((input: string) => {
      if (input === '/jobs/j1') {
        return Promise.resolve(new Response(JSON.stringify(currentJob), { status: 200 }));
      }
      if (input === '/jobs/j1/activity') {
        return Promise.resolve(new Response(JSON.stringify({ items: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    }));

    const store = await import('./store');
    await store.ensureJob('j1');
    expect(FakeEventSource.instances).toHaveLength(1);
    const es = FakeEventSource.instances[0];

    // Replay of plan-only completion must NOT close the live stream.
    es.emit('job.completed', {
      id: 5,
      occurredAt: '2026-01-01T00:01:00Z',
      payload: { planOnly: true, completedSubtasks: [], branches: [] },
    });
    expect(es.closed).toBe(false);

    // Replay of an older job.failed before resume/re-execution (id <= lastEventId) must NOT close the live stream.
    es.emit('job.failed', {
      id: 8,
      occurredAt: '2026-01-01T00:01:30Z',
      payload: { reason: 'old failure' },
    });
    expect(es.closed).toBe(false);

    // Live tool.call still updates jobData while running.
    es.emit('tool.call', {
      id: null,
      occurredAt: '2026-01-01T00:02:00Z',
      data: {
        id: 'c1', seq: 1, taskId: 't1', subtaskId: 's1', source: 'worker',
        worker: 'opencode', kind: 'edit', tool: 'edit', target: 'src/A.ts', state: 'ok',
        at: '2026-01-01T00:02:00Z',
      },
    });
    await new Promise((r) => setTimeout(r, 300));
    expect(store.jobData.value['j1']?.calls['s1']?.length).toBe(1);

    // Real terminal completion (id > lastEventId and planOnly !== true) MUST close the stream.
    es.emit('job.completed', {
      id: 15,
      occurredAt: '2026-01-01T00:03:00Z',
      payload: { planOnly: false, completedSubtasks: ['s1'], branches: [] },
    });
    expect(es.closed).toBe(true);
  });
});

describe('a connection that drops', () => {
  const noop = () => undefined;
  let detail: Record<string, unknown>;
  let listing: Record<string, unknown>[];
  let health: () => Response;
  const on: Record<string, () => void> = {};
  const running = (over: Record<string, unknown> = {}) => ({
    id: 'j1', status: 'running', isTerminal: false, prompt: 'test', repoPath: 'C:\\repo', createdAt: '2026-01-01T00:00:00Z',
    lastEventId: 10, subtasks: [], ...over,
  });
  const durable = (id: number) => ({ id, occurredAt: '2026-01-01T00:01:00Z', payload: {} });
  const last = () => FakeEventSource.instances.at(-1)!;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.resetModules();
    FakeEventSource.instances = [];
    detail = running();
    listing = [];
    health = () => new Response('{}', { status: 200 });
    const listen = (type: string, f: () => void) => { on[type] = f; };
    vi.stubGlobal('localStorage', { getItem: () => null, setItem: noop, removeItem: noop });
    vi.stubGlobal('document', { hidden: false, getElementById: () => null, documentElement: { dataset: {} }, addEventListener: listen });
    vi.stubGlobal('location', { hash: '', pathname: '/', search: '' });
    vi.stubGlobal('history', { replaceState: noop, pushState: noop });
    vi.stubGlobal('window', { addEventListener: listen, setTimeout, clearTimeout, focus: noop });
    vi.stubGlobal('EventSource', FakeEventSource as unknown as typeof EventSource);
    vi.stubGlobal('fetch', vi.fn(async (input: string) => {
      if (input === '/jobs/j1') return new Response(JSON.stringify(detail), { status: 200 });
      if (input.startsWith('/jobs?')) return new Response(JSON.stringify(listing), { status: 200 });
      if (input === '/jobs/j1/activity') return new Response('{"items":[]}', { status: 200 });
      if (input === '/health') return health();
      return new Response('[]', { status: 200 });
    }));
  });
  afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals(); });

  it('shows the whole answer after reconnecting, not only what came later', async () => {
    const store = await import('./store');
    await store.ensureJob('j1');
    last().emit('answer.delta', { data: { text: 'One, ' } });
    last().onerror!(new Event('error'));
    await vi.advanceTimersByTimeAsync(2000);
    expect(FakeEventSource.instances).toHaveLength(2);
    // The server starts with what was written until now.
    last().emit('answer.delta', { data: { text: 'One, two, ', reset: true } });
    last().emit('answer.delta', { data: { text: 'three' } });
    expect(store.jobData.value.j1.draft).toBe('One, two, three');
  });

  it('replaces a connection that died without an error, and repeats no event', async () => {
    const store = await import('./store');
    await store.ensureJob('j1');
    const first = last();
    first.emit('plan.requested', durable(10));
    await vi.advanceTimersByTimeAsync(1000);
    expect(FakeEventSource.instances).toHaveLength(1);

    // The network changed: the server went on, and nothing arrives here.
    detail = running({ lastEventId: 12 });
    await store.refreshJob('j1');
    await vi.advanceTimersByTimeAsync(6000);
    expect(first.closed).toBe(true);
    expect(last().url).toBe('/jobs/j1/events?lastEventId=10');
    [10, 11, 12].forEach((id) => last().emit('plan.requested', durable(id)));
    expect(store.jobData.value.j1.events.map((e) => e.id)).toEqual([10, 11, 12]);

    await store.refreshJob('j1');
    await vi.advanceTimersByTimeAsync(6000);
    expect(FakeEventSource.instances).toHaveLength(2);
  });

  it('follows again a job that another device resumed', async () => {
    const store = await import('./store');
    detail = running({ status: 'cancelled', isTerminal: true });
    listing = [detail];
    await store.refreshJobs();
    store.openSession('j1');
    await store.ensureJob('j1');
    expect(FakeEventSource.instances).toHaveLength(0);

    detail = running({ lastEventId: 14 });
    listing = [detail];
    await store.refreshJobs();
    await vi.advanceTimersByTimeAsync(0);
    expect(FakeEventSource.instances).toHaveLength(1);
  });
});
